#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Execution;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Storage;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Tests.Video.Parity;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

public partial class RunTimelinePlannerTests
{
    private const int WorkspaceFilmWidth = 320, WorkspaceFilmHeight = 240;
    private static readonly Guid WorkspaceFilmFile = Guid.Parse("aaaaaaaa-0000-4000-8000-0000000000e1");

    private sealed record WorkspaceFilm(PlanToRenderRun Run, string? Film)
    {
        public JsonElement Report => JsonDocument.Parse(Run.Plan.Output!).RootElement;
    }

    private static async Task<WorkspaceFilm> WorkspaceFilmRunAsync(
        MultiSourceFilmMedia.Work work, string source, VideoAnalysisArtifact artifact, Func<RunTimelineStepConfig, RunTimelineStepConfig> configure,
        Func<StepExecutionContext, (string Key, string File, string PlanJson)?>? graphics = null)
    {
        JsonSerializerOptions json = new(JsonSerializerDefaults.Web) { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } };
        string decision = JsonSerializer.Serialize(new { keep = new[] { new { fromId = "s0", toId = "s0", reason = "keep" } }, editRationale = "test", suggestedTitle = "Test" },
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        StepExecutionContext context = CreateContext(artifact, decision, out Mock<IProjectFileWorkspace> workspace,
            c => configure(c with { RegisterProjectFile = false, LoudnessTarget = ProgramLoudness.Off }));
        (string Key, string File, string PlanJson)? asset = graphics?.Invoke(context);
        if (asset is { } a)
        {
            List<StepOutputHistoryEntry> history = (List<StepOutputHistoryEntry>)context.StepOutputHistory;
            history.Insert(history.Count - 1, new StepOutputHistoryEntry(4, "MotionGraphicsPlanner", a.PlanJson));
            workspace.Setup(w => w.DownloadStorageKeyToFileAsync(It.IsAny<Guid>(), a.Key, It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns((Guid _, string _, string dest, CancellationToken _) =>
                {
                    File.Copy(a.File, dest, overwrite: true);
                    return Task.CompletedTask;
                });
        }

        string film = work.File("film-" + Guid.NewGuid().ToString("N") + ".mp4");
        using PlanToRenderHarness harness = new() { RealSource = key => asset is { } g && key == g.Key ? g.File : source };
        PlanToRenderRun run = await harness.RunAsync(artifact, context, workspace, scopes =>
        {
            RunTimelinePlanner planner = CreateExecutor(workspace, scopeFactory: scopes, configureToolRunner: AnswerWithTheRealFilterList,
                configureMediaProbe: probe =>
                {
                    FfprobeMediaProbe real = new(WebmAlphaFixtures.Runner(work.Path), WebmAlphaFixtures.Options(work.Path).Value, NullLogger<FfprobeMediaProbe>.Instance);
                    probe.Setup(p => p.ProbeAsync(It.IsAny<IMediaWorkspace>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                        .Returns((IMediaWorkspace media, string path, CancellationToken ct) => real.ProbeAsync(Path.Combine(media.RootPath, path), ct));
                });
            RunTimelinePlanner.ResetXfadeAvailabilityCacheForTests();
            return planner;
        });
        if (run.Delivered is not null) File.Copy(run.Delivered, film);
        return new WorkspaceFilm(run, run.Delivered is null ? null : film);
    }

    private static VideoAnalysisArtifact WorkspaceFilmArtifact(double seconds, IReadOnlyList<VideoAnalysisPlacement>? placements = null)
    {
        VideoAnalysisMedia media = new(seconds, 30, 1, WorkspaceFilmWidth, WorkspaceFilmHeight, "h264", "aac");
        return BuildArtifact([("s0", 0.0, seconds)], durationSec: seconds, placements: placements, offeredPlacementIds: placements?.Select(p => p.Id).ToArray()) with
        {
            Media = media,
            Sources = [new VideoAnalysisSourceInfo(0, "k", media, ProjectFileId: WorkspaceFilmFile)]
        };
    }

    private static void WorkspaceFilmRendered(WorkspaceFilm film)
    {
        film.Run.Plan.Status.Should().Be(StepStatus.Completed, film.Run.Plan.Output + " " + film.Run.Diagnostics);
        film.Run.Render!.Status.Should().Be(StepStatus.Completed, film.Run.Render.ErrorDetails ?? film.Run.Render.Output);
        film.Film.Should().NotBeNull("the render delivered a film");
    }

    [X264Fact]
    public async Task Plan_to_render_a_real_ffmpeg_run_delivers_the_expected_program()
    {
        // Given a six-second test pattern with a tone
        using MultiSourceFilmMedia.Work work = new();
        string source = work.File("source.mp4");
        MediaOverlayParityRealFfmpegTests.Ffmpeg(["-f", "lavfi", "-i", "testsrc=size=320x240:rate=30:duration=6", "-f", "lavfi", "-i", "sine=frequency=440:duration=6",
            "-c:v", "libx264", "-pix_fmt", "yuv420p", "-preset", "veryfast", "-crf", "20", "-c:a", "aac", "-shortest", "-y", source]);

        // When the whole span is planned and rendered
        WorkspaceFilm film = await WorkspaceFilmRunAsync(work, source, WorkspaceFilmArtifact(6), c => c);

        // Then the film is h264/aac, yuv420p, 320x240, 30 fps, 6 s
        WorkspaceFilmRendered(film);
        FfprobeMediaProbe probe = new(WebmAlphaFixtures.Runner(work.Path), WebmAlphaFixtures.Options(work.Path).Value, NullLogger<FfprobeMediaProbe>.Instance);
        MediaProbeResult output = await probe.ProbeAsync(film.Film!, CancellationToken.None);
        output.VideoCodec.Should().Be("h264");
        output.AudioCodec.Should().Be("aac");
        output.PixFmt.Should().Be("yuv420p");
        output.Width.Should().Be(WorkspaceFilmWidth);
        output.Height.Should().Be(WorkspaceFilmHeight);
        output.FpsNum.Should().Be(30);
        output.FpsDen.Should().Be(1);
        output.DurationSec.Should().BeApproximately(6.0, 0.25);
    }

    private static async Task<WorkspaceFilm> WorkspaceFilmOverlayAsync(MultiSourceFilmMedia.Work work, bool transparentRemuxedAsset)
    {
        PlanEquivalence.Pin();
        string source = work.File("source.mp4");
        MediaOverlayParityRealFfmpegTests.Ffmpeg(["-f", "lavfi", "-i", $"color=c=blue:s={WorkspaceFilmWidth}x{WorkspaceFilmHeight}:r=30:d=4",
            "-f", "lavfi", "-i", "sine=frequency=440:duration=4", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-preset", "veryfast", "-crf", "18", "-c:a", "aac", "-shortest", "-y", source]);
        FfmpegVideoToolRunner real = WebmAlphaFixtures.Runner(work.Path);
        string assetFile = work.File("overlay.webm");
        if (transparentRemuxedAsset)
        {
            string encoded = work.File("overlay-encoded.webm");
            await WebmAlphaFixtures.EncodeTransparentWebmAsync(real, encoded, width: 960, height: 720, durationSec: 3);
            await WebmAlphaFixtures.RemuxStreamCopyAsync(real, encoded, assetFile);
        }
        else
        {
            await WebmAlphaFixtures.EncodeOpaqueWebmAsync(real, assetFile, width: 960, height: 720, durationSec: 3);
        }

        VideoAnalysisPlacement placement = new("p0", "s0", "CenterBand", new VideoAnalysisRect(0.25, 0.25, 0.5, 0.5), "ShotMiddle", 0.5, 3.5, 0.9, "Light");
        return await WorkspaceFilmRunAsync(work, source, WorkspaceFilmArtifact(4, [placement]),
            c => c with { EnableGraphics = true, GraphicsPlan = new ExtractInputRef(ExtractInputSource.Step, StepOrder: 4) },
            context =>
            {
                string key = $"projects/{context.Execution.ProjectId:D}/outputFiles/{context.Execution.Id:D}/overlay.webm";
                string plan = JsonSerializer.Serialize(new
                {
                    overlays = new[] { new { placementId = "p0", kind = "CenterBand", text = "", subtext = "", duration = "Medium", emphasis = "Normal", renderedAssetStorageKey = key, reason = "designed graphic" } },
                    planRationale = "test"
                });
                return (key, assetFile, plan);
            });
    }

    [FfmpegToolsFact]
    public async Task Plan_to_render_a_remuxed_webm_overlay_tagged_ALPHA_MODE_is_composited_into_the_film()
    {
        // Given a red-bodied transparent webm remuxed by stream copy
        using MultiSourceFilmMedia.Work work = new();

        // When it is planned over a blue film and rendered
        WorkspaceFilm film = await WorkspaceFilmOverlayAsync(work, transparentRemuxedAsset: true);

        // Then it is kept and drawn with its alpha
        WorkspaceFilmRendered(film);
        film.Report.TryGetProperty("graphics", out _).Should().BeTrue("the plan reports its graphics");
        JsonElement graphics = film.Report.GetProperty("graphics");
        graphics.GetProperty("droppedOverlays").EnumerateArray().Select(d => d.GetProperty("reason").GetString()).Should().BeEmpty(
            "the ALPHA_MODE-tagged asset carries real alpha and must not be dropped");
        graphics.GetProperty("applied").GetBoolean().Should().BeTrue();
        graphics.GetProperty("appliedOverlayCount").GetInt32().Should().Be(1);
        (int R, int G, int B) inside = MultiSourceFilmMedia.PatchMean(film.Film!, 1.5, WorkspaceFilmWidth / 2 - 4, WorkspaceFilmHeight / 2 - 4, 8, 8);
        inside.R.Should().BeGreaterThan(180, $"the overlay's opaque red body must show in the film (got {inside})");
        inside.B.Should().BeLessThan(80, $"the overlay's opaque red body must cover the blue source (got {inside})");
        (int R, int G, int B) margin = MultiSourceFilmMedia.PatchMean(film.Film!, 1.5, WorkspaceFilmWidth / 4 + 6, WorkspaceFilmHeight / 4 + 6, 4, 4);
        margin.B.Should().BeGreaterThan(150, $"the asset's transparent margin must let the blue source through (got {margin})");
        margin.R.Should().BeLessThan(80, $"the asset's transparent margin must not be painted (got {margin})");
    }

    [FfmpegToolsFact]
    public async Task Plan_to_render_an_opaque_webm_overlay_is_still_dropped_with_asset_missing_alpha_channel()
    {
        // Given an opaque webm overlay
        using MultiSourceFilmMedia.Work work = new();

        // When it is planned and rendered
        WorkspaceFilm film = await WorkspaceFilmOverlayAsync(work, transparentRemuxedAsset: false);

        // Then it is dropped for its missing alpha
        WorkspaceFilmRendered(film);
        JsonElement graphics = film.Report.GetProperty("graphics");
        graphics.GetProperty("applied").GetBoolean().Should().BeFalse();
        graphics.GetProperty("appliedOverlayCount").GetInt32().Should().Be(0);
        JsonElement[] dropped = [.. graphics.GetProperty("droppedOverlays").EnumerateArray()];
        dropped.Should().HaveCount(1);
        dropped[0].GetProperty("placementId").GetString().Should().Be("p0");
        dropped[0].GetProperty("reason").GetString().Should().Be("asset_missing_alpha_channel");
        (int R, int G, int B) centre = MultiSourceFilmMedia.PatchMean(film.Film!, 1.5, WorkspaceFilmWidth / 2 - 4, WorkspaceFilmHeight / 2 - 4, 8, 8);
        centre.B.Should().BeGreaterThan(150, $"nothing is drawn over the blue source (got {centre})");
    }
}
