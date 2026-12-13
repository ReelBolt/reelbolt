using ReelBolt.WorkflowEngine.Services.Voiceover;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Amazon.S3;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ReelBolt.Shared;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Data.OutputSchemas;
using ReelBolt.Shared.Inference;
using ReelBolt.Shared.Metering;
using ReelBolt.Shared.Moderation;
using ReelBolt.Shared.Storage;
using ReelBolt.Shared.Styles;
using ReelBolt.Shared.Tenancy;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Data;
using ReelBolt.WorkflowEngine.Execution.Caching;
using ReelBolt.WorkflowEngine.Services.Compute;
using ReelBolt.WorkflowEngine.Services.DesignSystems;
using ReelBolt.WorkflowEngine.Services.Segmentation;
using ReelBolt.WorkflowEngine.Services.Storage;
using ReelBolt.WorkflowEngine.Services.Briefs;
using ReelBolt.WorkflowEngine.Services.Styles;
using HdrToneMap = ReelBolt.WorkflowEngine.Services.Video.TimelineRender.HdrToneMap;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.Dynamics;
using ReelBolt.WorkflowEngine.Services.Video.Timeline;
using ReelBolt.WorkflowEngine.Services.Video.Timeline.Anchors;
using ReelBolt.WorkflowEngine.Services.Video.Timeline.Translators;
using ReelBolt.Shared.Editing.Color;
using ReelBolt.Shared.Editing.Silence;
using CameraProfileStage = ReelBolt.WorkflowEngine.Services.Video.TimelineRender.CameraProfileStage;
using FfmpegCameraProfileCapability = ReelBolt.WorkflowEngine.Services.Video.TimelineRender.FfmpegCameraProfileCapability;
using TimelinePrimitives = ReelBolt.Shared.Editing.TimelinePrimitives;

namespace ReelBolt.WorkflowEngine.Execution.StepExecutors;

/// <summary>
/// Plans a run's film: the deterministic, non-LLM resolution of an editorial decision's opaque ids to frame-accurate times against a
/// VideoAnalyze artifact, and the planning of every layer of the cut (graphics, inserts, captions, voiceover, music, sound, region effects,
/// generated clips). It plans and reports; it never encodes.
///
/// Deliberately has NO dependency on <c>IChatClient</c>, <c>IAgentRegistry</c>, or any transcription abstraction: planning never talks to a
/// model or performs ASR, only code and ffprobe-style probes. Never throws: every path, including an unexpected exception, returns a
/// <see cref="StepExecutionResult"/> whose Output is valid JSON.
/// </summary>
public partial class RunTimelinePlanner
{
    internal static string CoverCropFilter(int cw, int ch, CropFocus? focus) => CoverCropFilters.CoverCropFilter(cw, ch, focus);

    // The one options object the compile config is read with, shared with the parity inventory's reading of a stored config.
    private static readonly JsonSerializerOptions ConfigJsonOptions = ReelBolt.Shared.Editing.StoredCompileConfigReader.ConfigJson;

    internal static readonly JsonSerializerOptions ArtifactJsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    internal static readonly JsonSerializerOptions DecisionJsonOptions = new(JsonSerializerDefaults.Web);

    private static readonly JsonSerializerOptions EnvelopeJsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>The pure cut-planning stages, shared with the engine's other paths; this executor only supplies their inputs.</summary>
    private static readonly ICutPlanner CutPlan = CutPlanner.Default;

    /// <summary>Two resolved spans within this of each other (seconds) are treated as touching.</summary>
    private const double AdjacencyEpsilonSec = 1e-6;

    // R11: workflow-author-supplied config still reaches ffmpeg argv, so it is validated exactly
    // as strictly as model output would be, even though the frontend already constrains its
    // selects to these values.
    private static readonly HashSet<string> AllowedVideoCodecs =
        new(StringComparer.OrdinalIgnoreCase) { "libx264", "libx265", "libvpx-vp9" };

    private static readonly HashSet<string> AllowedAudioCodecs =
        new(StringComparer.OrdinalIgnoreCase) { "aac", "libmp3lame", "copy" };

    private static readonly HashSet<string> AllowedPresets = new(StringComparer.OrdinalIgnoreCase)
    {
        "ultrafast", "superfast", "veryfast", "faster", "fast", "medium", "slow", "slower", "veryslow"
    };

    // Phase 3 (motion graphics) — same allowlist discipline as the codec/preset sets above: this
    // is workflow-author-supplied config that still reaches ffmpeg's drawtext/drawbox filter
    // string, so it is validated exactly as strictly.
    private static readonly HashSet<string> NamedOverlayFontColors =
        new(StringComparer.OrdinalIgnoreCase) { "white", "black", "yellow" };

    private static readonly Regex HexColorPattern = new("^#[0-9A-Fa-f]{6}\\z", RegexOptions.Compiled);

    private static readonly HashSet<string> AllowedOverlayBoxColors =
        new(StringComparer.OrdinalIgnoreCase) { "black@0.45", "black@0.6", "white@0.4", "none" };

    // Cut transitions (see docs/video-editing.md "Cut transitions"): same allowlist discipline as
    // OverlayBoxColor/OverlayFontColor above — ProgramFadeColor is workflow-author config that
    // still reaches ffmpeg's fade= filter string.
    private static readonly HashSet<string> AllowedProgramFadeColors =
        new(StringComparer.OrdinalIgnoreCase) { "black", "white" };

    // Generated clips (plan §5 Wave A): the manifest's own storage key is a server-written object
    // key, but its EXTENSION is used to build a local scratch file name for the download, so it is
    // allowlisted here rather than trusted verbatim — the same discipline
    // AllowedRenderedAssetExtensions applies to a model-authored rendered-asset key.
    private static readonly HashSet<string> AllowedGeneratedClipExtensions =
        new(StringComparer.OrdinalIgnoreCase) { ".mp4", ".mov", ".webm", ".mkv" };

    /// <summary>Purpose words this wave actually places (see docs/video-generation.md "Planning the shots").</summary>
    private const string PurposeCutaway = "cutaway";

    private const string PurposeColdOpen = "coldopen";

    private const string PurposeEndCard = "endcard";

    private const string PurposeSeamBridge = "seambridge";

    /// <summary>
    /// Wave C (#93 phase 4): a generated clip composited INTO an offered tracked insert region
    /// (<c>r{n}</c>) rather than placed in the cut — routed through <see cref="ResolveInsertsAsync"/>
    /// as a third <c>InsertRequest</c> origin, <c>generated</c>, so no compositing rule exists twice.
    /// </summary>
    private const string PurposeScreenContent = "screencontent";

    /// <summary>The VideoGenerate step's own upload root for this project — the only place a generated clip's key may live.</summary>
    private static string GeneratedClipKeyPrefix(Guid projectId) => $"projects/{projectId}/agentFiles/generated/";

    /// <summary>
    /// The source an UNANCHORED voiceover line (Inline / ScriptScenes — a declared start, no
    /// anchor id) is resolved against: its declared <c>startSec</c> is a time on the primary
    /// source, and its picture-window fit is measured against that same source's placements.
    /// An ANCHORED line (NarrationPlan) never uses this — it is placed on its anchor's own clip
    /// (see <see cref="PlanVoiceoverLinePlacements"/>), which is what lets narration written for
    /// clip 5 of an 8-clip edit be heard at all.
    /// </summary>
    private const int VoiceoverSourceIndex = 0;

    /// <summary>
    /// Purpose words the planner's vocabulary contains but this compiler deliberately does NOT
    /// place — <c>Extend</c>. Degraded explicitly, never silently misplaced as a cutaway or a
    /// segment. (<c>SeamBridge</c> is placed: it is spliced into the cut itself, see
    /// <see cref="ResolveSeamBridgesAsync"/>; <c>ScreenContent</c> is routed to the tracked-insert
    /// path, see <see cref="ClassifyScreenContentCandidate"/>.)
    /// </summary>
    private static readonly HashSet<string> DeferredPurposeWords =
        new(StringComparer.OrdinalIgnoreCase) { "extend" };

    /// <summary>
    /// Process-lifetime "already said it" latch for the B8b watermark skip (see
    /// <see cref="ResolveOutputPolicyAsync"/>). Deliberately process-wide rather than per-execution:
    /// a watermarked plan with no asset configured is a DEPLOYMENT fact, not a per-run one, so a
    /// busy engine would otherwise write the same warning once per compile forever.
    /// </summary>
    private static int _watermarkSkipLogged;

    /// <summary>
    /// Two jobs, and only two, after D9b. It builds this step attempt's
    /// <see cref="LocalMediaWorkspace"/> and the media helpers composed from it
    /// (<see cref="GeneratedClipNormalizer"/>, <see cref="IAudioExtractor"/>), and it answers the
    /// process-lifetime ffmpeg BUILD capability probes below (<c>-filters</c> / <c>-h filter=…</c>:
    /// drawtext, libass, amix <c>normalize</c>, xfade/acrossfade, perspective/alphamerge and the
    /// colour-grade filters). Those probes take no file at all — they ask what this container's
    /// ffmpeg was compiled with, and their answer is cached for the life of the process — so they
    /// are deliberately NOT session operations and do not go through a per-execution workspace.
    /// Every other ffmpeg/ffprobe invocation in this file runs through the workspace.
    /// </summary>
    private readonly IVideoToolRunner _videoToolRunner;
    private readonly IMediaProbe _mediaProbe;

    /// <summary>
    /// D11: where this step attempt's media workspace comes from. Optional so the ~hundreds of
    /// existing tests that construct this executor with its established collaborators keep compiling
    /// unchanged; when absent the executor builds the local workspace itself, which is exactly what
    /// <c>Compute:Mode=Local</c> - the default, and every self-host install - makes the factory return
    /// anyway.
    /// </summary>
    private readonly IMediaWorkspaceFactory? _mediaWorkspaces;
    private readonly IProjectFileWorkspace _workspace;
    private readonly IScratchDiskGuard? _scratchGuard;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly VideoEditingOptions _options;
    private readonly ILogger<RunTimelinePlanner> _logger;
    private readonly IScreenInsertResolver _insertResolver;

    /// <summary>
    /// optional so every existing construction site keeps compiling. When present (production
    /// DI supplies the singleton registered by T-005), generated text is screened before it reaches
    /// drawtext; a Block fails the step, while Review and Unavailable proceed (fails open).
    /// </summary>
    private readonly IContentModerationGate? _moderation;

    /// <summary>The client's per-call text cap; caption/overlay text is moderated in chunks of this size.</summary>
    private readonly int _moderationMaxChars;

    /// <summary>
    /// The media-owned generated-clip normalizer (see <see cref="GeneratedClipNormalizer"/>).
    /// Deliberately CONSTRUCTED here rather than injected through the constructor: every compile
    /// test builds this executor directly with its six established collaborators, and the
    /// normalizer is a pure composition of the SAME two of them this executor already holds
    /// (<see cref="IVideoToolRunner"/> and <see cref="VideoEditingOptions"/>) — an extra
    /// constructor parameter would buy a public-surface break and nothing else.
    /// </summary>
    private readonly GeneratedClipNormalizer _clipNormalizer;

    /// <summary>
    /// Decodes a music track for <c>BeatSync</c> when the analyze step measured none — constructed
    /// from the runner for the same reason as <see cref="_clipNormalizer"/>.
    /// </summary>
    private readonly IAudioExtractor _audioExtractor;

    /// <summary>
    /// D11: open this step attempt's media workspace through the compute decision. The executor no
    /// longer creates a <see cref="LocalMediaWorkspace"/> itself - that choice belongs to
    /// <see cref="IMediaWorkspaceFactory"/>, which asks the D6 selector - and the fallback below
    /// exists only for a test (or an embedding) that constructs this executor without a factory, where
    /// it reproduces exactly the local workspace this method used to build inline.
    /// </summary>
    private async Task<MediaWorkspaceOpenResult> OpenMediaWorkspaceAsync(
        StepExecutionContext context,
        WorkflowStep step,
        RunnerJobType jobType,
        string purpose,
        CancellationToken ct)
    {
        if (_mediaWorkspaces is null)
        {
            VideoScratchSpace localScratch = VideoScratchSpace.Create(_options, context.Execution.Id, step.Id, _logger);
            LocalMediaWorkspace local = LocalMediaWorkspace.Create(
                localScratch, _videoToolRunner, _workspace, context.Execution.ProjectId, _logger);
            return MediaWorkspaceOpenResult.Opened(new MediaWorkspaceLease(
                local,
                localScratch,
                ComputeDecision.Local(ComputeDecisionReasons.LocalMode),
                job: null,
                context.Execution.Id,
                step.StepOrder,
                _logger));
        }

        return await _mediaWorkspaces.OpenAsync(
            new MediaWorkspaceRequest(
                ExecutionId: context.Execution.Id,
                OrganizationId: context.Execution.OrganizationId,
                ProjectId: context.Execution.ProjectId,
                StepId: step.Id,
                StepOrder: step.StepOrder,
                JobType: jobType,
                Purpose: purpose),
            ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads a session text file through the workspace. Equivalent to
    /// <see cref="File.ReadAllTextAsync(string, CancellationToken)"/> for the UTF-8 content this
    /// pipeline writes, a leading byte-order mark included — <c>File.ReadAllText</c> strips one and
    /// a raw <see cref="Encoding.UTF8"/> decode would not.
    /// </summary>
    private static async Task<string> ReadWorkspaceTextAsync(
        IMediaWorkspace workspace, string virtualPath, CancellationToken ct)
    {
        byte[] bytes = await workspace.ReadAsync(virtualPath, ct).ConfigureAwait(false);
        string text = Encoding.UTF8.GetString(bytes);
        return text.Length > 0 && text[0] == '\uFEFF' ? text[1..] : text;
    }

    private static Task<string> PublishEngineDocumentAsync(
        IMediaWorkspace workspace, Guid projectId, string virtualPath, string fileName, CancellationToken ct,
        string contentType = "application/json")
        => workspace.UploadArtifactAsync(
            virtualPath,
            ProjectFilePath.BuildStorageKey(projectId, "agentFiles", directoryPath: null, storageFileName: fileName),
            contentType,
            ct);

    /// <summary>
    /// Writes a session text file. D11 moved this onto <see cref="IMediaWorkspace.WriteTextAsync"/>,
    /// which is the same bytes at the same session path for a local workspace and a real write into a
    /// REMOTE session's directory for a runner-backed one. The previous spelling -
    /// <c>MaterializeAsync</c> then <c>File.WriteAllTextAsync</c> - was correct only while every
    /// workspace was local: a remote <c>MaterializeAsync</c> returns the session-RELATIVE name, so
    /// writing it would have landed every filter script and drawtext slot file in the engine's own
    /// working directory while the runner's filtergraph looked for it in the session.
    /// </summary>
    private static Task WriteWorkspaceTextAsync(
        IMediaWorkspace workspace, string virtualPath, string content, CancellationToken ct, Encoding? encoding = null)
        => workspace.WriteTextAsync(virtualPath, content, encoding ?? MediaWorkspaceTexts.Utf8NoBom, ct);

    /// <summary>The order of a later ReviewLoop that loops back over this step and has its visual check on; null when none.</summary>
    private static int? ReviewVisualCheckStepOrder(StepExecutionContext context)
    {
        foreach (WorkflowStep s in context.AllSteps)
        {
            if (s.StepType == StepType.ReviewLoop && s.StepOrder > context.Step.StepOrder
                && s.LoopTargetStepOrder is { } target && target <= context.Step.StepOrder
                && ReviewLoopStepExecutor.TryReadConfig(s.ReviewLoopConfigJson)?.VisualCheck is { Enabled: true })
                return s.StepOrder;
        }

        return null;
    }

    /// <summary>
    /// The compile's wall-clock budget: the configured seconds, multiplied by the chosen resolution's
    /// pixel factor when that is above 1 (a 4K encode has four times the pixels of a 1080p one); never
    /// shortened for a smaller choice.
    /// </summary>
    internal static TimeSpan CompileTimeout(int configuredSeconds, int? outputResolution) =>
        TimeSpan.FromSeconds(Math.Min(SourceTimeoutPolicy.MaxSeconds, configuredSeconds * Math.Max(1.0, OutputResolution.PixelFactor(outputResolution))));

    private static T ParseEnumWord<T>(string? word, T fallback) where T : struct, Enum =>
        !string.IsNullOrWhiteSpace(word) && Enum.TryParse(word.Trim(), ignoreCase: true, out T parsed) && Enum.IsDefined(parsed)
            ? parsed
            : fallback;

    private static JsonArray ToJsonArray(List<JsonObject> nodes) =>
        new(nodes.Select(n => (JsonNode)n).ToArray());

    /// <summary>The shortest cutaway window that is placed (QA-DYN-51): three frames at 30 fps.</summary>
    internal const double MinCutawaySec = 0.0999;

    /// <summary>Human-readable form of an <see cref="ExtractInputRef"/> for a soft-failure message.</summary>
    private static string DescribeInputRef(ExtractInputRef reference) =>
        reference.From == ExtractInputSource.Step
            ? $"From=Step, StepOrder={reference.StepOrder?.ToString() ?? "<null>"}"
            : $"From={reference.From}";

    /// <summary>A length off by more than this fraction of <see cref="RunTimelineStepConfig.TargetDurationSec"/> is reported as missed.</summary>
    internal const double TargetLengthTolerance = 0.20;

    /// <param name="logMessage">
    /// The sentence written to the LOG, when it must differ from <paramref name="message"/>. A refusal whose
    /// message names the customer's own prompt passes a prompt-free sentence here (security finding F-1:
    /// the prompt describes the private subject of their footage and never reaches a log line). Null logs
    /// <paramref name="message"/>, which is what every prompt-free call site does.
    /// </param>
    private static readonly string[] UnusableContentReasons =
        ["content_not_video_or_image", "content_not_playable", "content_not_found", "content_not_in_project", "content_quarantined", "asset_download_or_probe_failed"];

    /// <summary>Why a whole-source insert applied nothing: a missing ffmpeg filter is ours, unusable content is the person's, else no screen was found.</summary>
    internal static string InsertNotAppliedCode(JsonObject? insertsNode, VideoAnalysisArtifact? artifact = null)
    {
        if (insertsNode?["unavailable"]?.GetValue<bool>() == true)
            return "INSERT_FILTER_UNAVAILABLE";
        if (insertsNode?["droppedInserts"] is JsonArray dropped
            && dropped.Any(d => d?["reason"]?.GetValue<string>() is { } reason && UnusableContentReasons.Contains(reason)))
            return "INSERT_CONTENT_UNUSABLE";
        // The tracker threw and degraded to "no tracks": that is ours, not a clip with no screen.
        if (artifact?.Provenance is { InsertTrackingDegraded: true, InsertTrackingApplied: false })
            return "INSERT_TRACKING_FAILED";
        return "INSERT_NOT_APPLIED";
    }

    private StepExecutionResult Failure(
        StepExecutionContext context, Stopwatch sw, string code, string message, string? artifactStorageKey = null,
        string? logMessage = null, FailureClass failureClass = FailureClass.None)
    {
        _logger.LogWarning("Run timeline step {StepOrder} failed: [{Code}] {LogMessage}",
            context.Step.StepOrder, code, logMessage ?? message);

        var envelope = new JsonObject
        {
            ["status"] = "failed",
            ["error"] = new JsonObject { ["code"] = code, ["message"] = message }
        };

        return new StepExecutionResult
        {
            FailureClass = failureClass,
            FailureCode = failureClass == FailureClass.None ? null : code,
            Output = envelope.ToJsonString(EnvelopeJsonOptions),
            NextStepIndex = context.CurrentStepIndex + 1,
            NewIterationCount = context.IterationCount,
            DurationMs = sw.ElapsedMilliseconds,
            TokensUsed = 0,
            Retryable = code != "RENDER_PART_UNPLACEABLE",
            Status = StepStatus.Failed,
            ErrorDetails = message,
            ArtifactStorageKey = artifactStorageKey
        };
    }

    /// <summary>Creates the planner with the media tools, storage, options and optional gates it plans against.</summary>
    public RunTimelinePlanner(
        IVideoToolRunner videoToolRunner,
        IMediaProbe mediaProbe,
        IProjectFileWorkspace workspace,
        IServiceScopeFactory scopeFactory,
        IOptions<VideoEditingOptions> options,
        ILogger<RunTimelinePlanner> logger,
        IMediaWorkspaceFactory? mediaWorkspaces = null,
        IContentModerationGate? moderation = null,
        IOptions<ContentModerationOptions>? moderationOptions = null,
        IScratchDiskGuard? scratchGuard = null)
    {
        _scratchGuard = scratchGuard;
        _mediaWorkspaces = mediaWorkspaces;
        _moderation = moderation;
        _moderationMaxChars = moderationOptions?.Value.MaxTextChars ?? 8000;
        _videoToolRunner = videoToolRunner;
        _mediaProbe = mediaProbe;
        _workspace = workspace;
        _scopeFactory = scopeFactory;
        _options = options.Value;
        _logger = logger;
        _insertResolver = new ScreenInsertResolver(
            workspace, scopeFactory, mediaProbe, videoToolRunner, options,
            NullLogger<ScreenInsertResolver>.Instance);
        _clipNormalizer = new GeneratedClipNormalizer(
            videoToolRunner, options, NullLogger<GeneratedClipNormalizer>.Instance);
        _audioExtractor = new FfmpegAudioExtractor(videoToolRunner, options.Value, NullLogger<FfmpegAudioExtractor>.Instance);
    }

}
