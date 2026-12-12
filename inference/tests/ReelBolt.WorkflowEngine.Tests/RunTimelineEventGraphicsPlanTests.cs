#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Data.OutputSchemas;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.VideoEvents;
using ReelBolt.WorkflowEngine.Execution;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Storage;
using ReelBolt.WorkflowEngine.Services.Video;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>Graphics on an event: an overlay naming an e{n} id starts on that moment; the p{n} path is unchanged.</summary>
public class RunTimelineEventGraphicsPlanTests
{
    private const string AnalysisKey = "projects/p/agentFiles/video-analysis/e/step-1-analysis.json";
    private const string SourceVideoKey = "projects/p/outputFiles/e/render.mp4";

    private static JsonSerializerOptions Json() => new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    private static VideoAnalysisArtifact Artifact(double seconds, int width, int height, params (string Id, double Sec, VideoEventRegion? Region)[] events) => new VideoAnalysisArtifact(
        Version: 1,
        Media: new VideoAnalysisMedia(seconds, 30, 1, width, height),
        Shots: [new VideoAnalysisShot("s0", 0.0, seconds)],
        SilenceSpans: [],
        Segments: [],
        Words: [],
        OfferedIds: ["s0"],
        Provenance: new VideoAnalysisProvenance(VideoTranscriptionMode.Off, false, false),
        Placements: [new VideoAnalysisPlacement("p0", "s0", "CenterBand", new VideoAnalysisRect(0.0, 1.0 / 3, 1.0, 1.0 / 3), "Event", 1.5, seconds, 1.0, "Light", 0)],
        OfferedPlacementIds: ["p0"]) with
    {
        Events = events.Select(e => new VideoAnalysisRenderEvent(e.Id, "event", "event", (int)Math.Round(e.Sec * 30), e.Sec, 0, null, "Flash", "Pixels", 0.9, e.Region)).ToList(),
        OfferedEventIds = events.Select(e => e.Id).ToList()
    };

    private static string Plan(params object[] overlays) =>
        JsonSerializer.Serialize(new { overlays, planRationale = "test" }, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    private static object Overlay(string placementId, string eventId, string kind, string text = "Hello") =>
        new { placementId, eventId, kind, text, subtext = "", duration = "Medium", emphasis = "Normal", reason = "test" };

    private sealed record Run(StepExecutionResult Result, JsonElement Edl, string? Graph, string? OutputCopy);

    private static async Task<Run> RunAsync(
        VideoAnalysisArtifact artifact, string graphicsPlanJson, Func<RunTimelineStepConfig, RunTimelineStepConfig>? config = null,
        string? realSource = null, IVideoToolRunner? realRunner = null, IMediaProbe? realProbe = null, string? outputCopy = null)
    {
        RunTimelinePlanner.ResetDrawtextAvailabilityCacheForTests();
        RunTimelinePlanner.ResetAmixNormalizeCacheForTests();
        ScreenInsertResolver.ResetPerspectiveAvailabilityCacheForTests();
        RunTimelinePlanner.ResetColorGradeFiltersCacheForTests();

        string artifactJson = JsonSerializer.Serialize(artifact, Json());
        string? graph = null;
        JsonElement edl = default;
        var files = new Mock<IProjectFileWorkspace>();
        files.Setup(w => w.DownloadStorageKeyToFileAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns<Guid, string, string, CancellationToken>((_, key, dest, _) =>
            {
                if (key == AnalysisKey)
                    File.WriteAllText(dest, artifactJson);
                else if (realSource is not null)
                    File.Copy(realSource, dest, overwrite: true);
                else
                    File.WriteAllBytes(dest, [0x00, 0x01]);
                return Task.CompletedTask;
            });
        files.Setup(w => w.UploadArtifactAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<string>()))
            .Callback<Guid, string, string, string, CancellationToken, string>((_, path, _, _, _, _) =>
            {
                if (path.EndsWith("edl.json", StringComparison.OrdinalIgnoreCase))
                    edl = JsonDocument.Parse(File.ReadAllText(path)).RootElement.Clone();
            })
            .ReturnsAsync("projects/p/agentFiles/video-analysis/e/step-4-edl.json");
        files.Setup(w => w.UploadBinaryFileAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<SummaryStatus>(), It.IsAny<FileIndexingStatus>(), It.IsAny<CancellationToken>(), It.IsAny<string>(), It.IsAny<string?>()))
            .ReturnsAsync((Guid projectId, string localPath, string fileName, string mime, SummaryStatus _, FileIndexingStatus _, CancellationToken _, string category, string? _) =>
            {
                if (outputCopy is not null)
                    File.Copy(localPath, outputCopy, overwrite: true);
                return new ProjectWorkspaceFile(Guid.NewGuid(), projectId, fileName, null, category,
                    $"projects/{projectId}/{category}/{Guid.NewGuid():D}.mp4", mime, 1024, DateTime.UnixEpoch, null);
            });
        files.SetupRegisteredRenderPublish(onPublishedLocalPath: p => { if (outputCopy is not null) File.Copy(p, outputCopy, overwrite: true); });

        IVideoToolRunner runner;
        IMediaProbe probe;
        if (realRunner is not null)
        {
            runner = realRunner;
            probe = realProbe!;
        }
        else
        {
            void Capture(IReadOnlyList<string> args)
            {
                if (!args.Contains("-map"))
                    return;
                List<string> list = args.ToList();
                int script = list.IndexOf("-filter_complex_script");
                graph = script >= 0 ? File.ReadAllText(list[script + 1]) : list[list.IndexOf("-filter_complex") + 1];
                // The scratch directory and the font file are per machine and per run.
                graph = System.Text.RegularExpressions.Regex.Replace(graph, "textfile='[^']*?/ov-", "textfile='<scratch>/ov-");
                graph = System.Text.RegularExpressions.Regex.Replace(graph, "fontfile='[^']*'", "fontfile='<font>'");
            }

            var tools = new Mock<IVideoToolRunner>();
            tools.Setup(t => t.RunFfmpegAsync(It.Is<IReadOnlyList<string>>(a => a.Contains("-filters")), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new VideoToolResult(0, "... drawtext perspective alphamerge xfade acrossfade colorbalance colorlevels hue eq ...", string.Empty, false));
            tools.Setup(t => t.RunFfmpegAsync(It.Is<IReadOnlyList<string>>(a => !a.Contains("-filters")), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>>()))
                .Callback<IReadOnlyList<string>, TimeSpan, CancellationToken, Action<string>>((args, _, _, _) => Capture(args))
                .ReturnsAsync(new VideoToolResult(0, string.Empty, string.Empty, false));
            tools.Setup(t => t.RunFfmpegAsync(It.Is<IReadOnlyList<string>>(a => !a.Contains("-filters")), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
                .Callback<IReadOnlyList<string>, TimeSpan, CancellationToken>((args, _, _) => Capture(args))
                .ReturnsAsync(new VideoToolResult(0, string.Empty, string.Empty, false));
            runner = tools.Object;
            var mediaProbe = new Mock<IMediaProbe>();
            mediaProbe.Setup(p => p.ProbeAsync(It.IsAny<IMediaWorkspace>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new MediaProbeResult(artifact.Media.DurationSec, 30, 1, artifact.Media.Width, artifact.Media.Height, "h264", null, null));
            probe = mediaProbe.Object;
        }

        RunTimelineStepConfig cfg = new RunTimelineStepConfig(
            Version: 1,
            Decision: new ExtractInputRef(ExtractInputSource.Step, StepOrder: 2),
            AnalysisStepOrder: 1,
            EnableGraphics: true,
            GraphicsPlan: new ExtractInputRef(ExtractInputSource.Step, StepOrder: 3)) with
        {
            Mode = RunTimelineMode.Reencode,
            PrePaddingMs = 0,
            PostPaddingMs = 0,
            LoudnessTarget = ProgramLoudness.Off
        };
        if (config is not null)
            cfg = config(cfg);

        var step = new WorkflowStep { Id = Guid.NewGuid(), StepOrder = 4, StepType = StepType.VideoCompile, PlanConfigJson = JsonSerializer.Serialize(cfg, Json()) };
        var analyzeStep = new WorkflowStep
        {
            Id = Guid.NewGuid(),
            StepOrder = 1,
            StepType = StepType.VideoAnalyze,
            VideoAnalyzeConfigJson = JsonSerializer.Serialize(new VideoAnalyzeStepConfig(Version: 1, Source: new VideoSourceRef(VideoSourceKind.PreviousStepOutput)), Json())
        };
        string decision = JsonSerializer.Serialize(
            new { keep = new[] { new { fromId = "s0", toId = "s0", reason = "keep" } }, editRationale = "test", suggestedTitle = "Test" },
            new JsonSerializerOptions(JsonSerializerDefaults.Web));

        var executor = new RunTimelinePlanner(
            runner, probe, files.Object, new Mock<IServiceScopeFactory>().Object,
            Options.Create(new VideoEditingOptions
            {
                ScratchPath = Path.Combine(Path.GetTempPath(), "video-compile-event-graphics-tests", Guid.NewGuid().ToString("N")),
                MaxConcurrentJobs = 1,
                AnalyzeTimeoutSeconds = 60,
                CompileTimeoutSeconds = 120
            }),
            NullLogger<RunTimelinePlanner>.Instance);

        Guid executionId = Guid.NewGuid();
        StepExecutionResult result = await executor.PlanAsync(new StepExecutionContext
        {
            Execution = new WorkflowExecution { Id = executionId, ProjectId = Guid.NewGuid() },
            Step = step,
            AllSteps = [analyzeStep, step],
            AccumulatedOutput = graphicsPlanJson,
            StepOutputHistory =
            [
                new StepOutputHistoryEntry(0, "Render", "{}", OutputStorageKey: SourceVideoKey, ArtifactStorageKey: null),
                new StepOutputHistoryEntry(1, "Analyze", "{}", OutputStorageKey: null, ArtifactStorageKey: AnalysisKey),
                new StepOutputHistoryEntry(2, "StoryEditor", decision, OutputStorageKey: null, ArtifactStorageKey: null),
                new StepOutputHistoryEntry(3, "MotionGraphicsPlanner", graphicsPlanJson, OutputStorageKey: null, ArtifactStorageKey: null)
            ],
            CurrentStepIndex = 3,
            IterationCount = 0,
            CorrelationId = "test",
            CancellationToken = CancellationToken.None
        });
        return new Run(result, edl, graph, outputCopy);
    }

    // ---- layout words ----

    [Theory]
    [InlineData("LowerThird", 0.5, 0.1, "LowerThird", 0.0, 2.0 / 3, 1.0)]
    [InlineData("Title", 0.5, 0.1, "CenterBand", 0.0, 1.0 / 3, 1.0)]
    [InlineData("Callout", 0.5, 0.1, "UpperThird", 0.0, 0.0, 1.0)]
    [InlineData("Callout", 0.1, 0.9, "LowerThird", 0.0, 2.0 / 3, 1.0)]
    [InlineData("Tag", 0.8, 0.2, "UpperThird", 2.0 / 3, 0.0, 1.0 / 3)]
    [InlineData("Tag", 0.2, 0.5, "CenterBand", 0.0, 1.0 / 3, 1.0 / 3)]
    [InlineData("", 0.5, 0.9, "LowerThird", 0.0, 2.0 / 3, 1.0)]
    [InlineData("Banner", 0.5, 0.5, "CenterBand", 0.0, 1.0 / 3, 1.0)]
    public void Each_kind_word_has_its_own_layout(string kind, double cx, double cy, string band, double x, double y, double w)
    {
        (string region, VideoAnalysisRect rect) = EventOverlayLayout.For(kind, new VideoEventRegion(cx - 0.05, cy - 0.05, 0.1, 0.1));

        region.Should().Be(band);
        rect.X.Should().BeApproximately(x, 1e-9);
        rect.Y.Should().BeApproximately(y, 1e-9);
        rect.W.Should().BeApproximately(w, 1e-9);
        rect.H.Should().BeApproximately(1.0 / 3, 1e-9);
    }

    [Fact]
    public void An_event_without_a_region_lays_a_callout_out_in_the_centre_band()
    {
        EventOverlayLayout.For("Callout", null).Region.Should().Be("CenterBand");
    }

    [Fact]
    public void The_event_id_round_trips_and_defaults_to_empty()
    {
        new MotionGraphicsOverlay().EventId.Should().BeEmpty();
        MotionGraphicsOverlay back = JsonSerializer.Deserialize<MotionGraphicsOverlay>("{\"eventId\":\"e3\",\"kind\":\"Tag\"}", new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        back.EventId.Should().Be("e3");
        back.PlacementId.Should().BeEmpty();
    }

    // ---- compile: golden on / identity off ----

    [Fact]
    public async Task An_event_overlay_on_a_stream_copy_is_the_same_config_error_as_any_overlay()
    {
        Run run = await RunAsync(
            Artifact(10.0, 1920, 1080, ("e0", 4.0, null)), Plan(Overlay("", "e0", "Title")),
            c => c with { Mode = RunTimelineMode.StreamCopy, AllowKeyframeSnapping = true });

        run.Result.Status.Should().Be(StepStatus.Failed);
        JsonDocument.Parse(run.Result.Output).RootElement.GetProperty("error").GetProperty("code").GetString().Should().Be("GRAPHICS_REQUIRE_REENCODE");
    }

    // ---- real ffmpeg end to end ----

    private static void Ffmpeg(string cwd, params string[] args)
    {
        var psi = new ProcessStartInfo("ffmpeg") { WorkingDirectory = cwd, RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (string a in args)
            psi.ArgumentList.Add(a);
        using Process p = Process.Start(psi)!;
        string err = p.StandardError.ReadToEnd();
        p.WaitForExit();
        p.ExitCode.Should().Be(0, err);
    }
}
