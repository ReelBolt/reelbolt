using System.Security.Cryptography;
using AwesomeAssertions;
using Xunit;

namespace ReelBolt.Engine.Local.Tests;

public sealed class FootageIndexingIdentityTests
{
    private sealed class RewritingPasses(DateTime originalMtime) : IFootagePasses
    {
        public string VersionOf(string kind) => "v";

        public async Task<FootagePassOutcome> RunAsync(
            string passPath, string probeJson, string kind, CancellationToken cancellationToken)
        {
            await File.WriteAllTextAsync(passPath, "B", cancellationToken);
            await File.WriteAllTextAsync(passPath, "A", cancellationToken);
            File.SetLastWriteTimeUtc(passPath, originalMtime);
            return new FootagePassOutcome(kind, "v", "{\"shots\":[]}", null);
        }
    }

    [Fact]
    public async Task A_rewrite_that_restores_the_bytes_and_mtime_is_not_stored()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        string root = Path.Combine(Path.GetTempPath(), "reelbolt-index-identity-" + Guid.NewGuid().ToString("N"));
        string projectDirectory = Path.Combine(root, "p");
        Directory.CreateDirectory(projectDirectory);
        try
        {
            string clip = Path.Combine(projectDirectory, "clip.mp4");
            await File.WriteAllTextAsync(clip, "A");
            var info = new FileInfo(clip);
            DateTime mtime = info.LastWriteTimeUtc;
            string sha = Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(clip)));

            var store = new LocalStore(root);
            ProjectRecord project = store.UpsertProject("p", projectDirectory);
            store.InsertFile(new FileRecord(
                Guid.NewGuid(), project.Id, "clip.mp4", info.Length, mtime.Ticks, sha, FileKinds.Video,
                "{\"durationSec\":1,\"hasAudio\":false}", FileStates.Indexed, DateTimeOffset.UtcNow));

            var indexer = new FootageIndexer(store, new RewritingPasses(mtime));
            int ran = await indexer.ProcessPendingAsync(CancellationToken.None);

            ran.Should().Be(0);
            store.GetAnalysis(sha, FootageKinds.Shots, "v").Should().BeNull();
            store.ListFiles(project.Id).Single().Sha256.Should().Be(sha);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }
}
