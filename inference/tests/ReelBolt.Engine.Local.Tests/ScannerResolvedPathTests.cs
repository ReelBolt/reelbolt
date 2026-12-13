using System.Security.Cryptography;
using AwesomeAssertions;
using Xunit;

namespace ReelBolt.Engine.Local.Tests;

public sealed class ScannerResolvedPathTests
{
    private sealed class RecordingProbe : IFootageProbe
    {
        public List<string> Paths { get; } = [];

        public Task<FootageProbeOutcome> ProbeAsync(string path, CancellationToken cancellationToken)
        {
            Paths.Add(path);
            return Task.FromResult(new FootageProbeOutcome(
                true, null, "{\"durationSec\":1,\"hasVideo\":true,\"hasAudio\":false}", true, false));
        }
    }

    [SymlinkFact]
    public async Task The_scanner_reads_the_resolved_link_target_and_refuses_an_escape()
    {
        string root = Path.Combine(Path.GetTempPath(), "reelbolt-scan-resolve-" + Guid.NewGuid().ToString("N"));
        string project = Path.Combine(root, "p");
        Directory.CreateDirectory(Path.Combine(project, "sub"));
        try
        {
            string real = Path.Combine(project, "real.mp4");
            await File.WriteAllTextAsync(real, "inside-bytes");
            File.CreateSymbolicLink(Path.Combine(project, "sub", "link.mp4"), Path.Combine("..", "real.mp4"));
            string outside = Path.Combine(root, "outside.mp4");
            await File.WriteAllTextAsync(outside, "outside-bytes");
            File.CreateSymbolicLink(Path.Combine(project, "escape.mp4"), Path.Combine("..", "outside.mp4"));

            var store = new LocalStore(root);
            var probe = new RecordingProbe();
            ProjectScanResult result = await new ProjectScanner(store, probe).ScanProjectAsync(project);

            result.Files.Select(file => file.RelPath).Should().Contain("sub/link.mp4");
            result.Refused.Should().ContainSingle(refused => refused.RelPath == "escape.mp4")
                .Which.Code.Should().Be(LocalErrorCodes.PathOutsideProject);
            string resolved = ResolvedPath.TryOf(real)!;
            probe.Paths.Should().Contain(resolved);
            probe.Paths.Should().NotContain(ResolvedPath.TryOf(outside)!);
            FileRecord linked = result.Files.Single(file => file.RelPath == "sub/link.mp4");
            linked.Sha256.Should().Be(Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(real))));
            linked.Size.Should().Be(new FileInfo(real).Length);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }
}
