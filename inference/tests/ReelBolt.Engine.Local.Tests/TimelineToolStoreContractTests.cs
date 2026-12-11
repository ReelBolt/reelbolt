using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using ReelBolt.Engine.Agentic;
using ReelBolt.Engine.Local;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Assistant;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows.RunTimeline;
using Xunit;

namespace ReelBolt.Engine.Local.Tests;

/// <summary>
/// The one contract every <see cref="ITimelineToolStore"/> must satisfy. Both stores run these scenarios unchanged: the local
/// SQLite store and the hosted EF store (EF over an in-memory SQLite database). A new store adds a fixture, never a second copy of the tests.
/// </summary>
public abstract class TimelineToolStoreContractTests : IAsyncLifetime
{
    protected static readonly Guid Project = Guid.Parse("cccccccc-0000-0000-0000-000000000001");
    protected static readonly Guid TimelineId = Guid.Parse("cccccccc-0000-0000-0000-000000000002");
    protected static readonly Guid User = Guid.Parse("cccccccc-0000-0000-0000-000000000003");
    protected static readonly Guid Other = Guid.Parse("cccccccc-0000-0000-0000-000000000004");
    protected static readonly Guid Organization = Guid.Parse("cccccccc-0000-0000-0000-000000000005");
    protected const string Agent = "Claude";
    protected static readonly DateTime Now = new(2026, 12, 9, 10, 0, 0, DateTimeKind.Utc);

    protected ITimelineToolStore Store { get; private set; } = null!;

    protected abstract Task<ITimelineToolStore> CreateStoreAsync();

    protected abstract Task SeedTimelineAsync(
        Guid projectId, Guid timelineId, string documentJson, DateTime created, DateTime updated, bool deleted = false);

    protected abstract Task SeedAudioAsync(Guid projectId, Guid fileId, string name);

    protected abstract Task ExpireChangeSetAsync(Guid changeSetId, DateTime expiresAt);

    protected abstract Task<(string Status, string? OutcomeJson)> ReadRowAsync(Guid changeSetId);

    protected abstract Task DeleteTimelineAsync(Guid timelineId);

    protected abstract Task<string?> ReadDocumentAsync(Guid projectId, Guid timelineId);

    public async Task InitializeAsync() => Store = await CreateStoreAsync();

    public virtual Task DisposeAsync() => Task.CompletedTask;

    protected static JsonObject Parse(string json) => JsonNode.Parse(json)!.AsObject();

    protected static EditTimeline Document() =>
        new(TimelineId, Project, "t",
            new EditTimelineSettings(1920, 1080, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0),
            [], []);

    protected static string DocumentJson() => JsonSerializer.Serialize(Document(), EditTimelineJson.Options);

    protected static JsonObject MarkerOp(string name, long frame) => new()
    {
        ["type"] = "addMarker",
        ["marker"] = new JsonObject { ["id"] = Guid.NewGuid().ToString(), ["frame"] = frame, ["name"] = name }
    };

    protected static TimelineAction Action(TimelineActionKind kind, params string[] ids) =>
        new(kind, TimelineLane.Cut, ids, new Dictionary<string, string>(), string.Empty, "reason", "Editor", Guid.Empty);

    private static TimelineStageRequest StageRequest(
        TimelineToolChangeSet? open, Guid changeSetId, string json, DateTime now,
        int baseRevision = 1, bool updateBaseRevision = true, bool ledger = false) =>
        new(changeSetId, Project, TimelineId, User, Organization, Agent, "label", baseRevision, now, json, open,
            CheckWriteWindow: true, Ledger: ledger, UpdateBaseRevision: updateBaseRevision);

    private static TimelineStageRequest StageRequest(TimelineToolChangeSet? open, Guid changeSetId, string json) =>
        StageRequest(open, changeSetId, json, Now);

    private async Task SeedOneTimelineAsync(bool deleted = false) =>
        await SeedTimelineAsync(Project, TimelineId, DocumentJson(), Now.AddMinutes(-5), Now, deleted);

    [Fact]
    public async Task Find_timeline_reads_by_id_and_the_newest_one()
    {
        Guid older = Guid.NewGuid();
        Guid newer = Guid.NewGuid();
        await SeedTimelineAsync(Project, older, DocumentJson(), Now.AddHours(-2), Now.AddHours(-2));
        await SeedTimelineAsync(Project, newer, DocumentJson(), Now.AddHours(-1), Now.AddHours(-1));

        Guid deleted = Guid.NewGuid();
        await SeedTimelineAsync(Project, deleted, DocumentJson(), Now, Now, deleted: true);

        (await Store.FindTimelineAsync(Project, older, default))!.Id.Should().Be(older);
        (await Store.FindTimelineAsync(Project, null, default))!.Id.Should().Be(newer);
        (await Store.FindTimelineAsync(Project, Guid.NewGuid(), default)).Should().BeNull();
        (await Store.FindTimelineAsync(Project, deleted, default)).Should().BeNull();
        (await Store.ReadHeadRevisionAsync(Project, newer, default)).Should().Be(1);
        (await Store.ReadHeadRevisionAsync(Guid.NewGuid(), newer, default)).Should().BeNull();
    }

    [Fact]
    public async Task Stage_inserts_then_refuses_a_second_open_set()
    {
        await SeedOneTimelineAsync();

        (await Store.StageAsync(StageRequest(null, Guid.NewGuid(), "{\"mcpActions\":[]}"), default))
            .Should().Be(TimelineStageOutcome.Staged);
        (await Store.StageAsync(StageRequest(null, Guid.NewGuid(), "{\"mcpActions\":[]}"), default))
            .Should().Be(TimelineStageOutcome.Conflict);
    }

    [Fact]
    public async Task Stage_replaces_the_open_row_only_on_the_snapshot_it_read()
    {
        await SeedOneTimelineAsync();
        Guid changeSetId = Guid.NewGuid();
        await Store.StageAsync(StageRequest(null, changeSetId, "{\"first\":true}"), default);
        TimelineToolChangeSet open = (await Store.FindChangeSetByIdAsync(changeSetId, default))!;

        (await Store.StageAsync(StageRequest(open, changeSetId, "{\"second\":true}", Now.AddSeconds(1)), default))
            .Should().Be(TimelineStageOutcome.Staged);
        (await Store.StageAsync(StageRequest(open, changeSetId, "{\"third\":true}", Now.AddSeconds(2)), default))
            .Should().Be(TimelineStageOutcome.Conflict);

        (await ReadRowAsync(changeSetId)).OutcomeJson.Should().Be("{\"second\":true}");
    }

    [Fact]
    public async Task Stage_updates_the_base_revision_only_when_asked()
    {
        await SeedOneTimelineAsync();
        Guid changeSetId = Guid.NewGuid();
        await Store.StageAsync(StageRequest(null, changeSetId, "{}"), default);
        TimelineToolChangeSet open = (await Store.FindChangeSetByIdAsync(changeSetId, default))!;

        await Store.StageAsync(StageRequest(open, changeSetId, "{\"ops\":true}", Now.AddSeconds(1), baseRevision: 9, updateBaseRevision: false), default);
        (await Store.FindChangeSetByIdAsync(changeSetId, default))!.BaseRevision.Should().Be(1);

        TimelineToolChangeSet moved = (await Store.FindChangeSetByIdAsync(changeSetId, default))!;
        await Store.StageAsync(StageRequest(moved, changeSetId, "{\"actions\":true}", Now.AddSeconds(2), baseRevision: 9), default);
        (await Store.FindChangeSetByIdAsync(changeSetId, default))!.BaseRevision.Should().Be(9);
    }

    [Fact]
    public async Task Stage_returns_rate_limited_when_the_write_window_is_full()
    {
        await SeedOneTimelineAsync();
        for (int i = 0; i < TimelineToolStoreLimits.WritesPerMinute; i++)
            (await Store.TakeWriteSlotAsync(User, Project, Organization, Agent, Now, ledger: true, default)).Should().BeTrue();

        (await Store.StageAsync(StageRequest(null, Guid.NewGuid(), "{}"), default))
            .Should().Be(TimelineStageOutcome.RateLimited);
    }

    [Fact]
    public async Task A_conflicting_stage_rolls_back_its_write_slot()
    {
        await SeedOneTimelineAsync();
        Guid changeSetId = Guid.NewGuid();
        await Store.StageAsync(StageRequest(null, changeSetId, "{}"), default);
        TimelineToolChangeSet open = (await Store.FindChangeSetByIdAsync(changeSetId, default))!;
        (await Store.StageAsync(
            StageRequest(open with { UpdatedAt = open.UpdatedAt.AddSeconds(-1) }, changeSetId, "{\"x\":1}", Now.AddSeconds(30), ledger: true), default))
            .Should().Be(TimelineStageOutcome.Conflict);

        for (int i = 0; i < TimelineToolStoreLimits.WritesPerMinute; i++)
            (await Store.TakeWriteSlotAsync(User, Project, Organization, Agent, Now.AddMinutes(1), ledger: true, default)).Should().BeTrue();
    }

    [Fact]
    public async Task Staged_record_exposes_the_values_written_in_the_outcome_json()
    {
        await SeedOneTimelineAsync();
        Guid changeSetId = Guid.NewGuid();
        TimelineAction action = Action(TimelineActionKind.AddNote);
        JsonObject body = new()
        {
            [TimelineStagedSet.StagedKey] = JsonSerializer.SerializeToNode(new[] { action }, TimelineStagedSet.StagedJson),
            [TimelineActionBindings.BoundKey] = JsonSerializer.SerializeToNode(new string?[][] { [] }, TimelineStagedSet.StagedJson),
            [TimelineStagedSet.SeqKey] = JsonSerializer.SerializeToNode(new[] { 4 }, TimelineStagedSet.StagedJson),
            [TimelineStagedSet.NextSeqKey] = 8,
            [TimelineStagedSet.OpsKey] = JsonSerializer.SerializeToNode(new[] { new List<JsonObject> { MarkerOp("op", 20) } }, TimelineStagedSet.StagedJson),
            [TimelineStagedSet.OpsAfterSeqKey] = 4,
            [TimelineStagedSet.RevisionKey] = 7
        };
        string outcomeJson = body.ToJsonString();

        await Store.StageAsync(StageRequest(null, changeSetId, outcomeJson), default);
        TimelineToolChangeSet set = (await Store.FindChangeSetByIdAsync(changeSetId, default))!;

        set.OutcomeJson.Should().Be(outcomeJson);
        set.Actions.Should().ContainSingle().Which.Kind.Should().Be(TimelineActionKind.AddNote);
        set.Bound.Should().ContainSingle();
        set.Seqs.Should().Equal(4);
        set.NextSeq.Should().Be(8);
        set.Ops.Should().ContainSingle().Which.Should().ContainSingle();
        set.OpsAfterSeq.Should().Be(4);
        set.Revision.Should().Be(7);
    }

    [Fact]
    public async Task Find_open_change_set_ignores_expired_and_other_users()
    {
        await SeedOneTimelineAsync();
        Guid changeSetId = Guid.NewGuid();
        await Store.StageAsync(StageRequest(null, changeSetId, "{}"), default);

        (await Store.FindOpenChangeSetAsync(Project, TimelineId, User, Agent, Now, default))!.Id.Should().Be(changeSetId);
        (await Store.FindOpenChangeSetAsync(Project, TimelineId, Other, Agent, Now, default)).Should().BeNull();
        (await Store.FindChangeSetAsync(Project, TimelineId, Other, Agent, changeSetId, default)).Should().BeNull();

        await ExpireChangeSetAsync(changeSetId, Now.AddSeconds(-1));
        (await Store.FindOpenChangeSetAsync(Project, TimelineId, User, Agent, Now, default)).Should().BeNull();
    }

    [Fact]
    public async Task Decide_decides_once_and_names_not_found_for_a_foreign_set()
    {
        await SeedOneTimelineAsync();
        Guid changeSetId = Guid.NewGuid();
        await Store.StageAsync(StageRequest(null, changeSetId, "{}"), default);
        TimelineToolChangeSet set = (await Store.FindChangeSetByIdAsync(changeSetId, default))!;

        (await Store.DecideAsync(new TimelineDecideRequest(Project, TimelineId, User, changeSetId, true, Now.AddSeconds(1), set.UpdatedAt.AddSeconds(-1)), default))
            .Should().Be(TimelineDecideOutcome.NotPending);
        (await ReadRowAsync(changeSetId)).Status.Should().Be("pending");
        (await Store.DecideAsync(new TimelineDecideRequest(Project, TimelineId, User, changeSetId, true, Now.AddSeconds(1), set.UpdatedAt), default))
            .Should().Be(TimelineDecideOutcome.Decided);
        (await Store.DecideAsync(new TimelineDecideRequest(Project, TimelineId, User, changeSetId, true, Now.AddSeconds(2), null), default))
            .Should().Be(TimelineDecideOutcome.NotPending);
        (await Store.DecideAsync(new TimelineDecideRequest(Project, TimelineId, Other, changeSetId, true, Now.AddSeconds(3), null), default))
            .Should().Be(TimelineDecideOutcome.NotFound);
        (await ReadRowAsync(changeSetId)).Status.Should().Be("accepted");
    }

    [Fact]
    public async Task Commit_advances_the_revision_and_accepts_the_set()
    {
        await SeedOneTimelineAsync();
        Guid changeSetId = Guid.NewGuid();
        await Store.StageAsync(StageRequest(null, changeSetId, "{}"), default);
        TimelineToolChangeSet set = (await Store.FindChangeSetByIdAsync(changeSetId, default))!;

        TimelineStoreCommitResult result = await Store.CommitAsync(new TimelineStoreCommitRequest(
            Project, TimelineId, User, changeSetId, 1, DocumentJson(), "[]", Now.AddSeconds(1), set.UpdatedAt), default);

        result.Status.Should().Be(TimelineStoreCommitStatus.Committed);
        result.Revision.Should().Be(2);
        (await Store.ReadHeadRevisionAsync(Project, TimelineId, default)).Should().Be(2);
        (await ReadRowAsync(changeSetId)).Status.Should().Be("accepted");
    }

    [Fact]
    public async Task Commit_reports_conflict_when_the_base_revision_is_stale()
    {
        await SeedOneTimelineAsync();
        Guid first = Guid.NewGuid();
        await Store.StageAsync(StageRequest(null, first, "{}"), default);
        TimelineToolChangeSet firstSet = (await Store.FindChangeSetByIdAsync(first, default))!;
        (await Store.CommitAsync(new TimelineStoreCommitRequest(
            Project, TimelineId, User, first, 1, DocumentJson(), "[]", Now.AddSeconds(1), firstSet.UpdatedAt), default))
            .Status.Should().Be(TimelineStoreCommitStatus.Committed);

        Guid second = Guid.NewGuid();
        await Store.StageAsync(StageRequest(null, second, "{}", Now.AddSeconds(2), baseRevision: 2), default);
        TimelineStoreCommitResult stale = await Store.CommitAsync(new TimelineStoreCommitRequest(
            Project, TimelineId, User, second, 1, DocumentJson(), "[]", Now.AddSeconds(3), null), default);

        stale.Status.Should().Be(TimelineStoreCommitStatus.Conflict);
        stale.Revision.Should().Be(2);
        (await Store.ReadHeadRevisionAsync(Project, TimelineId, default)).Should().Be(2);
        (await ReadRowAsync(second)).Status.Should().Be("pending");
    }

    [Fact]
    public async Task Commit_rolls_back_when_the_set_snapshot_moved()
    {
        await SeedOneTimelineAsync();
        Guid changeSetId = Guid.NewGuid();
        await Store.StageAsync(StageRequest(null, changeSetId, "{}"), default);
        TimelineToolChangeSet set = (await Store.FindChangeSetByIdAsync(changeSetId, default))!;

        TimelineStoreCommitResult result = await Store.CommitAsync(new TimelineStoreCommitRequest(
            Project, TimelineId, User, changeSetId, 1, DocumentJson(), "[]", Now.AddSeconds(1), set.UpdatedAt.AddSeconds(-5)), default);

        result.Status.Should().Be(TimelineStoreCommitStatus.NotAccepted);
        (await Store.ReadHeadRevisionAsync(Project, TimelineId, default)).Should().Be(1);
        (await ReadRowAsync(changeSetId)).Status.Should().Be("pending");
    }

    [Fact]
    public async Task Commit_reports_gone_when_the_timeline_vanished()
    {
        await SeedOneTimelineAsync();
        Guid changeSetId = Guid.NewGuid();
        await Store.StageAsync(StageRequest(null, changeSetId, "{}"), default);
        await DeleteTimelineAsync(TimelineId);

        TimelineStoreCommitResult result = await Store.CommitAsync(new TimelineStoreCommitRequest(
            Project, TimelineId, User, changeSetId, 1, DocumentJson(), "[]", Now.AddSeconds(1), null), default);

        result.Status.Should().Be(TimelineStoreCommitStatus.Gone);
    }

    [Fact]
    public async Task Take_write_slot_fills_the_window_after_sixty_writes()
    {
        await SeedOneTimelineAsync();
        for (int i = 0; i < TimelineToolStoreLimits.WritesPerMinute; i++)
            (await Store.TakeWriteSlotAsync(User, Project, Organization, Agent, Now, ledger: true, default)).Should().BeTrue();

        (await Store.WriteWindowFullAsync(User, Project, Agent, Now, default)).Should().BeTrue();
        (await Store.TakeWriteSlotAsync(User, Project, Organization, Agent, Now, ledger: true, default)).Should().BeFalse();
        (await Store.TakeWriteSlotAsync(User, Project, Organization, Agent, Now.AddMinutes(2), ledger: true, default)).Should().BeTrue();
    }

    [Fact]
    public async Task Offered_audio_is_the_projects_audio_files_in_name_order()
    {
        await SeedOneTimelineAsync();
        Guid b = Guid.NewGuid();
        Guid a = Guid.NewGuid();
        Guid video = Guid.NewGuid();
        await SeedAudioAsync(Project, b, "b.wav");
        await SeedAudioAsync(Project, a, "a.wav");
        await SeedAudioAsync(Project, video, "clip.mp4");

        IReadOnlyList<TimelineAudioFile> audio = await Store.OfferedAudioAsync(Project, default);

        audio.Select(file => file.Name).Should().Equal("a.wav", "b.wav");
    }

    [Fact]
    public async Task The_runner_stages_applies_and_rejects_on_this_store()
    {
        await SeedOneTimelineAsync();
        TimelineToolDocument timeline = (await Store.FindTimelineAsync(Project, TimelineId, default))!;
        TimelineToolRunner runner = new(Store, Delegates());
        TimelineOpenSession session = await runner.OpenAsync(timeline, Project, User, Agent, Now, default);
        TimelineAction action = Action(TimelineActionKind.AddNote);
        Guid changeSetId = Guid.NewGuid();

        TimelineStageOutcome staged = await runner.StageActionsAsync(new TimelineStageActionsRequest(
            Project, TimelineId, 1, Document(), session.View!, session.Fps, User, Organization, Agent, "label",
            changeSetId, Now, session.Open, session.StoredSeq, session.NextSeq, [action], [action], [], null), default);

        staged.Should().Be(TimelineStageOutcome.Staged);
        TimelineToolChangeSet set = (await Store.FindOpenChangeSetAsync(Project, TimelineId, User, Agent, Now, default))!;
        set.Actions.Should().ContainSingle();
        set.Seqs.Should().Equal(1);
        set.NextSeq.Should().Be(2);

        string applied = await runner.ApplyAsync(new TimelineApplyRequest(
            Project, TimelineId, 1, Document(), session.View!, session.Fps, User, Organization, Agent, Now,
            null, 1, 1, set), default);

        JsonObject answer = Parse(applied);
        answer["ok"]!.GetValue<bool>().Should().BeTrue();
        answer["revision"]!.GetValue<int>().Should().Be(2);
        (await ReadRowAsync(changeSetId)).Status.Should().Be("accepted");
        (await ReadDocumentAsync(Project, TimelineId)).Should().Contain("marker");

        Guid rejected = Guid.NewGuid();
        await runner.StageActionsAsync(new TimelineStageActionsRequest(
            Project, TimelineId, 2, Document(), session.View!, session.Fps, User, Organization, Agent, "label",
            rejected, Now.AddMinutes(1), null, [], 1, [action], [action], [], null), default);
        TimelineToolChangeSet second = (await Store.FindOpenChangeSetAsync(Project, TimelineId, User, Agent, Now.AddMinutes(1), default))!;
        JsonObject rejection = Parse(await runner.RejectAsync(new TimelineRejectRequest(
            Project, TimelineId, User, Organization, Agent, Now.AddMinutes(2), null, second), default));
        rejection["ok"]!.GetValue<bool>().Should().BeTrue();
        rejection["state"]!.GetValue<string>().Should().Be("rejected");
    }

    private static TimelineToolDelegates Delegates() =>
        new(
            CompileAsync: (projectId, batches, document, view, fps, aliases, ct) =>
                Task.FromResult<(IReadOnlyList<TimelineProposalGroup>, List<string>)>(
                    ([new TimelineProposalGroup("1 change",
                        JsonSerializer.SerializeToElement(new List<JsonObject> { MarkerOp("applied", 10) }), [], false, null)], [])),
            PrepareAnchorViewAsync: (projectId, document, view, actions, ct) =>
                Task.FromResult((view, new Dictionary<string, string>())),
            ReconcileAsync: (projectId, document, ct) => Task.FromResult(document),
            ValidateAsync: (projectId, document, ct) => Task.FromResult<IReadOnlyList<(string Path, string Message)>>([]),
            UnplacedAnchorsAsync: (projectId, document, ct) => Task.FromResult(new JsonArray()));
}

public sealed class SqliteTimelineToolStoreContractTests : TimelineToolStoreContractTests
{
    private string _root = null!;
    private LocalStore _local = null!;

    protected override Task<ITimelineToolStore> CreateStoreAsync()
    {
        _root = Path.Combine(Path.GetTempPath(), "reelbolt-m4-4-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _local = new LocalStore(_root);
        return Task.FromResult<ITimelineToolStore>(new SqliteTimelineToolStore(_local, new TimelineStore(_local)));
    }

    public override Task DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_root, recursive: true);
        return Task.CompletedTask;
    }

    protected override Task SeedTimelineAsync(
        Guid projectId, Guid timelineId, string documentJson, DateTime created, DateTime updated, bool deleted = false)
    {
        using SqliteConnection connection = _local.Open();
        using (SqliteCommand project = connection.CreateCommand())
        {
            project.CommandText = "INSERT OR IGNORE INTO projects (id, name, path, created_at) VALUES ($id, 'P', $path, $created)";
            project.Parameters.AddWithValue("$id", projectId.ToString());
            project.Parameters.AddWithValue("$path", Path.Combine(_root, projectId.ToString("N")));
            project.Parameters.AddWithValue("$created", Stamp(created));
            project.ExecuteNonQuery();
        }

        using SqliteCommand timeline = connection.CreateCommand();
        timeline.CommandText =
            "INSERT INTO timelines (id, project_id, name, document_json, revision, created_at, updated_at, deleted_at) " +
            "VALUES ($id, $project, 't', $document, 1, $created, $updated, $deleted)";
        timeline.Parameters.AddWithValue("$id", timelineId.ToString());
        timeline.Parameters.AddWithValue("$project", projectId.ToString());
        timeline.Parameters.AddWithValue("$document", documentJson);
        timeline.Parameters.AddWithValue("$created", Stamp(created));
        timeline.Parameters.AddWithValue("$updated", Stamp(updated));
        timeline.Parameters.AddWithValue("$deleted", deleted ? Stamp(updated) : (object)DBNull.Value);
        timeline.ExecuteNonQuery();
        return Task.CompletedTask;
    }

    protected override Task SeedAudioAsync(Guid projectId, Guid fileId, string name)
    {
        string kind = name.EndsWith(".mp4", StringComparison.Ordinal) ? "video" : "audio";
        using SqliteConnection connection = _local.Open();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText =
            "INSERT INTO files (id, project_id, rel_path, size, mtime_ticks, sha256, kind, probe_json, state, indexed_at) " +
            "VALUES ($id, $project, $name, 1, 0, '', $kind, NULL, 'indexed', $now)";
        command.Parameters.AddWithValue("$id", fileId.ToString());
        command.Parameters.AddWithValue("$project", projectId.ToString());
        command.Parameters.AddWithValue("$name", name);
        command.Parameters.AddWithValue("$kind", kind);
        command.Parameters.AddWithValue("$now", Stamp(Now));
        command.ExecuteNonQuery();
        return Task.CompletedTask;
    }

    protected override Task ExpireChangeSetAsync(Guid changeSetId, DateTime expiresAt)
    {
        using SqliteConnection connection = _local.Open();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "UPDATE timeline_tool_change_sets SET expires_at = $expires WHERE id = $id";
        command.Parameters.AddWithValue("$expires", Stamp(expiresAt));
        command.Parameters.AddWithValue("$id", changeSetId.ToString());
        command.ExecuteNonQuery();
        return Task.CompletedTask;
    }

    protected override Task<(string Status, string? OutcomeJson)> ReadRowAsync(Guid changeSetId)
    {
        using SqliteConnection connection = _local.Open();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT status, outcome_json FROM timeline_tool_change_sets WHERE id = $id";
        command.Parameters.AddWithValue("$id", changeSetId.ToString());
        using SqliteDataReader reader = command.ExecuteReader();
        return Task.FromResult(reader.Read() ? (reader.GetString(0), reader.GetString(1)) : ("missing", null));
    }

    protected override Task DeleteTimelineAsync(Guid timelineId)
    {
        using SqliteConnection connection = _local.Open();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "DELETE FROM timelines WHERE id = $id";
        command.Parameters.AddWithValue("$id", timelineId.ToString());
        command.ExecuteNonQuery();
        return Task.CompletedTask;
    }

    protected override Task<string?> ReadDocumentAsync(Guid projectId, Guid timelineId)
    {
        using SqliteConnection connection = _local.Open();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT document_json FROM timelines WHERE id = $id AND project_id = $project";
        command.Parameters.AddWithValue("$id", timelineId.ToString());
        command.Parameters.AddWithValue("$project", projectId.ToString());
        return Task.FromResult(command.ExecuteScalar() as string);
    }

    private static string Stamp(DateTime value) =>
        DateTime.SpecifyKind(value, DateTimeKind.Utc).ToString("O", System.Globalization.CultureInfo.InvariantCulture);
}

public sealed class EfTimelineToolStoreContractTests : TimelineToolStoreContractTests
{
    private InferenceApiDbContext _db = null!;
    private SqliteConnection _connection = null!;

    protected override Task<ITimelineToolStore> CreateStoreAsync()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        _db = new InferenceApiDbContext(new DbContextOptionsBuilder<InferenceApiDbContext>()
            .UseSqlite(_connection)
            .Options);
        _db.Database.EnsureCreated();
        return Task.FromResult<ITimelineToolStore>(new EfTimelineToolStore(_db, storage: null, NullLogger.Instance));
    }

    public override async Task DisposeAsync()
    {
        await _db.DisposeAsync();
        await _connection.DisposeAsync();
        SqliteConnection.ClearAllPools();
    }

    protected override async Task SeedTimelineAsync(
        Guid projectId, Guid timelineId, string documentJson, DateTime created, DateTime updated, bool deleted = false)
    {
        if (!await _db.Projects.AnyAsync(project => project.Id == projectId))
        {
            _db.ApplicationUsers.Add(new ApplicationUser { Id = User, Email = $"{User:N}@t.local", DisplayName = "owner" });
            _db.Organizations.Add(new Organization
            {
                Id = Organization,
                Name = "org",
                Slug = "org-" + User.ToString("N"),
                Kind = ReelBolt.Shared.Tenancy.OrganizationKind.Personal
            });
            _db.Projects.Add(new Project { Id = projectId, Name = "P", OwnerId = User, OrganizationId = Organization });
        }

        _db.EditTimelines.Add(new EditTimelineEntity
        {
            Id = timelineId,
            ProjectId = projectId,
            Name = "t",
            DocumentJson = documentJson,
            Revision = 1,
            CreatedAt = created,
            UpdatedAt = updated,
            DeletedAt = deleted ? updated : null
        });
        await _db.SaveChangesAsync();
    }

    protected override async Task SeedAudioAsync(Guid projectId, Guid fileId, string name)
    {
        _db.ProjectFiles.Add(new ProjectFile
        {
            Id = fileId,
            ProjectId = projectId,
            OriginalFileName = name,
            StorageKey = $"projects/{projectId}/userFiles/{name}",
            MimeType = name.EndsWith(".mp4", StringComparison.Ordinal) ? "video/mp4" : "audio/wav",
            SizeBytes = 1
        });
        await _db.SaveChangesAsync();
    }

    protected override async Task ExpireChangeSetAsync(Guid changeSetId, DateTime expiresAt)
    {
        EditTimelineChangeSet row = await _db.EditTimelineChangeSets.SingleAsync(set => set.Id == changeSetId);
        row.ExpiresAt = expiresAt;
        await _db.SaveChangesAsync();
    }

    protected override async Task<(string Status, string? OutcomeJson)> ReadRowAsync(Guid changeSetId)
    {
        EditTimelineChangeSet row = await _db.EditTimelineChangeSets.AsNoTracking().SingleAsync(set => set.Id == changeSetId);
        return (row.Status.ToString().ToLowerInvariant(), row.OutcomeJson);
    }

    protected override async Task DeleteTimelineAsync(Guid timelineId)
    {
        _db.EditTimelines.Remove(await _db.EditTimelines.SingleAsync(timeline => timeline.Id == timelineId));
        await _db.SaveChangesAsync();
    }

    protected override async Task<string?> ReadDocumentAsync(Guid projectId, Guid timelineId) =>
        (await _db.EditTimelines.AsNoTracking().SingleOrDefaultAsync(
            timeline => timeline.Id == timelineId && timeline.ProjectId == projectId))?.DocumentJson;
}
