using AwesomeAssertions;
using Microsoft.Data.Sqlite;
using ReelBolt.Engine.Local;
using Xunit;

namespace ReelBolt.Engine.Local.Tests;

public sealed class WindowsGuardsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "reelbolt-winguard-" + Guid.NewGuid().ToString("N"));

    public WindowsGuardsTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        foreach (var entry in Directory.EnumerateFileSystemEntries(_root, "*", SearchOption.AllDirectories).Where(e => new FileInfo(e).LinkTarget is not null && Directory.Exists(e)))
        {
            Directory.Delete(entry);
        }

        Directory.Delete(FixturePaths.Raw(_root), recursive: true);
    }

    [WindowsOnlyFact]
    public async Task A_file_below_two_hundred_and_sixty_characters_is_opened_resolved_and_scanned()
    {
        // Given a project whose deepest file sits behind a path longer than 260 characters
        var project = Path.Combine(_root, "trip");
        var deep = Path.Combine(project, string.Join('\\', Enumerable.Repeat(new string('d', 40), 7)));
        var file = Path.Combine(deep, "clip.mp4");
        Directory.CreateDirectory(FixturePaths.Raw(deep));
        File.WriteAllText(FixturePaths.Raw(file), "long-path-bytes");
        file.Length.Should().BeGreaterThan(260);

        // When the guards and the scanner look at it
        using var stream = RegularFile.OpenRead(file);
        var resolved = ResolvedPath.TryOf(file);
        var result = await new ProjectScanner(new LocalStore(_root), new StubProbe()).ScanProjectAsync(project);

        // Then it opens, resolves inside the project and is indexed
        stream.Should().NotBeNull();
        RegularFile.Is(file).Should().BeTrue();
        resolved.Should().NotBeNull();
        ResolvedPath.IsInside(project, file).Should().BeTrue();
        result.Files.Should().ContainSingle(f => f.RelPath.EndsWith("/clip.mp4", StringComparison.Ordinal));
        result.Refused.Should().BeEmpty();
    }

    [WindowsSymlinkFact]
    public async Task A_junction_inside_a_project_that_leads_out_is_refused_and_never_followed()
    {
        // Given a project holding a junction to a folder outside it
        var project = Path.Combine(_root, "trip");
        var outside = Path.Combine(_root, "outside");
        Directory.CreateDirectory(project);
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(project, "ok.mp4"), "inside");
        File.WriteAllText(Path.Combine(outside, "secret.mp4"), "outside");
        FixturePaths.MakeJunction(Path.Combine(project, "junction"), outside).Should().BeTrue();
        var probe = new StubProbe();

        // When the project is scanned
        var result = await new ProjectScanner(new LocalStore(_root), probe).ScanProjectAsync(project);

        // Then the junction is refused with a named code and nothing behind it is read
        result.Refused.Should().ContainSingle(r => r.RelPath == "junction").Which.Code.Should().BeOneOf(LocalErrorCodes.PathOutsideProject, LocalErrorCodes.NotRegularFile);
        result.Files.Select(f => f.RelPath).Should().BeEquivalentTo("ok.mp4");
        probe.Paths.Should().NotContain(p => p.Contains("secret.mp4", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(null, FileAttributes.ReparsePoint, true)]
    [InlineData(null, FileAttributes.ReparsePoint | FileAttributes.Archive, true)]
    [InlineData("target", FileAttributes.ReparsePoint, false)]
    [InlineData(null, FileAttributes.Archive, false)]
    [InlineData(null, FileAttributes.Directory, false)]
    public void A_reparse_point_without_a_link_target_such_as_a_cloud_placeholder_is_opaque(string? linkTarget, FileAttributes attributes, bool opaque)
    {
        ProjectScanner.IsOpaqueReparsePoint(linkTarget, attributes).Should().Be(opaque);
    }

    [WindowsOnlyFact]
    public async Task Both_names_that_differ_only_in_case_are_refused_on_windows_when_the_folder_allows_them()
    {
        // Given a project folder made case sensitive and holding two names that differ only in case
        var project = Path.Combine(_root, "trip");
        Directory.CreateDirectory(project);
        FixturePaths.RunTool("fsutil.exe", $"file setCaseSensitiveInfo \"{project}\" enable").Should().Be(0);
        File.WriteAllText(Path.Combine(project, "Clip.mp4"), "one");
        File.WriteAllText(Path.Combine(project, "clip.mp4"), "two");

        // When the project is scanned on a host that compares names without regard to case
        var result = await new ProjectScanner(new LocalStore(_root), new StubProbe()).ScanProjectAsync(project);

        // Then both are refused with the named reason, so a planted twin never wins
        result.Files.Should().BeEmpty();
        result.Refused.Select(r => (r.RelPath, r.Code)).Should().BeEquivalentTo([("Clip.mp4", LocalErrorCodes.PathCaseDuplicate), ("clip.mp4", LocalErrorCodes.PathCaseDuplicate)]);
    }

    [Fact]
    public async Task The_watcher_folds_folder_names_by_the_hosts_case_rules_and_ignores_a_name_that_only_starts_with_dots()
    {
        // Given a running watcher
        var store = new LocalStore(_root);
        var clock = new FakeClock();
        var source = new FakeSource();
        var watcher = new FootageWatcher(_root, source, new ProjectScanner(store, new StubProbe()), new FootageIndexer(store, new NoPasses()), clock);
        using var cancel = new CancellationTokenSource();
        var run = watcher.RunAsync(cancel.Token);

        // When changes arrive in one folder under two letter cases, in a dotted hidden folder, and outside the root
        source.Raise(Path.Combine(_root, "Trip", "a.mp4"));
        source.Raise(Path.Combine(_root, "TRIP", "b.mp4"));
        source.Raise(Path.Combine(_root, "..hidden", "c.mp4"));
        source.Raise(Path.Combine(_root, "..", "elsewhere", "d.mp4"));

        // Then the host decides whether the two spellings are one folder, and the other two are ignored
        watcher.PendingFolderCount.Should().Be(OperatingSystem.IsWindows() ? 1 : 2);
        cancel.Cancel();
        await run.WaitAsync(TimeSpan.FromSeconds(5));
    }

    private sealed class NoPasses : IFootagePasses
    {
        public string VersionOf(string kind) => "1";

        public Task<FootagePassOutcome> RunAsync(string path, string probeJson, string kind, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class StubProbe : IFootageProbe
    {
        public List<string> Paths { get; } = [];

        public Task<FootageProbeOutcome> ProbeAsync(string path, CancellationToken cancellationToken)
        {
            Paths.Add(path);
            return Task.FromResult(new FootageProbeOutcome(true, null, "{\"hasAudio\":true}", true, true));
        }
    }
}
