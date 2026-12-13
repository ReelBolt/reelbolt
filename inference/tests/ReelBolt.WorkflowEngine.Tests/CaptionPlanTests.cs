using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Moderation;
using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Execution;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Storage;
using ReelBolt.WorkflowEngine.Services.Video;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>
/// Burned captions, dialogue gating and the intelligibility facts through the REAL
/// <see cref="RunTimelinePlanner"/> (docs/voiceover.md "Captions" / "Pickups and dubs" /
/// "Review facts"). The first test is the load-bearing one: with <c>EnableVoiceover=true</c> and
/// <c>EnableCaptions=false</c> (the default) the filtergraph and the output-summary key set are
/// exactly the phase-1 voiceover shape — no drawtext, no <c>[vcap]</c>, no <c>captions</c> key.
/// Fixture builders are copies of <see cref="VoiceoverBackwardCompatibilityTests"/>' so this file
/// observes the executor the same way.
/// </summary>
[Collection(VideoFilterProbeCacheCollection.Name)]
public class CaptionPlanTests
{
    private static readonly Guid ProjectId = Guid.NewGuid();
    private const string AnalysisKey = "projects/p/agentFiles/video-analysis/e/step-1-analysis.json";
    private const string SourceVideoKey = "projects/p/outputFiles/e/render.mp4";

    private static readonly (string Text, double S, double E)[] Words =
    [
        ("deploys", 0.0, 0.4), ("go", 0.4, 0.6), ("from", 0.6, 0.8), ("forty", 0.8, 1.2),
        ("minutes", 1.2, 1.7), ("to", 1.7, 1.9), ("four", 1.9, 2.4)
    ];

    // -----------------------------------------------------------------------
    // T-006: captions are moderated once, before any scratch text file or argv.
    // -----------------------------------------------------------------------

    // =======================================================================
    // CaptionSource.Transcript: subtitles from the clip's own speech (docs/voiceover.md "Subtitles from the transcript").
    // =======================================================================

    private static readonly VideoAnalysisSegment[] TranscriptSegments =
    [
        new("t0", "s0", 1.0, 3.0, "Welcome to the product tour."),
        new("t1", "s0", 4.0, 6.0, "Today we look at deploys.")
    ];

    private static async Task<(StepExecutionResult Result, IReadOnlyList<string>? Args, Dictionary<string, string> Uploads)> RunTranscriptAsync(
        Func<RunTimelineStepConfig, RunTimelineStepConfig> configure,
        IReadOnlyList<VideoAnalysisSegment>? segments,
        string? translationOutput = null,
        string filters = FiltersWithLibass,
        string? staleTranslationOutput = null)
    {
        StepExecutionContext context = CreateContext(
            cfg => configure(cfg with { EnableCaptions = true, CaptionSource = CaptionSource.Transcript }),
            out Mock<IProjectFileWorkspace> workspace, withWords: false, segments: segments, translationOutput: translationOutput,
            staleTranslationOutput: staleTranslationOutput);

        IReadOnlyList<string>? args = null;
        RunTimelinePlanner executor = CreateExecutor(workspace, a => args = a, filters);

        Dictionary<string, string> uploads = new(StringComparer.Ordinal);
        workspace
            .Setup(w => w.UploadArtifactAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<string>()))
            .ReturnsAsync((Guid _, string local, string name, string mime, CancellationToken _, string _) =>
            {
                if (name.EndsWith(".srt", StringComparison.Ordinal) || name.EndsWith(".vtt", StringComparison.Ordinal))
                    uploads[name + "|" + mime] = File.ReadAllText(local);
                return $"projects/p/agentFiles/{name}";
            });
        workspace.SetupRegisteredRenderPublish();

        StepExecutionResult result = await executor.PlanAsync(context);
        return (result, args, uploads);
    }

    [Fact]
    public async Task Transcript_captions_without_a_transcript_fail_with_a_named_code()
    {
        var (result, args, uploads) = await RunTranscriptAsync(cfg => cfg, segments: null);

        result.Status.Should().Be(StepStatus.Failed);
        result.Output.Should().Contain("CAPTIONS_NO_TRANSCRIPT");
        args.Should().BeNull("no encode was started");
        uploads.Should().BeEmpty();
    }

    [Fact]
    public async Task The_default_voiceover_source_has_no_transcript_keys_and_writes_no_subtitle_files()
    {
        StepExecutionContext context = CreateContext(
            cfg => cfg with { EnableVoiceover = true, VoiceoverStepOrder = 3, EnableCaptions = true },
            out Mock<IProjectFileWorkspace> workspace, withWords: true, segments: TranscriptSegments);

        StepExecutionResult result = await CreateExecutor(workspace, filters: FiltersWithLibass).PlanAsync(context);

        result.Status.Should().Be(StepStatus.Completed, because: result.ErrorDetails ?? result.Output);
        using JsonDocument doc = JsonDocument.Parse(result.Output);
        doc.RootElement.TryGetProperty("subtitleStorageKeys", out _).Should().BeFalse();
        JsonElement captions = doc.RootElement.GetProperty("captions");
        captions.TryGetProperty("source", out _).Should().BeFalse();
        captions.TryGetProperty("transcript", out _).Should().BeFalse();
        captions.TryGetProperty("subtitleFiles", out _).Should().BeFalse();
    }

    private sealed class FakeGate : IContentModerationGate
    {
        public FakeGate(ModerationAction action, bool available = true)
        {
            Decision = new ModerationDecision(
                action, available, action == ModerationAction.Review, null, Message, "hash");
        }

        public const string Message = "This caption cannot be rendered.";
        public ModerationDecision Decision { get; }
        public List<ModerationInput> Inputs { get; } = [];
        public List<ModerationAttribution> Attributions { get; } = [];

        public Task<ModerationDecision> ModerateAsync(
            ModerationInput input, ModerationAttribution attribution, CancellationToken ct)
        {
            Inputs.Add(input);
            Attributions.Add(attribution);
            return Task.FromResult(Decision);
        }

        public Task<bool> ScreenGenerationPromptAsync(
            string text, IReadOnlyList<ModerationImageInput> images, ModerationAttribution attribution, CancellationToken ct)
            => Task.FromResult(Decision.Action != ModerationAction.Block);

        public Task<bool> ScreenGeneratedTextAsync(
            string text, string site, ModerationAttribution attribution, CancellationToken ct)
            => Task.FromResult(Decision.Action != ModerationAction.Block);

        public Task<bool> ScreenPublishAsync(
            ModerationInput input, ModerationAttribution attribution, CancellationToken ct)
            => Task.FromResult(Decision.Available && Decision.Action != ModerationAction.Block);
    }

    [Fact]
    public async Task A_blocked_caption_fails_before_any_ffmpeg_call_and_never_writes_a_text_file()
    {
        StepExecutionContext context = CreateContext(
            cfg => cfg with { EnableVoiceover = true, VoiceoverStepOrder = 3, EnableCaptions = true },
            out Mock<IProjectFileWorkspace> workspace, withWords: true);
        bool anyFfmpegCall = false;
        var gate = new FakeGate(ModerationAction.Block);

        StepExecutionResult result = await CreateExecutor(workspace, anyFfmpegCall: () => anyFfmpegCall = true, moderation: gate)
            .PlanAsync(context);

        result.Status.Should().Be(StepStatus.Failed);
        result.FailureClass.Should().Be(FailureClass.UserInput);
        result.ErrorDetails.Should().Be(FakeGate.Message);
        anyFfmpegCall.Should().BeFalse("moderation runs before the availability probe and the render");
        gate.Inputs.Should().ContainSingle();
        gate.Inputs[0].Text.Should().Contain("deploys go from forty minutes to four");
        gate.Attributions[0].Surface.Should().Be(ModerationSurface.GeneratedText);
        gate.Attributions[0].Kind.Should().Be(ModerationContentKind.Text);
    }

    [Theory]
    [InlineData(ModerationAction.Allow, true)]
    [InlineData(ModerationAction.Review, true)]
    [InlineData(ModerationAction.Unavailable, false)]
    public async Task Captions_proceed_on_allow_review_and_unavailable(ModerationAction action, bool available)
    {
        StepExecutionContext context = CreateContext(
            cfg => cfg with { EnableVoiceover = true, VoiceoverStepOrder = 3, EnableCaptions = true, CaptionMaxCharsPerCue = 22 },
            out Mock<IProjectFileWorkspace> workspace, withWords: true);
        var gate = new FakeGate(action, available);

        StepExecutionResult result = await CreateExecutor(workspace, moderation: gate).PlanAsync(context);

        result.Status.Should().Be(StepStatus.Completed, because: result.ErrorDetails ?? result.Output);
        using JsonDocument doc = JsonDocument.Parse(result.Output);
        doc.RootElement.GetProperty("captions").GetProperty("applied").GetBoolean().Should().BeTrue();
        gate.Inputs.Should().ContainSingle();
    }

    [Fact]
    public async Task EnableCaptions_with_stream_copy_is_a_hard_config_error()
    {
        StepExecutionContext context = CreateContext(
            cfg => cfg with { Mode = RunTimelineMode.StreamCopy, AllowKeyframeSnapping = true, EnableCaptions = true },
            out Mock<IProjectFileWorkspace> workspace, withWords: false);

        StepExecutionResult result = await CreateExecutor(workspace).PlanAsync(context);

        result.Status.Should().Be(StepStatus.Failed);
        using JsonDocument doc = JsonDocument.Parse(result.Output);
        doc.RootElement.GetProperty("error").GetProperty("code").GetString().Should().Be("CAPTIONS_REQUIRE_REENCODE");
    }

    // =======================================================================
    // Fixture
    // =======================================================================

    /// <summary>What the mocked <c>ffmpeg -filters</c> reports by default: drawtext but NO libass, so the drawtext degrade path runs.</summary>
    private const string FiltersWithoutLibass = "... drawtext ... perspective alphamerge colorbalance colorlevels hue eq";

    /// <summary>The same build WITH libass — the <c>ass</c> filter listed exactly as a real <c>ffmpeg -filters</c> line shows it.</summary>
    private const string FiltersWithLibass = " .. ass               V->V       Render ASS subtitles onto input video using the libass library.\n" + FiltersWithoutLibass;

    private static RunTimelinePlanner CreateExecutor(
        Mock<IProjectFileWorkspace> workspace, Action<IReadOnlyList<string>>? ffmpegArgsCaptured = null,
        string filters = FiltersWithoutLibass, string? captionFontsDir = null,
        Action? anyFfmpegCall = null, IContentModerationGate? moderation = null)
    {
        RunTimelinePlanner.ResetDrawtextAvailabilityCacheForTests();
        RunTimelinePlanner.ResetAmixNormalizeCacheForTests();
        ScreenInsertResolver.ResetPerspectiveAvailabilityCacheForTests();
        RunTimelinePlanner.ResetColorGradeFiltersCacheForTests();

        var toolRunner = new Mock<IVideoToolRunner>();
        toolRunner
            .Setup(t => t.RunFfmpegAsync(It.Is<IReadOnlyList<string>>(a => a.Contains("-filters")), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .Callback(() => anyFfmpegCall?.Invoke())
            .ReturnsAsync(new VideoToolResult(0, filters, string.Empty, false));
        toolRunner
            .Setup(t => t.RunFfmpegAsync(It.Is<IReadOnlyList<string>>(a => !a.Contains("-filters")), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .Callback<IReadOnlyList<string>, TimeSpan, CancellationToken>((args, _, _) => { anyFfmpegCall?.Invoke(); ffmpegArgsCaptured?.Invoke(args); })
            .ReturnsAsync(new VideoToolResult(0, string.Empty, string.Empty, false));
        toolRunner
            .Setup(t => t.RunFfmpegAsync(It.Is<IReadOnlyList<string>>(a => !a.Contains("-filters")), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>>()))
            .Callback<IReadOnlyList<string>, TimeSpan, CancellationToken, Action<string>>((args, _, _, _) => { anyFfmpegCall?.Invoke(); ffmpegArgsCaptured?.Invoke(args); })
            .ReturnsAsync(new VideoToolResult(0, string.Empty, string.Empty, false));
        toolRunner
            .Setup(t => t.RunFfmpegAsync(It.Is<IReadOnlyList<string>>(a => a.Contains("filter=amix")), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VideoToolResult(0, "... normalize ...", string.Empty, false));

        var mediaProbe = new Mock<IMediaProbe>();
        mediaProbe
            .Setup(p => p.ProbeAsync(It.IsAny<IMediaWorkspace>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MediaProbeResult(10, 30, 1, 1920, 1080, "h264", "aac", 48000));

        workspace
            .Setup(w => w.UploadArtifactAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<string>()))
            .ReturnsAsync("projects/p/agentFiles/video-analysis/e/step-4-edl.json");
        workspace.SetupRegisteredRenderPublish();
        workspace
            .Setup(w => w.UploadBinaryFileAsync(
                It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<SummaryStatus>(), It.IsAny<FileIndexingStatus>(), It.IsAny<CancellationToken>(),
                It.IsAny<string>(), It.IsAny<string?>()))
            .ReturnsAsync((Guid projectId, string _, string fileName, string mime, SummaryStatus _, FileIndexingStatus _,
                CancellationToken _, string category, string? _) =>
                new ProjectWorkspaceFile(
                    Guid.NewGuid(), projectId, fileName, null, category,
                    $"projects/{projectId}/{category}/{Guid.NewGuid():D}.mp4", mime, 1024, DateTime.UtcNow, null));
        workspace.SetupRegisteredRenderPublish();

        var options = Options.Create(new VideoEditingOptions
        {
            ScratchPath = Path.Combine(Path.GetTempPath(), "caption-compile-tests", Guid.NewGuid().ToString("N")),
            MaxConcurrentJobs = 1,
            AnalyzeTimeoutSeconds = 30,
            CompileTimeoutSeconds = 30,
            CaptionFontsDir = captionFontsDir ?? Path.Combine(Path.GetTempPath(), "no-caption-fonts-" + Guid.NewGuid().ToString("N"))
        });

        return new RunTimelinePlanner(
            toolRunner.Object, mediaProbe.Object, workspace.Object, new Mock<IServiceScopeFactory>().Object,
            options, NullLogger<RunTimelinePlanner>.Instance, moderation: moderation);
    }

    private static StepExecutionContext CreateContext(
        Func<RunTimelineStepConfig, RunTimelineStepConfig> configure,
        out Mock<IProjectFileWorkspace> workspace,
        bool withWords,
        IReadOnlyList<VideoAnalysisSegment>? segments = null,
        string? translationOutput = null,
        string? staleTranslationOutput = null)
    {
        workspace = new Mock<IProjectFileWorkspace>();

        VideoAnalysisArtifact artifact = new(
            Version: 1,
            Media: new VideoAnalysisMedia(10.0, 30, 1, 1920, 1080),
            Shots: [new VideoAnalysisShot("s0", 0.0, 10.0, Audio: new VideoAnalysisShotAudio(-30, -12, 0.8, "Normal"))],
            SilenceSpans: [],
            Segments: segments ?? [],
            Words: [],
            OfferedIds: ["s0"],
            Provenance: new VideoAnalysisProvenance(VideoTranscriptionMode.Off, false, false),
            Placements: null,
            OfferedPlacementIds: null);
        string artifactJson = JsonSerializer.Serialize(artifact, JsonOptions());

        string decisionJson = JsonSerializer.Serialize(new
        {
            keep = new[] { new { fromId = "s0", toId = "s0", reason = "keep" } },
            editRationale = "test",
            suggestedTitle = "Test"
        });

        // One `ok` line at declared start 2.0, 3.0 s long, speaking the sanitized text below.
        string voiceoverOutputJson = JsonSerializer.Serialize(new
        {
            view = new
            {
                lines = new object[]
                {
                    new
                    {
                        id = "vo0",
                        startSec = 2.0,
                        durationSec = 3.0,
                        status = "ok",
                        storageKey = $"projects/{ProjectId}/agentFiles/voiceover/lines/abc.wav",
                        text = "deploys go from forty minutes to four",
                        words = withWords ? Words.Select(w => new { text = w.Text, startSec = w.S, endSec = w.E }).ToArray() : null
                    }
                }
            },
            meta = new { }
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull });

        workspace
            .Setup(w => w.DownloadStorageKeyToFileAsync(It.IsAny<Guid>(), AnalysisKey, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns<Guid, string, string, CancellationToken>((_, _, destPath, _) => { File.WriteAllText(destPath, artifactJson); return Task.CompletedTask; });
        workspace
            .Setup(w => w.DownloadStorageKeyToFileAsync(It.IsAny<Guid>(), SourceVideoKey, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns<Guid, string, string, CancellationToken>((_, _, destPath, _) => { File.WriteAllBytes(destPath, [0x00, 0x01, 0x02]); return Task.CompletedTask; });
        workspace
            .Setup(w => w.DownloadStorageKeyToFileAsync(
                It.IsAny<Guid>(), It.Is<string>(s => s.Contains("/agentFiles/voiceover/", StringComparison.Ordinal)), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns<Guid, string, string, CancellationToken>((_, _, destPath, _) => { File.WriteAllBytes(destPath, [0x00, 0x01, 0x02]); return Task.CompletedTask; });
        workspace
            .Setup(w => w.ListFilesAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ProjectWorkspaceFile>());

        RunTimelineStepConfig config = configure(new RunTimelineStepConfig(
            Version: 1,
            Decision: new ExtractInputRef(ExtractInputSource.Step, StepOrder: 2),
            AnalysisStepOrder: 1));

        var step = new WorkflowStep
        {
            Id = Guid.NewGuid(),
            StepOrder = 4,
            StepType = StepType.VideoCompile,
            PlanConfigJson = JsonSerializer.Serialize(config, JsonOptions())
        };
        var analyzeStep = new WorkflowStep
        {
            Id = Guid.NewGuid(),
            StepOrder = 1,
            StepType = StepType.VideoAnalyze,
            VideoAnalyzeConfigJson = JsonSerializer.Serialize(
                new VideoAnalyzeStepConfig(Version: 1, Source: new VideoSourceRef(VideoSourceKind.PreviousStepOutput)), JsonOptions())
        };

        List<StepOutputHistoryEntry> history =
        [
            new StepOutputHistoryEntry(0, "Render", "{}", OutputStorageKey: SourceVideoKey, ArtifactStorageKey: null),
            new StepOutputHistoryEntry(1, "Analyze", "{}", OutputStorageKey: null, ArtifactStorageKey: AnalysisKey),
            new StepOutputHistoryEntry(2, "StoryEditor", decisionJson, OutputStorageKey: null, ArtifactStorageKey: null),
            new StepOutputHistoryEntry(3, "Voiceover", voiceoverOutputJson, OutputStorageKey: null, ArtifactStorageKey: null)
        ];
        if (staleTranslationOutput is not null)
            history.Add(new StepOutputHistoryEntry(5, "Translate", staleTranslationOutput, OutputStorageKey: null, ArtifactStorageKey: null));
        if (translationOutput is not null)
            history.Add(new StepOutputHistoryEntry(5, "Translate", translationOutput, OutputStorageKey: null, ArtifactStorageKey: null));

        return new StepExecutionContext
        {
            Execution = new WorkflowExecution { Id = Guid.NewGuid(), ProjectId = ProjectId },
            Step = step,
            AllSteps = [analyzeStep, step],
            AccumulatedOutput = decisionJson,
            StepOutputHistory = history,
            CurrentStepIndex = history.Count - 1,
            IterationCount = 0,
            CorrelationId = "test",
            CancellationToken = CancellationToken.None
        };
    }

    private static string ExtractFilterGraph(IReadOnlyList<string> args)
    {
        int scriptIndex = args.ToList().IndexOf("-filter_complex_script");
        if (scriptIndex >= 0)
            return File.ReadAllText(args[scriptIndex + 1]);
        int index = args.ToList().IndexOf("-filter_complex");
        index.Should().BeGreaterThan(-1);
        return args[index + 1];
    }

    private static JsonSerializerOptions JsonOptions() => new(JsonSerializerDefaults.Web)
    {
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
    };
}
