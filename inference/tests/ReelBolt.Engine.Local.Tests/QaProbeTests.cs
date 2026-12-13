using AwesomeAssertions;
using Microsoft.Data.Sqlite;
using Xunit;

namespace ReelBolt.Engine.Local.Tests;

public sealed class VersionAndRewriteTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "reelbolt-rewrite-" + Guid.NewGuid().ToString("N"));

    public VersionAndRewriteTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task A_rewrite_keeping_size_and_mtime_is_analysed_once_under_its_new_digest()
    {
        // Given an indexed file that is rewritten with other bytes of the same length and the same modification time
        var folder = Path.Combine(_root, "trip");
        Directory.CreateDirectory(folder);
        var clip = Path.Combine(folder, "clip.mp4");
        File.WriteAllText(clip, "0123456789");
        var store = new LocalStore(_root);
        var scanner = new ProjectScanner(store, new ConstantProbe());
        await scanner.ScanRootAsync();
        var row = store.ListFiles(store.ListProjects().Single().Id).Single();
        File.WriteAllText(clip, "abcdefghij");
        File.SetLastWriteTimeUtc(clip, new DateTime(row.MtimeTicks, DateTimeKind.Utc));
        await scanner.ScanRootAsync();
        var passes = new HardeningTests.ScriptedPasses();
        var indexer = new FootageIndexer(store, passes);

        // When the indexer wakes twice
        await indexer.ProcessPendingAsync(CancellationToken.None);
        var firstRuns = passes.Runs.Count;
        await indexer.ProcessPendingAsync(CancellationToken.None);

        // Then the second wake runs no pass again and the results sit under the digest of the new bytes
        firstRuns.Should().BeGreaterThan(0);
        passes.Runs.Count.Should().Be(firstRuns);
        var current = store.ListFiles(row.ProjectId).Single();
        current.Sha256.Should().NotBe(row.Sha256);
        store.AnalysisKeys(row.Sha256).Should().BeEmpty();
        store.AnalysisKeys(current.Sha256).Should().NotBeEmpty();
    }

    [Fact]
    public void A_reader_after_a_version_bump_does_not_serve_the_old_version()
    {
        // Given stored shots under version 1
        var store = new LocalStore(_root);
        var project = store.UpsertProject("p", Path.Combine(_root, "p"));
        var file = new FileRecord(Guid.NewGuid(), project.Id, "a.mp4", 1, 1, "sha-a", FileKinds.Video, "{}", FileStates.Indexed, DateTimeOffset.UtcNow);
        store.InsertFile(file);
        store.SaveAnalysis(new AnalysisRecord("sha-a", FootageKinds.Shots, "1", "{\"shots\":[{\"startSec\":0,\"endSec\":1}],\"truncated\":false}", null, DateTimeOffset.UtcNow));

        // When reading shots with the pass now at a newer version
        var answer = new AnalysisReader(store, _ => "2").Read(project.Id, new AnalysisRequest($"file:{file.Id:D}", "shots"));

        // Then the stale version is not served as ready
        answer.Status.Should().NotBe(AnalysisStatus.Ready);
    }

    private sealed class ConstantProbe : IFootageProbe
    {
        public Task<FootageProbeOutcome> ProbeAsync(string path, CancellationToken cancellationToken) =>
            Task.FromResult(new FootageProbeOutcome(true, null, "{\"hasAudio\":true}", true, true));
    }
}
