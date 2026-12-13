using System.Text.Json;
using System.Threading.Channels;
using AwesomeAssertions;
using Microsoft.Data.Sqlite;
using ReelBolt.Engine.Host.Local;
using ReelBolt.Shared.Editing;
using Xunit;

namespace ReelBolt.Engine.Local.Tests;

public sealed class TimelinePurgeTests : IDisposable
{
    private static readonly DateTimeOffset Start = new(2026, 3, 1, 0, 0, 0, TimeSpan.Zero);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "reelbolt-purge-" + Guid.NewGuid().ToString("N"));
    private readonly LocalStore _store;
    private readonly TimelineStore _timelines;
    private readonly Guid _project;

    public TimelinePurgeTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "trip"));
        _store = new LocalStore(_root);
        _timelines = new TimelineStore(_store);
        _project = _store.UpsertProject("trip", Path.Combine(_root, "trip")).Id;
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public void A_timeline_deleted_for_the_whole_window_is_purged_with_its_snapshots_ops_and_change_sets()
    {
        // Given a timeline with an op, two snapshots and a change set, deleted at the start
        var id = Seed("Gone");
        _timelines.Delete(_project, id, Start).Should().BeTrue();
        var other = Seed("Kept");

        // When purging one second before the window ends
        var early = _timelines.PurgeExpired(Start + TimelineStore.TrashWindow - TimeSpan.FromSeconds(1), 50);

        // Then nothing is removed
        early.Should().Be(0);
        Count("timelines", id).Should().Be(1);

        // And when purging exactly at the end of the window
        var purged = _timelines.PurgeExpired(Start + TimelineStore.TrashWindow, 50);

        // Then the timeline and everything that hangs on it is gone and the other one is intact
        purged.Should().Be(1);
        Count("timelines", id).Should().Be(0);
        Count("timeline_ops", id).Should().Be(0);
        Count("timeline_snapshots", id).Should().Be(0);
        Count("change_sets", id).Should().Be(0);
        Count("timelines", other).Should().Be(1);
        Count("timeline_ops", other).Should().Be(1);
        Count("timeline_snapshots", other).Should().Be(2);
        Count("change_sets", other).Should().Be(1);
    }

    [Fact]
    public void A_live_timeline_is_never_purged_however_old()
    {
        // Given a live timeline created a year before
        var id = Seed("Live");

        // When purging a year later
        var purged = _timelines.PurgeExpired(Start.AddYears(1), 50);

        // Then it stays
        purged.Should().Be(0);
        Count("timelines", id).Should().Be(1);
    }

    [Fact]
    public void A_purge_removes_at_most_the_batch_and_the_next_one_takes_the_rest()
    {
        // Given three expired timelines
        foreach (var name in new[] { "a", "b", "c" })
        {
            _timelines.Delete(_project, Seed(name), Start).Should().BeTrue();
        }

        var later = Start + TimelineStore.TrashWindow;

        // When purging with a batch of two
        var first = _timelines.PurgeExpired(later, 2);
        var second = _timelines.PurgeExpired(later, 2);
        var third = _timelines.PurgeExpired(later, 2);

        // Then two go first, then one, then none
        first.Should().Be(2);
        second.Should().Be(1);
        third.Should().Be(0);
    }

    [Fact]
    public void The_ops_log_stays_append_only_while_the_timeline_lives()
    {
        // Given a live timeline with an op
        var id = Seed("Live");

        // When deleting its ops directly
        using var connection = _store.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM timeline_ops WHERE timeline_id = $id";
        command.Parameters.AddWithValue("$id", id.ToString());
        var act = () => command.ExecuteNonQuery();

        // Then the append-only guard refuses
        act.Should().Throw<SqliteException>().Which.Message.Should().Contain("timeline_ops is append-only");
    }

    [Fact]
    public void The_purger_removes_what_is_due_on_the_clock()
    {
        // Given an expired timeline and a purger on a fake clock
        var id = Seed("Gone");
        _timelines.Delete(_project, id, Start).Should().BeTrue();
        var clock = new FakeClock();
        var purger = new TimelineTrashPurger(_timelines, new OffsetClock(clock, Start));

        // When it runs before and after the window
        purger.PurgeDue().Should().Be(0);
        clock.Advance(TimelineStore.TrashWindow);
        var removed = purger.PurgeDue();

        // Then the second run removes it
        removed.Should().Be(1);
        Count("timelines", id).Should().Be(0);
    }

    [Fact]
    public async Task The_server_purges_after_the_startup_delay_and_again_after_each_interval()
    {
        // Given an expired deleted timeline in a store the server then opens
        var expired = Seed("Gone");
        _timelines.Delete(_project, expired, Start.AddDays(-40)).Should().BeTrue();
        var clock = new FakeClock();
        var counts = Channel.CreateUnbounded<int>();

        // When the engine starts
        await using var server = await LocalEngineServer.StartAsync(
            _root, 0, new StubProbe(), CancellationToken.None, watch: new WatchOptions(Clock: new OffsetClock(clock, Start), Purged: count => counts.Writer.TryWrite(count)));

        // Then nothing is purged before the startup delay
        Count("timelines", expired).Should().Be(1);

        // And the first pass after it removes the expired one
        clock.Advance(TimelineTrashPurger.StartupDelay);
        (await counts.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30))).Should().Be(1);
        Count("timelines", expired).Should().Be(0);

        // And a timeline that expires later goes with the next interval
        var late = Seed("Late");
        _timelines.Delete(_project, late, Start.AddDays(-31)).Should().BeTrue();
        clock.Advance(TimelineTrashPurger.Interval);
        (await counts.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30))).Should().Be(1);
        Count("timelines", late).Should().Be(0);
    }

    [Fact]
    public async Task A_database_locked_at_startup_never_stops_the_engine_and_the_purge_runs_once_it_is_released()
    {
        // Given an expired timeline and another connection holding the write lock
        var expired = Seed("Gone");
        _timelines.Delete(_project, expired, Start.AddDays(-40)).Should().BeTrue();
        var clock = new FakeClock();
        var counts = Channel.CreateUnbounded<int>();
        var errors = new StringWriter();
        await using var server = await LocalEngineServer.StartAsync(
            _root, 0, new StubProbe(), CancellationToken.None, errors, watch: new WatchOptions(Clock: new OffsetClock(clock, Start), Purged: count => counts.Writer.TryWrite(count)));
        using var holder = _store.Open();
        using var begin = holder.CreateCommand();
        begin.CommandText = "BEGIN IMMEDIATE";
        begin.ExecuteNonQuery();

        // When the startup pass runs against the lock
        clock.Advance(TimelineTrashPurger.StartupDelay);
        (await counts.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30))).Should().Be(TimelineTrashPurger.Failed);

        // Then the engine still serves and says so on stderr without paths
        using var client = new HttpClient { BaseAddress = new Uri(server.Handshake.Url) };
        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", server.Handshake.Token);
        (await client.GetAsync("/api/public/v1/projects")).StatusCode.Should().Be(System.Net.HttpStatusCode.OK);
        errors.ToString().Should().Contain("trash purge failed").And.NotContain(_root);

        // And once the lock is released the retry purges it
        using var end = holder.CreateCommand();
        end.CommandText = "ROLLBACK";
        end.ExecuteNonQuery();
        clock.Advance(TimelineTrashPurger.Interval);
        (await counts.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30))).Should().Be(1);
        Count("timelines", expired).Should().Be(0);
    }

    [Fact]
    public void A_row_with_an_unreadable_deletion_time_is_skipped_and_logged_once_while_the_rest_is_purged()
    {
        // Given two expired timelines, one whose deleted_at is garbage, and a purger
        var good = Seed("Good");
        var bad = Seed("Bad");
        _timelines.Delete(_project, good, Start).Should().BeTrue();
        _timelines.Delete(_project, bad, Start).Should().BeTrue();
        Exec("UPDATE timelines SET deleted_at = 'garbled' WHERE id = '" + bad + "'");
        var lines = new List<string>();
        var purger = new TimelineTrashPurger(_timelines, new OffsetClock(new FakeClock(), Start + TimelineStore.TrashWindow), log: lines.Add);

        // When purging twice
        var first = purger.PurgeDue();
        var second = purger.PurgeDue();

        // Then the good one is gone, the bad one stays, and one line was logged
        first.Should().Be(1);
        second.Should().Be(0);
        Count("timelines", good).Should().Be(0);
        Count("timelines", bad).Should().Be(1);
        lines.Should().ContainSingle().Which.Should().Be("trash purge skipped a row with an unreadable deletion time");

        // And the trash list and a restore do not fail on it
        _timelines.ListDeleted(_project, Start + TimelineStore.TrashWindow).Should().BeEmpty();
        _timelines.Restore(_project, bad, Start).Should().BeNull();
    }

    [Fact]
    public async Task The_loop_survives_any_exception_and_keeps_purging_until_shutdown()
    {
        // Given a step that throws a non-database exception on its first call
        var clock = new FakeClock();
        var calls = 0;
        var counts = Channel.CreateUnbounded<int>();
        var lines = new List<string>();
        var purger = new TimelineTrashPurger(
            _timelines,
            new OffsetClock(clock, Start),
            count => counts.Writer.TryWrite(count),
            lines.Add,
            (_, _, _) => ++calls == 1 ? throw new InvalidOperationException("boom at /secret/path") : 7);
        using var stop = new CancellationTokenSource();
        var running = purger.RunAsync(stop.Token);

        // When the first pass throws
        clock.Advance(TimelineTrashPurger.StartupDelay);
        (await counts.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30))).Should().Be(TimelineTrashPurger.Failed);

        // Then it logs the type only and the next pass still runs
        lines.Should().ContainSingle().Which.Should().Be("trash purge failed (InvalidOperationException); retrying later");
        clock.Advance(TimelineTrashPurger.Interval);
        (await counts.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30))).Should().Be(7);

        // And shutdown ends the loop
        await stop.CancelAsync();
        await running.WaitAsync(TimeSpan.FromSeconds(30));
    }

    private Guid Seed(string name)
    {
        var id = Guid.NewGuid();
        var document = TimelineDocuments.Blank(_project, id, name);
        _timelines.Insert(new TimelineRecord(id, _project, name, JsonSerializer.Serialize(document, EditTimelineJson.Options), 1, Start, Start));
        _timelines.Commit(id, 1, JsonSerializer.Serialize(document, EditTimelineJson.Options), "[]", "person", false, Start.AddSeconds(1)).Status.Should().Be(TimelineCommitStatus.Committed);
        using var connection = _store.Open();
        using var snapshot = connection.CreateCommand();
        snapshot.CommandText = "INSERT INTO timeline_snapshots (timeline_id, revision, document_json, cause, name, created_at) VALUES ($id, 2, '{}', 'auto', NULL, $at)";
        snapshot.Parameters.AddWithValue("$id", id.ToString());
        snapshot.Parameters.AddWithValue("$at", Start.ToString("O"));
        snapshot.ExecuteNonQuery();
        using var set = connection.CreateCommand();
        set.CommandText =
            "INSERT INTO change_sets (id, timeline_id, status, ops_json, undo_json, author, rationale, base_revision, created_at, expires_at) VALUES ($set, $id, 'pending', '[]', '[]', 'agent', NULL, 2, $at, $at)";
        set.Parameters.AddWithValue("$set", Guid.NewGuid().ToString());
        set.Parameters.AddWithValue("$id", id.ToString());
        set.Parameters.AddWithValue("$at", Start.ToString("O"));
        set.ExecuteNonQuery();
        return id;
    }

    private void Exec(string sql)
    {
        using var connection = _store.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private long Count(string table, Guid id)
    {
        using var connection = _store.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT COUNT(*) FROM {table} WHERE {(table == "timelines" ? "id" : "timeline_id")} = $id";
        command.Parameters.AddWithValue("$id", id.ToString());
        return (long)command.ExecuteScalar()!;
    }

    private sealed class OffsetClock(FakeClock inner, DateTimeOffset origin) : IClock
    {
        public DateTimeOffset Now => origin + (inner.Now - DateTimeOffset.UnixEpoch);

        public Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken) => inner.DelayAsync(delay, cancellationToken);
    }

    private sealed class StubProbe : IFootageProbe
    {
        public Task<FootageProbeOutcome> ProbeAsync(string path, CancellationToken cancellationToken) =>
            Task.FromResult(new FootageProbeOutcome(true, null, "{}", true, false));
    }
}
