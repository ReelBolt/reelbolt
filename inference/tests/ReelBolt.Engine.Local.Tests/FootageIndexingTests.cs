using System.Collections.Concurrent;
using AwesomeAssertions;
using Microsoft.Data.Sqlite;
using ReelBolt.Engine.Local.Bridge;
using Xunit;

namespace ReelBolt.Engine.Local.Tests;

public sealed class FootageIndexingTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "reelbolt-index-" + Guid.NewGuid().ToString("N"));
    private readonly LocalStore _store;
    private readonly FakePasses _passes = new();
    private readonly ProjectScanner _scanner;
    private readonly FootageIndexer _indexer;

    public FootageIndexingTests()
    {
        Directory.CreateDirectory(_root);
        _store = new LocalStore(_root);
        _scanner = new ProjectScanner(_store, new FakeProbe());
        _indexer = new FootageIndexer(_store, _passes);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task Same_bytes_under_two_names_share_one_analysis()
    {
        // Given two files with identical bytes
        Write("trip/a.mp4", "same");
        Write("trip/b.mp4", "same");
        await _scanner.ScanRootAsync();

        // When indexing
        var ran = await _indexer.ProcessPendingAsync(CancellationToken.None);

        // Then each kind ran once and both files are indexed
        ran.Should().Be(4);
        _passes.Runs.Should().HaveCount(4);
        Files().Should().OnlyContain(f => f.State == FileStates.Indexed);
    }

    [Fact]
    public async Task Renaming_a_file_keeps_its_analysis()
    {
        // Given an indexed file
        var path = Write("trip/a.mp4", "bytes");
        await _scanner.ScanRootAsync();
        await _indexer.ProcessPendingAsync(CancellationToken.None);

        // When it is renamed and rescanned
        File.Move(path, Path.Combine(_root, "trip", "renamed.mp4"));
        await _scanner.ScanRootAsync();
        var ran = await _indexer.ProcessPendingAsync(CancellationToken.None);

        // Then nothing is recomputed
        ran.Should().Be(0);
        Files().Single().RelPath.Should().Be("renamed.mp4");
    }

    [Fact]
    public async Task A_version_bump_requeues_only_that_kind()
    {
        // Given an indexed file
        Write("trip/a.mp4", "bytes");
        await _scanner.ScanRootAsync();
        await _indexer.ProcessPendingAsync(CancellationToken.None);
        _passes.Runs.Clear();

        // When one pass changes version
        _passes.Versions[FootageKinds.Shots] = "shots-2";
        await _indexer.ProcessPendingAsync(CancellationToken.None);

        // Then only that kind runs again
        _passes.Runs.Should().Equal(FootageKinds.Shots);
    }

    [Fact]
    public async Task A_failure_is_recorded_and_not_retried_until_the_file_changes()
    {
        // Given a pass that fails for events
        _passes.Failing.Add(FootageKinds.Events);
        var path = Write("trip/a.mp4", "bytes");
        await _scanner.ScanRootAsync();
        await _indexer.ProcessPendingAsync(CancellationToken.None);
        var sha = Files().Single().Sha256;

        // Then a failure row exists
        var row = _store.GetAnalysis(sha, FootageKinds.Events, "1");
        row.Should().NotBeNull();
        row!.ErrorCode.Should().Be(FootageErrorCodes.PassFailed);
        Files().Single().State.Should().Be(FileStates.Indexed);

        // When indexing again nothing is retried
        _passes.Runs.Clear();
        (await _indexer.ProcessPendingAsync(CancellationToken.None)).Should().Be(0);

        // When the file changes it is analysed again
        File.WriteAllText(path, "other bytes");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(3));
        await _scanner.ScanRootAsync();
        Files().Single().State.Should().Be(FileStates.Changed);
        await _indexer.ProcessPendingAsync(CancellationToken.None);
        _passes.Runs.Should().Contain(FootageKinds.Events);
    }

    [Fact]
    public async Task Indexer_stops_on_cancellation_without_a_half_written_row()
    {
        // Given a pass that never finishes
        _passes.Block = true;
        Write("trip/a.mp4", "bytes");
        await _scanner.ScanRootAsync();
        using var cancel = new CancellationTokenSource();
        var run = _indexer.RunAsync(cancel.Token);
        await Eventually(() => _passes.Started > 0);

        // When shutting down
        cancel.Cancel();
        await run.WaitAsync(TimeSpan.FromSeconds(5));

        // Then it stopped and stored nothing for the interrupted kind
        _store.GetAnalysis(Files().Single().Sha256, FootageKinds.Silence, "1").Should().BeNull();
        Files().Single().State.Should().Be(FileStates.New);
    }

    [Fact]
    public async Task Watcher_debounces_bursts_then_rescans_and_wakes_the_indexer()
    {
        // Given a running watcher on a fake clock and fake source
        var clock = new FakeClock();
        var source = new FakeSource();
        var watcher = new FootageWatcher(_root, source, _scanner, _indexer, clock, TimeSpan.FromSeconds(1));
        using var cancel = new CancellationTokenSource();
        var run = watcher.RunAsync(cancel.Token);
        var indexing = _indexer.RunAsync(cancel.Token);
        var path = Write("trip/new.mp4", "fresh");

        // When changes keep arriving inside the debounce window
        source.Raise(path);
        await Eventually(() => clock.Pending == 1);
        clock.Advance(TimeSpan.FromMilliseconds(500));
        source.Raise(path);
        clock.Advance(TimeSpan.FromMilliseconds(500));
        await Eventually(() => clock.Pending == 1);

        // Then nothing has been scanned yet
        _store.ListProjects().Should().BeEmpty();

        // When the quiet period passes
        clock.Advance(TimeSpan.FromSeconds(1));

        // Then the file is indexed and analysed
        await Eventually(() => _store.ListProjects().Count == 1 && Files().Count == 1 && Files()[0].State == FileStates.Indexed);

        File.Delete(path);
        source.Raise(path);
        await Eventually(() => clock.Pending == 1);
        clock.Advance(TimeSpan.FromSeconds(1));
        await Eventually(() => Files().Count == 0);
        _store.AnalysisKeys(ShaOf("fresh")).Should().NotBeEmpty();

        cancel.Cancel();
        await Task.WhenAll(run, indexing).WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Polling_source_reports_the_root_when_no_watcher_can_exist()
    {
        // Given a root that does not exist, so a watcher cannot be created
        var clock = new FakeClock();
        var missing = Path.Combine(_root, "missing");
        using var source = new FolderChangeSource(missing, clock);
        var seen = new ConcurrentQueue<string>();
        source.Changed += seen.Enqueue;

        // When a poll interval passes
        source.UsesPolling.Should().BeTrue();
        await Eventually(() => clock.Pending == 1);
        clock.Advance(FolderChangeSource.PollInterval);

        // Then the root is reported
        await Eventually(() => !seen.IsEmpty);
        seen.Should().Contain(missing);
    }

    [ToolFact("ffmpeg", "ffprobe")]
    public async Task Real_passes_find_the_hard_cut_in_a_generated_clip()
    {
        // Given a 2 second clip with a tone and a hard cut from red to blue
        Directory.CreateDirectory(Path.Combine(_root, "clips"));
        var clip = Path.Combine(_root, "clips", "cut.mp4");
        using (var ffmpeg = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ffmpeg")
        {
            ArgumentList =
            {
                "-v", "error", "-f", "lavfi", "-i", "color=c=red:s=160x120:r=25:d=1", "-f", "lavfi", "-i", "color=c=blue:s=160x120:r=25:d=1",
                "-f", "lavfi", "-i", "sine=frequency=440:duration=2", "-filter_complex", "[0:v][1:v]concat=n=2:v=1:a=0[v]",
                "-map", "[v]", "-map", "2:a", "-pix_fmt", "yuv420p", "-y", clip,
            },
        })!)
        {
            await ffmpeg.WaitForExitAsync();
            ffmpeg.ExitCode.Should().Be(0);
        }

        var passes = new MediaAnalysisFootagePasses(null, Path.Combine(Path.GetTempPath(), "reelbolt-test-scratch-" + Guid.NewGuid().ToString("N")));
        var probe = await new MediaAnalysisFootageProbe().ProbeAsync(clip, CancellationToken.None);
        probe.Available.Should().BeTrue();

        // When running the shots pass and the whole indexer
        var shots = await passes.RunAsync(clip, probe.ProbeJson!, FootageKinds.Shots, CancellationToken.None);
        var scanner = new ProjectScanner(_store, new MediaAnalysisFootageProbe());
        await scanner.ScanRootAsync();
        await new FootageIndexer(_store, passes).ProcessPendingAsync(CancellationToken.None);

        // Then the cut splits the clip into two shots and every kind has a row
        shots.ErrorCode.Should().BeNull();
        using var json = System.Text.Json.JsonDocument.Parse(shots.Json!);
        json.RootElement.EnumerateObject().First(p => p.Value.ValueKind == System.Text.Json.JsonValueKind.Array).Value.GetArrayLength().Should().Be(2);
        var file = Files().Single();
        file.State.Should().Be(FileStates.Indexed);
        foreach (var kind in new[] { FootageKinds.Silence, FootageKinds.Shots, FootageKinds.Motion, FootageKinds.Events })
        {
            _store.GetAnalysis(file.Sha256, kind, passes.VersionOf(kind)).Should().NotBeNull(kind);
        }

        Directory.GetFiles(Path.Combine(_root, "clips")).Should().Equal(clip);
    }

    [Theory]
    [InlineData("transcript")]
    [InlineData("shot_captions")]
    [InlineData("shot_look")]
    public async Task Bridge_refuses_kinds_that_need_a_provider(string kind)
    {
        // Given the bridge passes
        var passes = new MediaAnalysisFootagePasses(null, Path.Combine(Path.GetTempPath(), "reelbolt-test-scratch-" + Guid.NewGuid().ToString("N")));

        // Then provider-backed kinds have no version and cannot be run
        var version = () => passes.VersionOf(kind);
        version.Should().Throw<ArgumentOutOfRangeException>();
        var run = async () => await passes.RunAsync("x.mp4", "{}", kind, CancellationToken.None);
        await run.Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    private string Write(string rel, string content)
    {
        var path = Path.Combine(_root, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    private IReadOnlyList<FileRecord> Files() => _store.ListProjects().SelectMany(p => _store.ListFiles(p.Id)).ToList();

    private static string ShaOf(string content) =>
        Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(content)));

    private static async Task Eventually(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("Condition not met in time.");
            }

            await Task.Delay(20);
        }
    }

    private sealed class FakeProbe : IFootageProbe
    {
        public Task<FootageProbeOutcome> ProbeAsync(string path, CancellationToken cancellationToken) =>
            Task.FromResult(new FootageProbeOutcome(true, null, "{\"hasAudio\":true}", true, true));
    }

    private sealed class FakePasses : IFootagePasses
    {
        private int _started;

        public ConcurrentDictionary<string, string> Versions { get; } = new();

        public List<string> Runs { get; } = [];

        public HashSet<string> Failing { get; } = [];

        public bool Block { get; set; }

        public int Started => _started;

        public string VersionOf(string kind) => Versions.GetValueOrDefault(kind, "1");

        public async Task<FootagePassOutcome> RunAsync(string path, string probeJson, string kind, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _started);
            if (Block)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }

            lock (Runs)
            {
                Runs.Add(kind);
            }

            if (Failing.Contains(kind))
            {
                throw new InvalidOperationException("boom");
            }

            return new FootagePassOutcome(kind, VersionOf(kind), "{\"ok\":true}", null);
        }
    }
}
