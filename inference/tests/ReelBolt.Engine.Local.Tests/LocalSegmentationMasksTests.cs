using System.Security.Cryptography;
using System.Text;
using AwesomeAssertions;
using Microsoft.Data.Sqlite;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.TimelineRender;
using Xunit;

namespace ReelBolt.Engine.Local.Tests;

public sealed class LocalSegmentationMasksTests : IDisposable
{
    private static readonly Guid Step = Guid.Parse("3c1f0a52-9d4e-4b7a-8e21-6a5b4c3d2e10");
    private static readonly Guid SourceFile = Guid.Parse("7d3c2b1a-0f9e-4d8c-b7a6-5f4e3d2c1b01");
    private static readonly Guid ClipId = Guid.Parse("11111111-1111-4111-8111-111111111111");
    private static readonly EditTimelineSettings Settings = new(320, 180, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0);
    private static readonly AssetRef Source = new(AssetRefKind.ProjectFile, SourceFile, null);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "reelbolt-local-seg-" + Guid.NewGuid().ToString("N"));
    private readonly LocalStore _store;
    private readonly Guid _projectId;
    private readonly string _folder;
    private readonly string _maskFolder;
    private readonly Dictionary<AssetRef, LocalAsset> _assets = new()
    {
        [Source] = new LocalAsset("/work/source.mp4", "source", new MediaProbeResult(5, 30, 1, 320, 180, "h264", "aac", 48000)),
    };

    public LocalSegmentationMasksTests()
    {
        var project = Path.Combine(_root, "trip");
        _folder = SegmentationRegistry.FolderOf(project);
        _maskFolder = Path.Combine(_root, "mask-snapshots");
        Directory.CreateDirectory(_folder);
        _store = new LocalStore(_root);
        _projectId = _store.UpsertProject("trip", project).Id;
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task A_cloud_shape_resolves_one_mask_per_analysis_and_track()
    {
        // Given a cloud-shaped manifest and two masked tracks
        WriteCloudManifest();
        var document = Document(clipMask: Segmentation("g1"), effectMask: Segmentation("g2"));

        // When the render resolves its masks
        var resolution = await LocalSegmentationMasks.ResolveAsync(
            document, _projectId, _assets, new SegmentationRegistry(_store), Probe(320, 180), _maskFolder, default);

        // Then both tracks resolve to their own verified file
        resolution.Refusal.Should().BeNull();
        resolution.Masks.Should().HaveCount(2);
        resolution.Masks[new SegmentationMaskRef(Step, "g1")].LocalPath.Should().EndWith("g1.mkv");
        resolution.Masks[new SegmentationMaskRef(Step, "g2")].LocalPath.Should().EndWith("g2.mkv");
    }

    [Fact]
    public async Task A_track_the_artifact_does_not_hold_is_refused_with_the_unverified_code()
    {
        // Given a mask that names g3, which the artifact does not hold
        WriteCloudManifest();
        var document = Document(clipMask: Segmentation("g3"));

        // When the render resolves its masks
        var resolution = await LocalSegmentationMasks.ResolveAsync(
            document, _projectId, _assets, new SegmentationRegistry(_store), Probe(320, 180), _maskFolder, default);

        // Then the refusal names the code and the clip
        resolution.RefusalCode.Should().Be(LocalErrorCodes.SegmentationMaskUnverified);
        resolution.Refusal.Should().Contain(ClipId.ToString()).And.Contain("g3");
        resolution.Masks.Should().BeEmpty();
    }

    [Fact]
    public async Task A_mask_cut_from_another_source_is_refused()
    {
        // Given an artifact whose source is a different file than the clip's
        WriteCloudManifest(sourceFile: Guid.NewGuid());
        var document = Document(clipMask: Segmentation("g1"));

        // When the render resolves its masks
        var resolution = await LocalSegmentationMasks.ResolveAsync(
            document, _projectId, _assets, new SegmentationRegistry(_store), Probe(320, 180), _maskFolder, default);

        // Then it is refused
        resolution.RefusalCode.Should().Be(LocalErrorCodes.SegmentationMaskUnverified);
        resolution.Refusal.Should().Contain("different source");
    }

    [Fact]
    public async Task A_trimmed_analysis_is_refused()
    {
        // Given an artifact that analysed only a window of the source
        WriteCloudManifest(trimInSec: 1);
        var document = Document(clipMask: Segmentation("g1"));

        // When the render resolves its masks
        var resolution = await LocalSegmentationMasks.ResolveAsync(
            document, _projectId, _assets, new SegmentationRegistry(_store), Probe(320, 180), _maskFolder, default);

        // Then it is refused
        resolution.RefusalCode.Should().Be(LocalErrorCodes.SegmentationMaskUnverified);
        resolution.Refusal.Should().Contain("only part");
    }

    [Fact]
    public async Task A_mask_that_ends_before_the_clip_does_is_refused()
    {
        // Given a short analysis for a one-second clip
        WriteCloudManifest(frameCount: 10);
        var document = Document(clipMask: Segmentation("g1"));

        // When the render resolves its masks
        var resolution = await LocalSegmentationMasks.ResolveAsync(
            document, _projectId, _assets, new SegmentationRegistry(_store), Probe(320, 180), _maskFolder, default);

        // Then it is refused
        resolution.RefusalCode.Should().Be(LocalErrorCodes.SegmentationMaskUnverified);
        resolution.Refusal.Should().Contain("ends before");
    }

    [Fact]
    public async Task A_mask_of_the_wrong_frame_size_is_refused()
    {
        // Given a mask probed at another size than its source
        WriteCloudManifest();
        var document = Document(clipMask: Segmentation("g1"));

        // When the render resolves its masks
        var resolution = await LocalSegmentationMasks.ResolveAsync(
            document, _projectId, _assets, new SegmentationRegistry(_store), Probe(640, 180), _maskFolder, default);

        // Then it is refused
        resolution.RefusalCode.Should().Be(LocalErrorCodes.SegmentationMaskUnverified);
        resolution.Refusal.Should().Contain("640x180").And.Contain("320x180");
    }

    [Fact]
    public async Task A_mask_tampered_after_a_validation_is_refused_at_render_time()
    {
        // Given a manifest that validated, then a mask rewritten in place
        WriteCloudManifest();
        var registry = new SegmentationRegistry(_store);
        registry.Resolve(_projectId, [Step]).Unverified.Should().BeEmpty();
        File.WriteAllText(Path.Combine(_folder, "g1.mkv"), "tampered after save");
        var document = Document(clipMask: Segmentation("g1"));

        // When the render resolves its masks
        var resolution = await LocalSegmentationMasks.ResolveAsync(
            document, _projectId, _assets, registry, Probe(320, 180), _maskFolder, default);

        // Then it is refused with the code
        resolution.RefusalCode.Should().Be(LocalErrorCodes.SegmentationMaskUnverified);
        resolution.Masks.Should().BeEmpty();
    }

    [Fact]
    public async Task A_shape_mask_needs_no_segmentation_resolution()
    {
        // Given a clip with a plain shape mask
        var document = Document(clipMask: new ShapeMask("ellipse", 0.5, 0.5, 0.4, 0.4));
        WriteCloudManifest();

        // When the render resolves its masks
        var resolution = await LocalSegmentationMasks.ResolveAsync(
            document, _projectId, _assets, new SegmentationRegistry(_store), Probe(320, 180), _maskFolder, default);

        // Then nothing is needed and nothing is refused
        resolution.Refusal.Should().BeNull();
        resolution.Masks.Should().BeEmpty();
    }

    [Fact]
    public async Task A_region_effect_with_a_shape_mask_is_refused()
    {
        // Given a region effect naming a plain shape mask
        var document = Document(clipMask: null, effectMask: new ShapeMask("ellipse"));

        // When the render resolves its masks
        var resolution = await LocalSegmentationMasks.ResolveAsync(
            document, _projectId, _assets, new SegmentationRegistry(_store), Probe(320, 180), _maskFolder, default);

        // Then it is refused with the code
        resolution.RefusalCode.Should().Be(LocalErrorCodes.SegmentationMaskUnverified);
        resolution.Refusal.Should().Contain("needs a segmentation mask");
    }

    [Fact]
    public async Task A_verified_mask_is_copied_into_the_render_scratch_and_read_there()
    {
        WriteCloudManifest();
        var document = Document(clipMask: Segmentation("g1"));
        var probed = new List<string>();

        var resolution = await LocalSegmentationMasks.ResolveAsync(
            document, _projectId, _assets, new SegmentationRegistry(_store),
            (path, _) =>
            {
                probed.Add(path);
                return Task.FromResult(new MediaProbeResult(1, 30, 1, 320, 180, "ffv1", null, null));
            },
            _maskFolder, default);

        resolution.Refusal.Should().BeNull();
        var mask = resolution.Masks[new SegmentationMaskRef(Step, "g1")];
        mask.LocalPath.Should().StartWith(_maskFolder).And.NotBe(Path.Combine(_folder, "g1.mkv"));
        File.ReadAllText(mask.LocalPath).Should().Be("mask 1");
        probed.Should().ContainSingle().Which.Should().Be(mask.LocalPath);

        File.WriteAllText(Path.Combine(_folder, "g1.mkv"), "swapped after the render resolved its masks");
        File.ReadAllText(mask.LocalPath).Should().Be("mask 1");
    }

    [Fact]
    public async Task A_snapshot_whose_bytes_do_not_match_the_recorded_hash_is_refused()
    {
        Directory.CreateDirectory(_maskFolder);
        Directory.CreateDirectory(_folder);
        var original = Path.Combine(_folder, "swap.mkv");
        File.WriteAllText(original, "the verified bytes");
        var destination = Path.Combine(_maskFolder, "g9.mkv");

        var mask = await LocalSegmentationMasks.SnapshotAsync(
            new VerifiedMaskFile(original, Hash("other bytes")), "g9", _maskFolder, default);

        mask.Should().BeNull();
        File.Exists(destination).Should().BeFalse();
    }

    [Fact]
    public async Task A_snapshot_with_matching_bytes_is_returned_with_its_hash()
    {
        Directory.CreateDirectory(_folder);
        var original = Path.Combine(_folder, "keep.mkv");
        File.WriteAllText(original, "the verified bytes");

        var mask = await LocalSegmentationMasks.SnapshotAsync(
            new VerifiedMaskFile(original, Hash("the verified bytes")), "g9", _maskFolder, default);

        mask.Should().NotBeNull();
        File.ReadAllText(mask!.LocalPath).Should().Be("the verified bytes");
        mask.ContentHash.Should().Be(Hash("the verified bytes"));
    }

    private static Func<string, CancellationToken, Task<MediaProbeResult>> Probe(int width, int height) =>
        (_, _) => Task.FromResult(new MediaProbeResult(1, 30, 1, width, height, "ffv1", null, null));

    private static ShapeMask Segmentation(params string[] tracks) =>
        new(ShapeMask.SegmentationKind, AnalysisStepResultId: Step, TrackIds: tracks);

    private static EditTimeline Document(ShapeMask? clipMask, ShapeMask? effectMask = null)
    {
        MediaClip clip = new(ClipId, "clip", 0, 30, Source, 0, 1.0, true, null, null, null, null, false, false, 0, 0, null, clipMask,
            null, null, false, null, "frame", null, "stereo", null,
            effectMask is null ? null : [new RegionClipEffect("blur", 0.5, effectMask)]);
        return new EditTimeline(
            Guid.Parse("22222222-2222-4222-8222-222222222222"),
            Guid.Parse("33333333-3333-4333-8333-333333333333"),
            "doc",
            Settings,
            [new Track(Guid.Parse("44444444-4444-4444-8444-444444444444"), TrackKind.Video, "V1", null, 64, false, true, false, false, null, [clip])],
            [],
            null,
            null,
            null);
    }

    private void WriteCloudManifest(
        Guid? sourceFile = null, int frameCount = 30, int trackCount = 2, double? trimInSec = null)
    {
        var tracks = string.Join(",", Enumerable.Range(1, trackCount)
            .Select(n => $$"""{"id":"g{{n}}","sourceIndex":0,"frameCount":{{frameCount}},"fps":30}"""));
        var trim = trimInSec is { } t ? $",\"trimInSec\":{t}" : string.Empty;
        var artifact = Encoding.UTF8.GetBytes(
            $$"""{"segmentationTracks":[{{tracks}}],"sources":[{"sourceIndex":0,"projectFileId":"{{sourceFile ?? SourceFile}}"{{trim}}}]}""");
        File.WriteAllBytes(Path.Combine(_folder, "artifact.json"), artifact);

        var trackFiles = string.Join(",", Enumerable.Range(1, trackCount)
            .Select(n =>
            {
                File.WriteAllText(Path.Combine(_folder, $"g{n}.mkv"), $"mask {n}");
                return $$"""{"id":"g{{n}}","file":"g{{n}}.mkv","sha256":"{{Hash($"mask {n}")}}"}""";
            }));
        var ids = string.Join(",", Enumerable.Range(1, trackCount).Select(n => $"\"g{n}\""));
        var manifest = $$"""
            {"entries":[{"analysisStepResultId":"{{Step}}","trackIds":[{{ids}}],"file":"g1.mkv","sha256":"{{Hash("mask 1")}}","tracks":[{{trackFiles}}],"artifactFile":"artifact.json","artifactSha256":"{{Convert.ToHexStringLower(SHA256.HashData(artifact))}}"}]}
            """;
        File.WriteAllText(Path.Combine(_folder, SegmentationRegistry.ManifestFileName), manifest);
    }

    private static string Hash(string content) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content)));
}
