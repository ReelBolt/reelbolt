#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Services.Storage;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.TimelineRender;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Video.Parity;

/// <summary>
/// N41: an insert expressed as intent — a tracked screen and a content reference, no geometry — is resolved at render
/// time and actually composited by real ffmpeg. The base is red, the content blue, and the blue must land inside the
/// tracked screen only.
/// </summary>
public class InsertIntentRenderRealFfmpegTests
{
    private const int W = 320, H = 180, Fps = 30;
    private static readonly Guid ProjectId = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000002");
    private static readonly Guid SourceFile = Guid.Parse("12121212-0000-4000-8000-000000000001");
    private static readonly Guid ContentFile = Guid.Parse("bbbbbbbb-0000-4000-8000-000000000002");
    private static readonly AssetRef Source = new(AssetRefKind.ProjectFile, SourceFile, null);
    private static readonly AssetRef Content = new(AssetRefKind.ProjectFile, ContentFile, null);
    private static readonly string MediaRef = $"ProjectFile:{SourceFile}";

    private static EditTimelineSettings Settings() =>
        new(W, H, new Rational(Fps, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0);

    private static VideoAnalysisArtifact FlatArtifact()
    {
        VideoAnalysisMedia media = new(2, Fps, 1, W, H, "h264", null);
        VideoInsertRegionTrack track = new(
            "r0", "s1", 0.2, 1.8,
            [
                new VideoInsertQuadKeyframe(0.2, 0.25, 0.22, 0.75, 0.22, 0.25, 0.78, 0.75, 0.78),
                new VideoInsertQuadKeyframe(1.8, 0.25, 0.22, 0.75, 0.22, 0.25, 0.78, 0.75, 0.78)
            ],
            0.95, 0.2, 16.0 / 9.0, "Static", "green");
        return new VideoAnalysisArtifact(
            2, media, [], [], [], [], [],
            new VideoAnalysisProvenance(VideoTranscriptionMode.Off, false, false),
            InsertRegions: [track],
            OfferedInsertRegionIds: ["r0"]);
    }

    private static IMediaWorkspace Workspace()
    {
        Mock<IMediaWorkspace> workspace = new();
        workspace.Setup(w => w.StageAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        workspace.Setup(w => w.MaterializeAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string path, CancellationToken _) => path);
        return workspace.Object;
    }

    private static IProjectFileWorkspace ProjectFiles()
    {
        Mock<IProjectFileWorkspace> files = new();
        files.Setup(f => f.ListFilesAsync(ProjectId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new ProjectWorkspaceFile(
                    ContentFile, ProjectId, "content.mp4", null, "userFiles",
                    $"projects/{ProjectId:D}/userFiles/content.mp4", "video/mp4", 1024, DateTime.UnixEpoch, null)
            ]);
        return files.Object;
    }

    private static IMediaProbe Probe()
    {
        Mock<IMediaProbe> probe = new();
        probe.Setup(p => p.ProbeAsync(It.IsAny<IMediaWorkspace>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MediaProbeResult(2, Fps, 1, W, H, "h264", null, null));
        return probe.Object;
    }

    private static IVideoToolRunner ProbeRunner()
    {
        Mock<IVideoToolRunner> runner = new();
        runner.Setup(r => r.RunFfmpegAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VideoToolResult(0, " perspective alphamerge ", string.Empty, false));
        return runner.Object;
    }

    private static InsertClip IntentInsert() => new(
        Guid.Parse("30000000-0000-4000-8000-000000000002"), "insert", 6, 54,
        InsertIntent: new InsertIntent(
            MediaRef, "r0",
            new InsertContentRef(InsertContentRef.ProjectFileKind, ProjectFileId: ContentFile),
            Matte: "none", Reflections: "none"));

    private static EditTimeline Document(InsertClip insert)
    {
        MediaClip baseClip = new(Guid.Parse("40000000-0000-4000-8000-000000000002"), "base", 0, 60, Source);
        return new EditTimeline(
            Guid.Parse("50000000-0000-4000-8000-000000000002"), ProjectId, "doc", Settings(),
            [
                new Track(Guid.Parse("60000000-0000-4000-8000-000000000001"), TrackKind.Video, "V1", null, 64, false, true, false, false, null, [baseClip]),
                new Track(Guid.Parse("60000000-0000-4000-8000-000000000002"), TrackKind.Video, "V2", null, 64, false, true, false, false, null, [insert])
            ],
            []);
    }

    private static void MakeVideo(string path, string colour) =>
        MediaOverlayParityRealFfmpegTests.Ffmpeg(
        [
            "-f", "lavfi", "-i", $"color=c={colour}:s={W}x{H}:r={Fps}:d=2",
            "-c:v", "libx264", "-pix_fmt", "yuv420p", "-y", path
        ]);

    [Fact]
    public async Task An_intent_insert_is_resolved_and_composited_into_its_tracked_screen()
    {
        if (!MediaOverlayParityRealFfmpegTests.FfmpegWithX264()) return;
        string dir = Directory.CreateTempSubdirectory("insert-intent-render-").FullName;
        try
        {
            string sourcePath = Path.Combine(dir, "source.mp4");
            string contentPath = Path.Combine(dir, "content.mp4");
            MakeVideo(sourcePath, "0xd02020");
            MakeVideo(contentPath, "0x2060e0");

            VideoAnalysisArtifact artifact = FlatArtifact();
            EditTimeline document = Document(IntentInsert());
            InsertIntentRenderContext context = new(
                new Dictionary<string, InsertIntentAnalysis> { [MediaRef] = new(artifact, artifact.Media) },
                Workspace(), ProjectId, Guid.NewGuid(), 1, [],
                new Dictionary<AssetRef, LocalAsset>
                {
                    [Source] = new(sourcePath, "source|1", new MediaProbeResult(2, Fps, 1, W, H, "h264", null, null)),
                    [Content] = new(contentPath, "content|1", new MediaProbeResult(2, Fps, 1, W, H, "h264", null, null))
                });

            ScreenInsertResolver resolver = new(
                ProjectFiles(), new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
                Probe(), ProbeRunner(), Options.Create(new VideoEditingOptions()), NullLogger<ScreenInsertResolver>.Instance);

            string output = Path.Combine(dir, "out.mp4");
            FfmpegVideoToolRunner runner = new(Options.Create(new VideoEditingOptions()), NullLogger<FfmpegVideoToolRunner>.Instance);
            TimelineRenderEnvironment env = new(
                runner, Path.Combine(dir, "render"), "/fonts/none.ttf", TimeSpan.FromSeconds(120), 2,
                NullRegionCache.Instance, ProjectId)
            {
                Clearance = new CensorClearance(document.Id, 0, []),
                InsertResolver = resolver,
                InsertIntents = context
            };

            TimelineRenderStepConfig config = new(Guid.NewGuid(), Preset: TimelineRenderPreset.Master);
            TimelineRenderResult result = await new TimelineRenderer(NullLogger.Instance).RenderAsync(document, config, context.Assets, output, env, CancellationToken.None);

            List<InsertClip> renderedInserts = [.. result.Plan.Regions.SelectMany(r => r.Layers).Select(l => l.Item).OfType<InsertClip>()];
            renderedInserts.Should().ContainSingle("the resolved intent insert is planned");
            renderedInserts[0].Quad.Should().NotBeNull();
            renderedInserts[0].AssetRef.Should().Be(Content);

            byte[] frame = MediaOverlayParityRealFfmpegTests.Frame(output, 1.0);
            (byte r, byte g, byte b) = Pixel(frame, 160, 90);
            b.Should().BeGreaterThan(150, "the blue content is composited into the tracked screen");
            r.Should().BeLessThan(100);

            (byte rr, byte gg, byte bb) = Pixel(frame, 20, 20);
            rr.Should().BeGreaterThan(150, "the base red is untouched outside the tracked screen");
            bb.Should().BeLessThan(100);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    private static (byte R, byte G, byte B) Pixel(byte[] rgb, int x, int y)
    {
        int i = ((y * W) + x) * 3;
        return (rgb[i], rgb[i + 1], rgb[i + 2]);
    }
}
