using System.Security.Cryptography;
using System.Text;
using AwesomeAssertions;
using Microsoft.Data.Sqlite;
using ReelBolt.Engine.Local;
using Xunit;

namespace ReelBolt.Engine.Local.Tests;

public sealed class WindowsNamesTests : IDisposable
{
    private static readonly Guid Step = Guid.Parse("3c1f0a52-9d4e-4b7a-8e21-6a5b4c3d2e10");
    private readonly string _root = Path.Combine(Path.GetTempPath(), "reelbolt-win-" + Guid.NewGuid().ToString("N"));

    public WindowsNamesTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(FixturePaths.Raw(_root), recursive: true);
    }

    public static TheoryData<string> Refused() =>
    [
        "CON", "con", "PRN", "AUX", "NUL", "Nul", "COM1", "com9", "LPT1", "lpt9", "CONIN$", "COM¹",
        "CON.txt", "nul.mkv", "COM1.tar.gz", "aux.", "mask.", "mask ", "mask.mkv ", "a:b", "mask.mkv:stream", "CON .txt",
        "COM0", "com0.txt", "LPT0", "lpt0.mkv", "a<b", "a>b", "a\"b", "a|b", "a?b", "a*b", "a\u0001b", "a\tb", "a\nb", "a\u007fb", "a\u001fb",
    ];

    [Theory]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    public void A_separator_inside_a_part_is_not_portable(string name) => WindowsNames.IsPortablePart(name).Should().BeFalse();

    public static TheoryData<string> Accepted() => ["COM10", "CONSOLE", "console.mkv", "mask.mkv", "a b.mkv", "LPT", "xCON"];

    [Theory]
    [MemberData(nameof(Refused))]
    public void A_device_or_alias_name_is_not_portable(string name) => WindowsNames.IsPortablePart(name).Should().BeFalse();

    [Theory]
    [MemberData(nameof(Accepted))]
    public void An_ordinary_name_is_portable(string name) => WindowsNames.IsPortablePart(name).Should().BeTrue();

    private static readonly Guid SourceFile = Guid.Parse("7d3c2b1a-0f9e-4d8c-b7a6-5f4e3d2c1b01");

    private (LocalStore Store, Guid ProjectId, string Folder) Project()
    {
        var store = new LocalStore(_root);
        var project = Path.Combine(_root, "trip");
        var folder = SegmentationRegistry.FolderOf(project);
        Directory.CreateDirectory(folder);
        return (store, store.UpsertProject("trip", project).Id, folder);
    }

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static void WriteBoth(string folder, string maskName, string artifactName, byte[] mask, byte[] artifact)
    {
        foreach (var (name, bytes) in new[] { (maskName, mask), (artifactName, artifact) })
        {
            if (!FixturePaths.CanExist(name))
            {
                continue;
            }

            var raw = FixturePaths.Raw(Path.Combine(folder, name));
            Directory.CreateDirectory(Path.GetDirectoryName(raw)!);
            File.WriteAllBytes(raw, bytes);
        }
    }

    private static void WriteManifest(string folder, string maskName, string artifactName, byte[] mask, byte[] artifact)
    {
        var entry = new System.Text.Json.Nodes.JsonObject
        {
            ["analysisStepResultId"] = Step.ToString(),
            ["trackIds"] = new System.Text.Json.Nodes.JsonArray("g1"),
            ["file"] = maskName,
            ["sha256"] = Hash(mask),
            ["artifactFile"] = artifactName,
            ["artifactSha256"] = Hash(artifact),
        };
        File.WriteAllText(
            Path.Combine(folder, SegmentationRegistry.ManifestFileName),
            new System.Text.Json.Nodes.JsonObject { ["entries"] = new System.Text.Json.Nodes.JsonArray(entry) }.ToJsonString());
    }

    private static readonly byte[] MaskBytes = Encoding.UTF8.GetBytes("pixels");

    private static readonly byte[] ArtifactBytes = Encoding.UTF8.GetBytes(
        $$"""{"segmentationTracks":[{"id":"g1","sourceIndex":0,"endSec":3600,"frameCount":0,"fps":0}],"sources":[{"sourceIndex":0,"projectFileId":"{{SourceFile}}"}]}""");

    [Theory]
    [MemberData(nameof(Accepted))]
    public void A_valid_manifest_with_an_ordinary_name_registers(string name)
    {
        // Given files named ordinarily with valid hashes and a valid artifact
        var (store, projectId, folder) = Project();
        WriteBoth(folder, name, "artifact.json", MaskBytes, ArtifactBytes);
        WriteManifest(folder, name, "artifact.json", MaskBytes, ArtifactBytes);

        // Then it registers, so a refusal below can only come from the name
        new SegmentationRegistry(store).Resolve(projectId, [Step]).TrackIds.Should().ContainKey(Step);
    }

    [Theory]
    [MemberData(nameof(Refused))]
    public void A_manifest_naming_such_a_mask_file_registers_nothing(string name)
    {
        // Given a valid mask of that name, a valid artifact and every hash correct
        var (store, projectId, folder) = Project();
        WriteBoth(folder, name, "artifact.json", MaskBytes, ArtifactBytes);
        WriteManifest(folder, name, "artifact.json", MaskBytes, ArtifactBytes);

        // When it is resolved
        var resolution = new SegmentationRegistry(store).Resolve(projectId, [Step]);

        // Then only the name rule can refuse it
        resolution.TrackIds.Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(Refused))]
    public void A_manifest_naming_such_an_artifact_file_registers_nothing(string name)
    {
        // Given a valid mask, a valid artifact of that name and every hash correct
        var (store, projectId, folder) = Project();
        WriteBoth(folder, "m.mkv", name, MaskBytes, ArtifactBytes);
        WriteManifest(folder, "m.mkv", name, MaskBytes, ArtifactBytes);

        // When it is resolved
        var resolution = new SegmentationRegistry(store).Resolve(projectId, [Step]);

        // Then only the name rule can refuse it
        resolution.TrackIds.Should().BeEmpty();
    }

    [Theory]
    [InlineData("NUL/m.mkv", "artifact.json")]
    [InlineData("m.mkv", "aux/artifact.json")]
    [InlineData("ok/COM1.txt/m.mkv", "artifact.json")]
    public void A_manifest_naming_a_device_folder_registers_nothing(string maskName, string artifactName)
    {
        // Given valid files under a folder named like a device and every hash correct
        var (store, projectId, folder) = Project();
        WriteBoth(folder, maskName, artifactName, MaskBytes, ArtifactBytes);
        WriteManifest(folder, maskName, artifactName, MaskBytes, ArtifactBytes);

        // When it is resolved
        var resolution = new SegmentationRegistry(store).Resolve(projectId, [Step]);

        // Then only the name rule can refuse it
        resolution.TrackIds.Should().BeEmpty();
    }

    [Theory]
    [InlineData("CON")]
    [InlineData("nul.txt")]
    [InlineData("COM3")]
    [InlineData("clip.")]
    public async Task The_scanner_refuses_such_a_file_name_without_opening_it(string name)
    {
        // Given a project folder holding a file of that name and an ordinary one
        var store = new LocalStore(_root);
        var project = Path.Combine(_root, "trip");
        Directory.CreateDirectory(project);
        File.WriteAllText(FixturePaths.Raw(Path.Combine(project, name)), "x");
        File.WriteAllText(Path.Combine(project, "ok.mp4"), "x");
        Directory.EnumerateFileSystemEntries(FixturePaths.Raw(project)).Select(Path.GetFileName).Should().Contain(name);

        // When it is scanned
        var result = await new ProjectScanner(store, new StubProbe()).ScanProjectAsync(project);

        // Then the odd name is refused and the ordinary one is kept
        result.Refused.Should().ContainSingle(r => r.RelPath == name && r.Code == LocalErrorCodes.NotRegularFile);
        result.Files.Should().ContainSingle(f => f.RelPath == "ok.mp4");
    }

    [Theory]
    [InlineData("CON")]
    [InlineData("aux")]
    [InlineData("LPT2")]
    public void A_project_folder_named_like_a_device_is_not_acceptable(string name)
    {
        // Given a folder directly under the root with such a name
        var folder = Path.Combine(_root, name);
        Directory.CreateDirectory(folder);

        // Then it is refused as a project
        ProjectFolders.IsAcceptable(_root, folder).Should().BeFalse();
    }

    private sealed class StubProbe : IFootageProbe
    {
        public Task<FootageProbeOutcome> ProbeAsync(string path, CancellationToken cancellationToken) =>
            Task.FromResult(new FootageProbeOutcome(true, null, "{\"hasAudio\":true}", true, true));
    }
}
