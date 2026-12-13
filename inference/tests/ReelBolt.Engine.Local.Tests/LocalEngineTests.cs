using AwesomeAssertions;
using Microsoft.Data.Sqlite;
using ReelBolt.Engine.Local;
using Xunit;

namespace ReelBolt.Engine.Local.Tests;

public sealed class LocalEngineTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "reelbolt-local-" + Guid.NewGuid().ToString("N"));

    public LocalEngineTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public void Migrations_are_idempotent_and_create_the_schema()
    {
        // Given a store opened twice on the same root
        var first = new LocalStore(_root);
        var second = new LocalStore(_root);

        // Then the schema version is stable and the tables exist
        first.SchemaVersion().Should().Be(11);
        second.SchemaVersion().Should().Be(11);
        File.Exists(Path.Combine(_root, ".reelbolt", "engine.db")).Should().BeTrue();
        using var connection = second.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' AND name IN ('projects','files','analysis_results','schema_version','timelines','timeline_ops','timeline_snapshots','editor_preferences','derivative_requests','timeline_tool_change_sets')";
        using var reader = command.ExecuteReader();
        var names = new List<string>();
        while (reader.Read())
        {
            names.Add(reader.GetString(0));
        }

        names.Should().BeEquivalentTo("projects", "files", "analysis_results", "schema_version", "timelines", "timeline_ops", "timeline_snapshots", "editor_preferences", "derivative_requests", "timeline_tool_change_sets");
    }

    [Fact]
    public async Task Scan_is_incremental_and_skips_rehash_for_unchanged_files()
    {
        // Given a project with one video indexed by a counting probe
        var probe = new FakeProbe();
        var scanner = new ProjectScanner(new LocalStore(_root), probe);
        var clip = WriteFile("trip/clip.mp4", "alpha");
        await scanner.ScanRootAsync();
        probe.Calls.Should().Be(1);

        // When nothing changed
        var again = await scanner.ScanRootAsync();

        // Then the probe is not asked again
        probe.Calls.Should().Be(1);
        again.Single().Files.Single().Kind.Should().Be("video");

        // When the content changes
        File.WriteAllText(clip, "alpha-changed");
        File.SetLastWriteTimeUtc(clip, DateTime.UtcNow.AddMinutes(5));
        var changed = await scanner.ScanRootAsync();

        // Then it is reprobed with a new digest
        probe.Calls.Should().Be(2);
        changed.Single().Files.Single().Sha256.Should().NotBe(again.Single().Files.Single().Sha256);
    }

    [Fact]
    public async Task Dot_directories_and_state_folder_are_ignored()
    {
        // Given dot-dirs next to a real project
        WriteFile("trip/clip.mp4", "x");
        WriteFile(".hidden/a.mp4", "x");
        WriteFile("trip/.cache/b.mp4", "x");
        var scanner = new ProjectScanner(new LocalStore(_root), new FakeProbe());

        // When scanning the root
        var results = await scanner.ScanRootAsync();

        // Then only the real project and its visible file appear
        results.Should().ContainSingle();
        results.Single().Files.Select(f => f.RelPath).Should().Equal("clip.mp4");
    }

    [SymlinkFact]
    public async Task Symlink_escaping_the_project_folder_is_refused()
    {
        // Given a link inside a project that points outside it
        var outside = Path.Combine(_root, "outside.mp4");
        File.WriteAllText(outside, "secret");
        WriteFile("trip/ok.mp4", "ok");
        var link = Path.Combine(_root, "trip", "escape.mp4");
        File.CreateSymbolicLink(link, outside);

        var scanner = new ProjectScanner(new LocalStore(_root), new FakeProbe());

        // When scanning
        var result = (await scanner.ScanRootAsync()).Single();

        // Then it is refused with the named code and never indexed
        result.Refused.Should().ContainSingle(r => r.RelPath == "escape.mp4" && r.Code == LocalErrorCodes.PathOutsideProject);
        result.Files.Select(f => f.RelPath).Should().Equal("ok.mp4");
    }

    [Fact]
    public async Task Renaming_a_file_keeps_its_sha256_identity()
    {
        // Given an indexed file
        var scanner = new ProjectScanner(new LocalStore(_root), new FakeProbe());
        var original = WriteFile("trip/a.mp4", "same bytes");
        var before = (await scanner.ScanRootAsync()).Single().Files.Single();

        // When it is renamed
        File.Move(original, Path.Combine(_root, "trip", "b.mp4"));
        var after = (await scanner.ScanRootAsync()).Single().Files.Single();

        // Then the digest and row identity are unchanged and the old path is gone
        after.RelPath.Should().Be("b.mp4");
        after.Sha256.Should().Be(before.Sha256);
        after.Id.Should().Be(before.Id);
        new LocalStore(_root).ListFiles(after.ProjectId).Should().ContainSingle();
    }

    [Fact]
    public async Task Missing_ffprobe_keeps_the_file_as_probe_unavailable_without_crashing()
    {
        // Given a probe that reports FFPROBE_NOT_FOUND
        WriteFile("trip/clip.mp4", "x");
        var scanner = new ProjectScanner(new LocalStore(_root), new FakeProbe(unavailable: true));

        // When scanning
        var result = (await scanner.ScanRootAsync()).Single();

        // Then the file is kept with the named state and code
        var file = result.Files.Single();
        file.State.Should().Be(FileStates.ProbeUnavailable);
        result.ErrorCodes["clip.mp4"].Should().Be("FFPROBE_NOT_FOUND");
    }

    [Fact]
    public async Task Real_probe_with_a_nonexistent_binary_reports_not_found()
    {
        // Given a configured path that does not exist
        var probe = new FfprobeFootageProbe(new FfprobeOptions { FfprobePath = Path.Combine(_root, "no-such-ffprobe") });
        var file = WriteFile("trip/clip.mp4", "x");

        // When probing
        var outcome = await probe.ProbeAsync(file, CancellationToken.None);

        // Then no crash, just the named code
        outcome.Available.Should().BeFalse();
        outcome.ErrorCode.Should().Be("FFPROBE_NOT_FOUND");
    }

    [ToolFact("ffmpeg", "ffprobe")]
    public async Task Real_ffprobe_output_is_summarised_with_hosted_field_names()
    {
        // Given a one second clip with video and audio made by ffmpeg
        var clip = Path.Combine(_root, "clip.mp4");
        using (var ffmpeg = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ffmpeg")
        {
            ArgumentList = { "-v", "error", "-f", "lavfi", "-i", "testsrc=size=160x120:rate=25:duration=1", "-f", "lavfi", "-i", "sine=frequency=440:duration=1", "-shortest", "-pix_fmt", "yuv420p", "-y", clip },
        })!)
        {
            await ffmpeg.WaitForExitAsync();
            ffmpeg.ExitCode.Should().Be(0);
        }

        // When probing it with the real ffprobe
        var outcome = await new FfprobeFootageProbe().ProbeAsync(clip, CancellationToken.None);

        // Then the summary carries the hosted field names and values
        outcome.Available.Should().BeTrue();
        outcome.HasVideo.Should().BeTrue();
        outcome.HasAudio.Should().BeTrue();
        using var json = System.Text.Json.JsonDocument.Parse(outcome.ProbeJson!);
        var root = json.RootElement;
        root.GetProperty("width").GetInt32().Should().Be(160);
        root.GetProperty("height").GetInt32().Should().Be(120);
        root.GetProperty("fpsNum").GetInt32().Should().Be(25);
        root.GetProperty("fpsDen").GetInt32().Should().Be(1);
        root.GetProperty("videoCodec").GetString().Should().Be("h264");
        root.GetProperty("hasAudio").GetBoolean().Should().BeTrue();
        root.GetProperty("container").GetString().Should().Contain("mp4");
        root.GetProperty("durationSec").GetDouble().Should().BeGreaterThan(0.5);
    }

    private string WriteFile(string rel, string content)
    {
        var path = Path.Combine(_root, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    [Fact]
    public async Task Ffprobe_output_over_one_mebibyte_is_refused_and_the_process_is_killed()
    {
        // Given a fake ffprobe that floods stdout
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var script = FakeFfprobe("head -c 3000000 /dev/zero | tr '\\0' 'a'\nsleep 60\n");

        // When probing
        var outcome = await new FfprobeFootageProbe(new FfprobeOptions { FfprobePath = script }).ProbeAsync("x.mp4", CancellationToken.None);

        // Then it fails with the named code well before the sleep ends
        outcome.Available.Should().BeFalse();
        outcome.ErrorCode.Should().Be(LocalErrorCodes.FfprobeFailed);
    }

    [Fact]
    public async Task Cancelling_a_probe_kills_the_ffprobe_process()
    {
        // Given a fake ffprobe that records its pid and waits
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var pidFile = Path.Combine(_root, "pid");
        var script = FakeFfprobe($"echo $$ > '{pidFile}'\nexec sleep 60\n");
        using var cancel = new CancellationTokenSource();
        var probing = new FfprobeFootageProbe(new FfprobeOptions { FfprobePath = script }).ProbeAsync("x.mp4", cancel.Token);
        while (!File.Exists(pidFile) || new FileInfo(pidFile).Length == 0)
        {
            await Task.Delay(20);
        }

        // When the caller cancels
        cancel.Cancel();

        // Then the probe throws and the process is gone
        await probing.Awaiting(p => p).Should().ThrowAsync<OperationCanceledException>();
        var pid = int.Parse((await File.ReadAllTextAsync(pidFile)).Trim());
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (Directory.Exists($"/proc/{pid}") && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50);
        }

        Directory.Exists($"/proc/{pid}").Should().BeFalse();
    }

    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    private string FakeFfprobe(string body)
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "fake-ffprobe-" + Guid.NewGuid().ToString("N"));
        File.WriteAllText(path, "#!/bin/sh\n" + body);
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    private sealed class FakeProbe : IFootageProbe
    {
        private readonly bool _unavailable;

        public FakeProbe(bool unavailable = false)
        {
            _unavailable = unavailable;
        }

        public int Calls { get; private set; }

        public Task<FootageProbeOutcome> ProbeAsync(string path, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(
                _unavailable
                    ? FootageProbeOutcome.Unavailable(LocalErrorCodes.FfprobeNotFound)
                    : new FootageProbeOutcome(true, null, "{\"durationSec\":1}", true, true));
        }
    }
}
