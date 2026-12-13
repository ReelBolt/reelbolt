using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing.Color;
using ReelBolt.Shared.Workflows;

namespace ReelBolt.Shared.Editing;

/// <summary>
/// The caller-supplied lookups <see cref="EditTimelineValidator"/> needs. Every one of them is a
/// plain dictionary so the validator stays pure — <c>ReelBolt.Shared</c> has no <c>DbContext</c>
/// and must never query a database.
/// </summary>
/// <param name="ExpectedProjectId">
/// The project the document is being validated FOR. An <see cref="AssetRef"/> that resolves
/// anywhere else is a violation, however well-formed it is.
/// </param>
/// <param name="AssetDurationFrames">
/// <see cref="AssetRef"/> → the referenced asset's known duration in frames. A MISSING key is
/// NOT a violation: it means the duration is not yet known, so the source-extent check degrades
/// to "unvalidated" for that clip rather than rejecting it. See the remarks on
/// <see cref="EditTimelineValidator"/> for why this is deliberately asymmetric with the two
/// ownership lookups below (where a missing key IS a violation).
/// </param>
/// <param name="ProjectFileOwners">
/// <c>ProjectFile.Id</c> → owning <c>ProjectId</c>. A missing key is a violation.
/// </param>
/// <param name="StepResultOwners">
/// <c>WorkflowStepResult.Id</c> → owning <c>ProjectId</c> (reached transitively through
/// <c>WorkflowExecution.ProjectId</c>). A missing key is a violation. This one map answers for
/// BOTH ways a document can name a step result — <c>AssetRefKind.StepResult</c> and
/// <see cref="Provenance.StepResultId"/> — so a caller must collect both id sets before querying,
/// or every provenance id resolves as "unknown".
/// </param>
/// <param name="SegmentationTrackIds">
/// Segmentation masks (<c>mask.kind == "segmentation"</c>): <c>WorkflowStepResult.Id</c> → the set of
/// <c>VideoSegmentationTrack.Id</c> (<c>g{n}</c>) its VideoAnalyze artifact carries. The caller includes an
/// entry ONLY for a VideoAnalyze result of the SAME project as <see cref="ExpectedProjectId"/>; a foreign,
/// missing, non-VideoAnalyze or track-less result is simply absent, and the validator refuses an absent id
/// with the same message as an unknown track, so the 400 is no existence oracle across projects. Null means
/// no segmentation lookups were supplied (every segmentation mask is then refused).
/// </param>
/// <param name="FramesPerSecond">
/// R01.6: the timeline's frame rate, used only to word a source-overrun message in seconds
/// (the frames of <see cref="AssetDurationFrames"/> are at this rate). Null words it in frames.
/// </param>
/// <remarks>
/// T-015 builds all three maps from the <c>InferenceApiDbContext</c> for the timeline's project
/// before calling the validator; nothing else is needed.
/// </remarks>
public sealed record EditTimelineValidationContext(
    Guid ExpectedProjectId,
    IReadOnlyDictionary<AssetRef, long> AssetDurationFrames,
    IReadOnlyDictionary<Guid, Guid> ProjectFileOwners,
    IReadOnlyDictionary<Guid, Guid> StepResultOwners,
    double? FramesPerSecond = null,
    IReadOnlyDictionary<Guid, IReadOnlySet<string>>? SegmentationTrackIds = null,
    IReadOnlyDictionary<Guid, IReadOnlyDictionary<string, SegmentationTrackFacts>>? SegmentationTrackFacts = null);

/// <summary>
/// The complete outcome of one <see cref="EditTimelineValidator.Validate"/> call.
/// </summary>
/// <param name="Violations">
/// EVERY violation found, in document order — never just the first. <c>Path</c> is a precise
/// dotted/indexed locator (e.g. <c>tracks[0].items[2].recordIn</c>) so a 400 response body built
/// from it tells the caller exactly which field to fix.
/// </param>
/// <remarks>
/// The tuple is <c>(string Path, string Message)</c>: <c>Path</c> says WHERE, <c>Message</c> says
/// WHAT and why.
/// </remarks>
public sealed record ValidationResult(IReadOnlyList<(string Path, string Message)> Violations)
{
    /// <summary>
    /// True when the document has no violations at all.
    /// </summary>
    public bool IsValid => Violations.Count == 0;
}

/// <summary>
/// Validates an <see cref="EditTimeline"/> document against the structural and cross-tenant
/// invariants the editing contract depends on. Pure: no I/O, no database, no clock.
/// </summary>
/// <remarks>
/// <para>
/// <b>Cross-tenant AssetRef resolution is the point of this type.</b> An <see cref="AssetRef"/> is
/// the one place a timeline document names an entity that lives outside itself, so it is the one
/// place a caller could smuggle a reference to another project's file or step result into the
/// caller's own timeline. Every ref must resolve, through the caller-supplied ownership maps,
/// to <see cref="EditTimelineValidationContext.ExpectedProjectId"/> and nowhere else. This mirrors
/// the trust boundary <c>StepResultArtifactsController</c>'s artifact endpoint already enforces;
/// getting it wrong is a cross-tenant data leak, not merely a bad document.
/// </para>
/// <para>
/// <b><see cref="Provenance.StepResultId"/> is the SECOND cross-tenant hole, and it is closed the
/// same way.</b> An <see cref="AssetRef"/> is not the only field that can name another project's
/// row: every <see cref="Item"/> carries an optional <see cref="Provenance"/>, and its
/// <see cref="Provenance.StepResultId"/> names a <c>WorkflowStepResult</c> exactly as
/// <c>AssetRefKind.StepResult</c> does. It is therefore resolved through the SAME
/// <see cref="EditTimelineValidationContext.StepResultOwners"/> map, with the same rule — absent
/// or foreign is a violation — and it is checked on EVERY item kind, since
/// <see cref="Provenance"/> lives on the base <see cref="Item"/> rather than on a subclass. See
/// <see cref="ValidateProvenance"/> for what is deliberately NOT checked alongside it, and why.
/// </para>
/// <para>
/// <b>Unknown asset DURATION is not a violation — deliberately, and asymmetrically with
/// OWNERSHIP.</b> The two lookups answer different kinds of question and are treated differently
/// on purpose:
/// </para>
/// <list type="bullet">
/// <item>
/// <description>
/// <b>Ownership</b> (<see cref="EditTimelineValidationContext.ProjectFileOwners"/> /
/// <see cref="EditTimelineValidationContext.StepResultOwners"/>): a MISSING entry IS a violation.
/// Ownership is a security property held in a database the caller can always consult, and
/// "unresolvable" must never be read as "trusted" — that rule is what stops one project's ref
/// from resolving into another's.
/// </description>
/// </item>
/// <item>
/// <description>
/// <b>Duration</b> (<see cref="EditTimelineValidationContext.AssetDurationFrames"/>): a MISSING
/// entry is NOT a violation. The source-extent check can only ever PROVE an overrun; the absence
/// of a duration means "not yet known", not "provably wrong", so it degrades to unvalidated
/// rather than to a rejection. No caller in this phase can populate that map at all —
/// <c>ProjectFile</c> has no duration column, the <c>MediaDerivative</c> table has no writer yet
/// and the Inference API has no ffprobe — so treating "unknown" as a violation would reject
/// every real <c>MediaClip</c> and make the whole validator unusable. A clip whose asset duration
/// IS supplied still gets the full overrun check, so a future phase that starts populating
/// durations (e.g. from <c>MediaDerivative.DurationSec</c>) automatically re-arms the check with
/// no change to this class.
/// </description>
/// </item>
/// </list>
/// <para>
/// In one line: an unresolvable <i>asset identity</i> is rejected, an unresolvable <i>asset
/// length</i> merely goes unchecked.
/// </para>
/// <para>
/// <b>What "unsanitizable text" means here.</b> <c>TitleClip</c>/<c>Caption</c> text must survive
/// <see cref="OverlayTextSanitizer.Sanitize"/> with something renderable left over — the render
/// path sanitizes text again and drops an overlay whose text sanitizes away, so a clip whose text
/// is null, whitespace-only, or composed entirely of characters the allowlist strips is a
/// document that cannot produce the output it claims. Text that merely CONTAINS such characters
/// (an apostrophe, <c>%</c>, <c>:</c>, an emoji) is NOT a violation: real ASR captions contain
/// apostrophes, and rejecting them would be a functional defect rather than a hardening. There is
/// deliberately no "text must equal its sanitized form" rule.
/// </para>
/// <para>
/// Every item is checked regardless of its <c>Enabled</c> flag — the document's geometry is the
/// contract, and a disabled item that has since been corrupted still has to survive a round trip
/// through the editor before it can be re-enabled.
/// </para>
/// </remarks>
public static class EditTimelineValidator
{
    /// <summary>
    /// Maximum number of tracks a document may carry.
    /// </summary>
    public const int MaxTracks = 64;

    /// <summary>
    /// Maximum number of items a single track may carry.
    /// </summary>
    public const int MaxItemsPerTrack = 5000;

    /// <summary>
    /// Maximum number of keyframes a single <see cref="Keyframed{T}"/> may carry.
    /// </summary>
    public const int MaxKeyframes = 256;

    /// <summary>P5: the longest clip that may be played in reverse, in timeline frames (reversing buffers the segment).</summary>
    public const int MaxReverseFrames = 1800;

    /// <summary>C2: the per-kind exception to <see cref="MaxKeyframes"/>: a track's duck keys and an insert plate's quad may carry this many keys (the insert's own quad stays at <see cref="MaxKeyframes"/>). Why 4096: one key per frame is about 2.3 minutes at 30 fps, enough for a tracked plate over a long take; a longer track is re-tracked in parts.</summary>
    public const int MaxDenseKeyframes = 4096;

    /// <summary>C2: most annotations on a timeline.</summary>
    public const int MaxAnnotations = 2000;

    /// <summary>The most muted spans one track may carry: the render builds one factor per span, and a real silence-trim Mute plan is far below this.</summary>
    public const int MaxMutedSpansPerTrack = 4096;

    /// <summary>C2: longest annotation or intent text.</summary>
    public const int MaxNoteLength = 500;

    /// <summary>C2: largest mesh side (points per row/column) of an insert surface.</summary>
    public const int MaxMeshSide = 16;

    /// <summary>C2: annotation kinds.</summary>
    public static readonly IReadOnlySet<string> AnnotationKinds = new HashSet<string>(StringComparer.Ordinal) { "removed", "intent", "note", "todo" };

    /// <summary>C2: intent kinds an item may carry.</summary>
    public static readonly IReadOnlySet<string> IntentKinds = new HashSet<string>(StringComparer.Ordinal) { "duck", "sfx", "title", "ramp", "transition", "flash", "note" };

    /// <summary>C2: speed-ramp easing words.</summary>
    public static readonly IReadOnlySet<string> RampEasings = new HashSet<string>(StringComparer.Ordinal) { "linear", "easeIn", "easeOut", "easeInOut" };

    /// <summary>C2: how far playbackRate may sit from a speed ramp's average rate.</summary>
    public const double RampRateTolerance = 0.01;

    /// <summary>
    /// C2: the rate a ramp averages to over its clip, with quadratic easing curves: linear and easeInOut weigh the end rate 1/2,
    /// easeIn 1/3 (slow start), easeOut 2/3 (fast start). The TS mirror (<c>rampAverageRate</c>) uses the same weights.
    /// </summary>
    public static double RampAverageRate(SpeedRamp ramp)
    {
        double weight = ramp.Easing switch { "easeIn" => 1.0 / 3.0, "easeOut" => 2.0 / 3.0, _ => 0.5 };
        return ramp.FromRate + (ramp.ToRate - ramp.FromRate) * weight;
    }

    /// <summary>C2: title size policies.</summary>
    public static readonly IReadOnlySet<string> TitleSizePolicies = new HashSet<string>(StringComparer.Ordinal) { "fixed", "fitWidth", "autoShrink" };

    /// <summary>N2: the edge of its band a band title's box hugs.</summary>
    public static readonly IReadOnlySet<string> TitleBandEdges = new HashSet<string>(StringComparer.Ordinal) { "top", "center", "bottom" };

    /// <summary>N2: the longest text or subtext a band title carries (the longest text a timeline action carries).</summary>
    public const int MaxBandTextChars = 500;

    /// <summary>C2: insert surface kinds.</summary>
    public static readonly IReadOnlySet<string> SurfaceKinds = new HashSet<string>(StringComparer.Ordinal) { "flat", "mesh" };

    /// <summary>C2: program-grade looks.</summary>
    public static readonly IReadOnlySet<string> GradeLooks = new HashSet<string>(StringComparer.Ordinal) { "none", "warm", "cool", "filmic", "vibrant", "muted", "mono" };

    /// <summary>C2: program-grade strengths.</summary>
    public static readonly IReadOnlySet<string> GradeStrengths = new HashSet<string>(StringComparer.Ordinal) { "subtle", "normal", "strong" };

    /// <summary>C2: program-grade shadow tones.</summary>
    public static readonly IReadOnlySet<string> GradeShadowTones = new HashSet<string>(StringComparer.Ordinal) { "neutral", "lifted", "deepened" };

    /// <summary>C2: program-grade highlight tones.</summary>
    public static readonly IReadOnlySet<string> GradeHighlightTones = new HashSet<string>(StringComparer.Ordinal) { "neutral", "softened", "brightened" };

    /// <summary>C2: most extra plates on an insert.</summary>
    public const int MaxInsertPlates = 8;

    /// <summary>The compile's per-insert keyframe ceiling; a moving mesh never carries more tracked frames than that.</summary>
    public const int MaxMeshFrames = 5000;

    /// <summary>N41: the surface an insert intent asks the resolver for.</summary>
    public static readonly IReadOnlySet<string> InsertIntentSurfaceWords = new HashSet<string>(StringComparer.Ordinal) { "auto", "flat", "mesh" };

    /// <summary>N41: whether the resolver keys the plate's silhouette matte.</summary>
    public static readonly IReadOnlySet<string> InsertIntentMatteWords = new HashSet<string>(StringComparer.Ordinal) { "inherit", "none" };

    /// <summary>N41: whether the resolver carries the plate's reflections.</summary>
    public static readonly IReadOnlySet<string> InsertIntentReflectionWords = new HashSet<string>(StringComparer.Ordinal) { "inherit", "none" };

    /// <summary>N41: how the insert content is shaped to the plate.</summary>
    public static readonly IReadOnlySet<string> InsertIntentFitWords = new HashSet<string>(StringComparer.Ordinal) { "auto", "contain", "cover", "stretch" };

    /// <summary>C2: why a clip is there.</summary>
    public static readonly IReadOnlySet<string> PurposeWords = new HashSet<string>(StringComparer.Ordinal) { "cutaway", "coldOpen", "endCard", "seamBridge" };

    /// <summary>C2: media-overlay forms.</summary>
    public static readonly IReadOnlySet<string> OverlayForms = new HashSet<string>(StringComparer.Ordinal) { "card", "pictureInPicture" };

    /// <summary>C2: what an overlay does with its own sound.</summary>
    public static readonly IReadOnlySet<string> OverlayAudioWords = new HashSet<string>(StringComparer.Ordinal) { "keep", "mute", "duck" };

    /// <summary>C2: voice-over modes.</summary>
    public static readonly IReadOnlySet<string> VoiceOverModes = new HashSet<string>(StringComparer.Ordinal) { "overMusic", "duckDialogue", "replaceDialogue" };

    /// <summary>C2: duck depth words.</summary>
    public static readonly IReadOnlySet<string> DuckDepths = new HashSet<string>(StringComparer.Ordinal) { "light", "medium", "deep" };

    /// <summary>C2: duck ramp words.</summary>
    public static readonly IReadOnlySet<string> DuckRamps = new HashSet<string>(StringComparer.Ordinal) { "fast", "medium", "slow" };

    /// <summary>C2: audio at a seam.</summary>
    public static readonly IReadOnlySet<string> SeamAudioWords = new HashSet<string>(StringComparer.Ordinal) { "none", "crossfade", "dipToSilence" };

    /// <summary>C2: program loudness target words (the render maps each to a LUFS target).</summary>
    public static readonly IReadOnlySet<string> LoudnessWords = new HashSet<string>(StringComparer.Ordinal) { "off", "streaming", "broadcast", "social" };

    /// <summary>P5: parametric EQ bands per track.</summary>
    public const int MaxEqBands = 4;

    /// <summary>The only <see cref="EditTimeline.SchemaVersion"/> the contract accepts.</summary>
    public const int SchemaVersion = 2;

    /// <summary>P5: the closed <c>xfade</c> transition catalogue — the only values <c>Transition.transitionType</c> may take.</summary>
    public static readonly IReadOnlySet<string> TransitionTypes = new HashSet<string>(StringComparer.Ordinal)
    {
        "fade", "dissolve", "fadeblack", "fadewhite", "fadegrays", "distance", "pixelize",
        "wipeleft", "wiperight", "wipeup", "wipedown", "wipetl", "wipetr", "wipebl", "wipebr",
        "slideleft", "slideright", "slideup", "slidedown",
        "smoothleft", "smoothright", "smoothup", "smoothdown",
        "circlecrop", "rectcrop", "circleopen", "circleclose",
        "vertopen", "vertclose", "horzopen", "horzclose",
        "diagtl", "diagtr", "diagbl", "diagbr",
        "hlslice", "hrslice", "vuslice", "vdslice",
        "radial", "zoomin", "squeezev", "squeezeh", "hblur",
        "coverleft", "coverright", "coverup", "coverdown", "revealleft", "revealright", "revealup", "revealdown",
        "hlwind", "hrwind", "vuwind", "vdwind"
    };

    /// <summary>P5: the easing words a transition accepts — the <see cref="InterpKind"/> names, camelCase.</summary>
    public static readonly IReadOnlySet<string> TransitionEasings = new HashSet<string>(StringComparer.Ordinal)
    {
        "linear", "easeInQuad", "easeOutQuad", "easeInOutQuad", "easeInCubic", "easeOutCubic", "easeInOutCubic", "step", "smoothstep"
    };

    /// <summary>P5: the closed generator catalogue — the only values <c>GeneratorClip.generatorType</c> may take.</summary>
    public static readonly IReadOnlySet<string> GeneratorTypes = new HashSet<string>(StringComparer.Ordinal) { "color", "bars", "testsrc", "flash", "tint" };

    /// <summary>P7: corrections per grade stack.</summary>
    public const int MaxGradeNodes = 8;

    /// <summary>P7: points per tone curve.</summary>
    public const int MaxCurvePoints = 16;

    /// <summary>P7: effects per clip.</summary>
    public const int MaxEffects = 8;

    /// <summary>Most region effects one clip may carry.</summary>
    public const int MaxRegionEffects = 4;

    /// <summary>Most segmentation tracks one mask (or one region effect's mask) may name; the compile resolves up to this many per effect.</summary>
    public const int MaxSegmentationTracksPerMask = 16;

    /// <summary>T-102: blur alone ranges to 2 (sigma = amount x 20, so one effect reaches the compile's canvas-fill sigma 40); every other effect stays in [0, 1].</summary>
    public const double MaxBlurAmount = 2.0;

    /// <summary>the longest whip window a clip may carry, in whole frames.</summary>
    public const int MaxWhipFrames = 120;

    /// <summary>a whip slide offset is a fraction of the canvas width; half a width is the compile's own whip.</summary>
    public const double MaxWhipOffset = 4.0;

    /// <summary>the horizontal Gaussian blur sigma a whip may carry, in pixels.</summary>
    public const double MaxWhipBlurSigma = 128.0;

    /// <summary>P7: colour groups per timeline.</summary>
    public const int MaxColorGroups = 32;

    /// <summary>The closed region-effect words (the workflow's <c>RegionEffect</c> set, lowercase).</summary>
    public static readonly IReadOnlySet<string> RegionEffectWords = new HashSet<string>(StringComparer.Ordinal) { "blur", "pixelate", "highlight", "spotlight", "colorpop", "outline", "flash", "glow" };

    /// <summary>P7: the closed effects catalogue — mirrored by the TS engine's <c>EFFECT_TYPES</c> and rendered by <c>GradeFilterBuilder.Effects</c>.</summary>
    public static readonly IReadOnlySet<string> EffectTypes = new HashSet<string>(StringComparer.Ordinal) { "blur", "sharpen", "vignette", "grain", "pixelate", "mono" };

    /// <summary>P7: the closed title-template catalogue.</summary>
    public static readonly IReadOnlySet<string> TitleTemplates = new HashSet<string>(StringComparer.Ordinal) { "plain", "lowerThird", "boxed", "outline", "card" };

    /// <summary>R09.6: the closed caption-look catalogue.</summary>
    public static readonly IReadOnlySet<string> CaptionLooks = new HashSet<string>(StringComparer.Ordinal) { "clean", "bold", "boxed", "outline", "spotlight" };

    /// <summary>The closed caption-font catalogue a kept caption look may name.</summary>
    public static readonly IReadOnlySet<string> CaptionFonts = new HashSet<string>(Enum.GetNames<CaptionFont>(), StringComparer.Ordinal);

    private static readonly System.Text.RegularExpressions.Regex CaptionColorWord = new(
        @"^(white|black|yellow|#[0-9A-Fa-f]{6})(@(0(\.[0-9]{1,3})?|1(\.0{1,3})?))?\z",
        System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>R09.6/R10.5: the 3x3 text-position pad.</summary>
    public static readonly IReadOnlySet<string> TextPositions = new HashSet<string>(StringComparer.Ordinal) { "topLeft", "topCenter", "topRight", "middleLeft", "center", "middleRight", "bottomLeft", "bottomCenter", "bottomRight" };

    /// <summary>P7: how a slowed clip makes its frames.</summary>
    public static readonly IReadOnlySet<string> RetimeQualities = new HashSet<string>(StringComparer.Ordinal) { "frame", "opticalFlow" };

    /// <summary>P7: the mask shapes.</summary>
    public static readonly IReadOnlySet<string> MaskKinds = new HashSet<string>(StringComparer.Ordinal) { "rect", "ellipse" };

    /// <summary>
    /// P8: how many levels a chain of compound clips (or of bus routing) may have, the root counting
    /// as level 1 — so a compound clip may sit at most three sequences deep.
    /// </summary>
    public const int MaxNestingDepth = 4;

    /// <summary>The smallest playback rate the renderer plays, and the validator admits.</summary>
    public const double MinPlaybackRate = 0.1;

    /// <summary>The largest playback rate the renderer plays, and the validator admits.</summary>
    public const double MaxPlaybackRate = 10.0;

    /// <summary>P8: sequences per timeline.</summary>
    public const int MaxSequences = 64;

    /// <summary>P8: buses per timeline.</summary>
    public const int MaxBuses = 16;

    /// <summary>P8: angles per multicam clip.</summary>
    public const int MaxMulticamAngles = 16;

    /// <summary>P8: angle switches per multicam clip.</summary>
    public const int MaxMulticamCuts = 2000;

    /// <summary>P8: the closed channel-map catalogue (<see cref="MediaClip.ChannelMap"/>).</summary>
    public static readonly IReadOnlySet<string> ChannelMaps = new HashSet<string>(StringComparer.Ordinal) { "stereo", "left", "right", "mono", "swap" };

    /// <summary>The clip's own program-audio words (<see cref="MediaClip.Audio"/>); <c>null</c>/absent is <c>mix</c>.</summary>
    public static readonly IReadOnlySet<string> AudioWords = new HashSet<string>(StringComparer.Ordinal) { "mix", "muted" };

    /// <summary>P8: the denoiser kinds this wave ships (<c>rnn</c> needs a model file the image does not carry).</summary>
    public static readonly IReadOnlySet<string> DenoiseKinds = new HashSet<string>(StringComparer.Ordinal) { "fft" };

    /// <summary>P8: the leveler kinds.</summary>
    public static readonly IReadOnlySet<string> LevelerKinds = new HashSet<string>(StringComparer.Ordinal) { "speech", "dynamic" };

    /// <summary>
    /// Validates <paramref name="document"/> against the editing contract, returning EVERY
    /// violation rather than the first.
    /// </summary>
    /// <param name="document">The document to validate.</param>
    /// <param name="context">The caller-supplied ownership and duration lookups.</param>
    /// <returns>A <see cref="ValidationResult"/> whose <see cref="ValidationResult.Violations"/> is empty for a valid document.</returns>
    public static ValidationResult Validate(EditTimeline document, EditTimelineValidationContext context)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(context);

        List<(string Path, string Message)> violations = [];

        // The contract is schema version 2 and nothing else: a document that omits the field reads
        // as 2 (the JSON constructor's default), any other value is refused rather than stored.
        if (document.SchemaVersion != SchemaVersion)
        {
            violations.Add((
                "schemaVersion",
                $"schemaVersion must be {SchemaVersion}, found {document.SchemaVersion}"));
        }

        if (document.Tracks is not { } tracks)
        {
            violations.Add(("tracks", "tracks must not be null"));
            return new ValidationResult(violations);
        }

        if (tracks.Count > MaxTracks)
        {
            violations.Add((
                "tracks",
                $"a timeline must carry at most {MaxTracks} tracks, found {tracks.Count}"));
        }

        HashSet<Guid> itemIds = [];
        ValidateTracks(tracks, "tracks", document, context, itemIds, violations);
        ValidateMarkers(document.Markers, violations);
        ValidateColorGroups(document, context, violations);
        ValidateSequences(document, context, itemIds, violations);
        ValidateBuses(document, violations);
        ValidateParity(document, violations);

        return new ValidationResult(violations);
    }

    /// <summary>
    /// The structural subset of <see cref="Validate"/> an edit op must leave behind: no duplicate
    /// track or item id, every item placed sanely and in order, every multicam clip's angles/active
    /// angle/cuts intact, compound references resolving without a cycle or over-deep chain, and bus
    /// routing acyclic and shallow enough. It reads nothing outside the document, so it needs no
    /// validation context; the engine runs it after every op (and every batch step) and refuses an
    /// op that would hand back a document the server would reject.
    /// </summary>
    public static ValidationResult ValidateStructure(EditTimeline document)
    {
        ArgumentNullException.ThrowIfNull(document);

        List<(string Path, string Message)> violations = [];
        HashSet<Guid> itemIds = [];
        if (document.Tracks is { } rootTracks)
        {
            HashSet<Guid> trackIds = [];
            for (int t = 0; t < rootTracks.Count; t++)
            {
                if (rootTracks[t] is not { } track) continue;
                if (!trackIds.Add(track.Id)) violations.Add(($"tracks[{t}].id", $"track id {track.Id} is duplicated"));
                if (track.Items is not { } items) continue;
                for (int i = 0; i < items.Count; i++)
                {
                    if (items[i] is not { } item) continue;
                    if (!itemIds.Add(item.Id)) violations.Add(($"tracks[{t}].items[{i}].id", $"item id {item.Id} is duplicated"));
                    if (item is MulticamClip multicam) ValidateMulticamStructure(multicam, $"tracks[{t}].items[{i}]", violations);
                }
            }
        }

        ValidateMarkers(document.Markers, violations);
        ValidateSequences(document, context: null, itemIds, violations);
        ValidateBuses(document, violations);
        return new ValidationResult(violations);
    }

    private static void ValidateMarkers(IReadOnlyList<Marker>? markers, List<(string Path, string Message)> violations)
    {
        HashSet<Guid> markerIds = [];
        if (markers is not { } list) return;
        for (int m = 0; m < list.Count; m++)
        {
            Marker? marker = list[m];
            if (marker is null)
            {
                violations.Add(($"markers[{m}]", "marker must not be null"));
                continue;
            }

            if (!markerIds.Add(marker.Id))
            {
                violations.Add(($"markers[{m}].id", $"marker id {marker.Id} is duplicated"));
            }
        }
    }

    /// <summary>
    /// Item types that carry picture and no sound, so an audio track has nothing to play from them.
    /// A <see cref="MediaClip"/> is NOT here: on an audio track it means the file's sound (a music
    /// bed, a camera file's audio from an OTIO import). Compound and multicam clips carry sound too.
    /// </summary>
    private static bool IsPictureOnly(Item item) =>
        item is TitleClip or GeneratorClip or InsertClip or Caption or AdjustmentClip;

    private static string ItemTypeName(Item item) => item switch
    {
        TitleClip => "title clip",
        GeneratorClip => "generator clip",
        InsertClip => "insert clip",
        Caption => "caption",
        AdjustmentClip => "adjustment clip",
        _ => "item"
    };

    /// <summary>The per-track checks, shared by the root <c>tracks</c> and every sequence's (P8).</summary>
    private static void ValidateTracks(
        IReadOnlyList<Track> tracks,
        string basePath,
        EditTimeline document,
        EditTimelineValidationContext? context,
        HashSet<Guid> itemIds,
        List<(string Path, string Message)> violations)
    {
        HashSet<Guid> trackIds = [];
        long programEnd = tracks.SelectMany(t => t?.Items ?? System.Array.Empty<Item>()).Where(i => i is not null).Select(i => i.RecordOut).DefaultIfEmpty(0).Max();
        for (int t = 0; t < tracks.Count; t++)
        {
            Track? track = tracks[t];
            string trackPath = $"{basePath}[{t}]";

            if (track is null)
            {
                violations.Add((trackPath, "track must not be null"));
                continue;
            }

            if (!trackIds.Add(track.Id))
            {
                violations.Add((trackPath + ".id", $"track id {track.Id} is duplicated"));
            }

            if (track.Items is not { } items)
            {
                violations.Add((trackPath + ".items", "items must not be null"));
                continue;
            }

            if (items.Count > MaxItemsPerTrack)
            {
                violations.Add((
                    trackPath + ".items",
                    $"a track must carry at most {MaxItemsPerTrack} items, found {items.Count}"));
            }

            for (int i = 0; i < items.Count; i++)
            {
                string itemPath = $"{trackPath}.items[{i}]";
                ValidateItemPlacement(items[i], itemPath, violations);

                if (items[i] is { } placed)
                {
                    if (!itemIds.Add(placed.Id))
                    {
                        violations.Add((itemPath + ".id", $"item id {placed.Id} is duplicated"));
                    }

                    if (context is not null)
                    {
                        ValidateItem(placed, itemPath, document, context, violations);
                    }
                    else
                    {
                        if (placed is MulticamClip multicam) ValidateMulticamStructure(multicam, itemPath, violations);
                        if (placed is MediaClip clip && PlaybackRateProblem(clip.PlaybackRate) is { } rateProblem)
                        {
                            violations.Add((itemPath + ".playbackRate", rateProblem));
                        }
                    }

                    if (track.Kind != TrackKind.Video && placed is MediaClip { BlendMode: { } blendWord } && blendWord != "normal")
                    {
                        violations.Add((
                            itemPath + ".blendMode",
                            $"blendMode '{blendWord}' is only allowed on a clip on a video track"));
                    }

                    if (track.Kind == TrackKind.Audio && IsPictureOnly(placed))
                    {
                        violations.Add((
                            itemPath,
                            $"a {ItemTypeName(placed)} is picture only and cannot sit on an audio track"));
                    }
                }
            }

            if (context is not null)
            {
                ValidateTrackAudio(track, trackPath, violations);
                ValidateKeyframedDouble(track.Duck, trackPath + ".duck", -60, 0, violations, maxKeys: MaxDenseKeyframes);
            }

            ValidateMutedSpans(track, trackPath, programEnd, violations);
            ValidateTrackOrdering(items, trackPath, violations);
        }

        ValidateLinkGroups(tracks, basePath, violations);
    }

    /// <summary>
    /// An item's record placement, checked by both the full validator and the post-op structural
    /// check: it must not start before zero and must span more than zero frames.
    /// </summary>
    private static void ValidateItemPlacement(Item? item, string path, List<(string Path, string Message)> violations)
    {
        if (item is null)
        {
            violations.Add((path, "item must not be null"));
            return;
        }

        if (item.RecordIn < 0)
        {
            violations.Add((path + ".recordIn", $"recordIn must be >= 0, found {item.RecordIn}"));
        }

        if (item.RecordIn >= item.RecordOut)
        {
            violations.Add((path + ".recordOut", $"recordOut ({item.RecordOut}) must be greater than recordIn ({item.RecordIn})"));
        }
    }

    /// <summary>A track's muted spans: a bounded count, whole non-negative frames, each a real span inside the programme.</summary>
    private static void ValidateMutedSpans(Track track, string trackPath, long programEnd, List<(string Path, string Message)> violations)
    {
        if (track.MutedSpans is not { } spans) return;
        string path = trackPath + ".mutedSpans";
        if (spans.Count > MaxMutedSpansPerTrack)
        {
            violations.Add((path, $"a track must carry at most {MaxMutedSpansPerTrack} muted spans, found {spans.Count}"));
        }

        for (int i = 0; i < spans.Count; i++)
        {
            MutedSpan? span = spans[i];
            string spanPath = $"{path}[{i}]";
            if (span is null)
            {
                violations.Add((spanPath, "muted span must not be null"));
                continue;
            }

            if (span.StartFrame < 0) violations.Add((spanPath + ".startFrame", $"startFrame must be >= 0, found {span.StartFrame}"));
            if (span.EndFrame <= span.StartFrame) violations.Add((spanPath + ".endFrame", $"endFrame ({span.EndFrame}) must be greater than startFrame ({span.StartFrame})"));
            if (span.EndFrame > programEnd) violations.Add((spanPath + ".endFrame", $"endFrame ({span.EndFrame}) must not run past the programme length ({programEnd})"));
        }
    }

    /// <summary>R08.1: the most clips one link group may hold.</summary>
    public const int MaxLinkGroupMembers = 8;

    /// <summary>R08.1: the longest <c>linkId</c>.</summary>
    public const int MaxLinkIdLength = 64;

    /// <summary>
    /// R08.1: a <c>linkId</c> is 1..<see cref="MaxLinkIdLength"/> characters of <c>[A-Za-z0-9_-]</c>; the clips
    /// sharing one (within one track list) sit on different tracks, share one source and number at most
    /// <see cref="MaxLinkGroupMembers"/>. A group of one is tolerated.
    /// </summary>
    private static void ValidateLinkGroups(IReadOnlyList<Track> tracks, string basePath, List<(string Path, string Message)> violations)
    {
        Dictionary<string, (HashSet<int> Tracks, AssetRef Asset, int Count)> groups = new(StringComparer.Ordinal);
        for (int t = 0; t < tracks.Count; t++)
        {
            if (tracks[t]?.Items is not { } items) continue;
            for (int i = 0; i < items.Count; i++)
            {
                if (items[i] is not MediaClip { LinkId: { } id } clip) continue;
                string linkPath = $"{basePath}[{t}].items[{i}].linkId";
                if (id.Length == 0 || id.Length > MaxLinkIdLength || !id.All(c => c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_' or '-'))
                {
                    violations.Add((linkPath, "a link needs a short name of letters, digits, dashes or underscores (up to 64 characters)"));
                    continue;
                }

                if (!groups.TryGetValue(id, out var group))
                {
                    groups[id] = ([t], clip.AssetRef, 1);
                    continue;
                }

                if (!group.Tracks.Add(t))
                {
                    violations.Add((linkPath, "two clips linked together cannot sit on the same track"));
                }
                else if (!Equals(group.Asset, clip.AssetRef))
                {
                    violations.Add((linkPath, "clips linked together must come from the same media"));
                }
                else if (group.Count + 1 > MaxLinkGroupMembers)
                {
                    violations.Add((linkPath, $"at most {MaxLinkGroupMembers} clips can be linked together"));
                }

                groups[id] = (group.Tracks, group.Asset, group.Count + 1);
            }
        }
    }

    /// <summary>
    /// P8: the sequences compound clips play — unique ids, a name, the same per-track rules as the
    /// root, and the nesting rules: a compound clip names an existing sequence, no sequence contains
    /// itself (directly or through another), and the chain from the root is at most
    /// <see cref="MaxNestingDepth"/> deep.
    /// </summary>
    private static void ValidateSequences(EditTimeline document, EditTimelineValidationContext? context, HashSet<Guid> itemIds, List<(string Path, string Message)> violations)
    {
        IReadOnlyList<EditSequence> sequences = document.Sequences ?? [];
        if (sequences.Count > MaxSequences)
        {
            violations.Add(("sequences", $"a timeline may carry at most {MaxSequences} sequences, found {sequences.Count}"));
        }

        Dictionary<Guid, (EditSequence Sequence, int Index)> byId = [];
        for (int i = 0; i < sequences.Count; i++)
        {
            EditSequence? sequence = sequences[i];
            string path = $"sequences[{i}]";
            if (sequence is null)
            {
                violations.Add((path, "sequence must not be null"));
                continue;
            }

            if (!byId.TryAdd(sequence.Id, (sequence, i)))
            {
                violations.Add((path + ".id", $"sequence id {sequence.Id} is duplicated"));
            }

            if (string.IsNullOrWhiteSpace(sequence.Name))
            {
                violations.Add((path + ".name", "sequence name must not be empty"));
            }

            if (sequence.Tracks is not { } tracks)
            {
                violations.Add((path + ".tracks", "tracks must not be null"));
                continue;
            }

            if (tracks.Count > MaxTracks)
            {
                violations.Add((path + ".tracks", $"a sequence must carry at most {MaxTracks} tracks, found {tracks.Count}"));
            }

            ValidateTracks(tracks, path + ".tracks", document, context, itemIds, violations);
        }

        // Nesting: walk from the root; a sequence on the current chain is a cycle, a chain longer
        // than MaxNestingDepth is too deep. Each compound clip is reported once, at its own path.
        HashSet<Guid> onPath = [];
        WalkCompounds(document.Tracks ?? [], "tracks", 1, byId, onPath, violations);
    }

    private static void WalkCompounds(
        IReadOnlyList<Track> tracks,
        string basePath,
        int depth,
        Dictionary<Guid, (EditSequence Sequence, int Index)> sequences,
        HashSet<Guid> onPath,
        List<(string Path, string Message)> violations)
    {
        for (int t = 0; t < tracks.Count; t++)
        {
            if (tracks[t]?.Items is not { } items) continue;
            for (int i = 0; i < items.Count; i++)
            {
                if (items[i] is not CompoundClip compound) continue;
                string path = $"{basePath}[{t}].items[{i}].sequenceId";
                if (!sequences.TryGetValue(compound.SequenceId, out (EditSequence Sequence, int Index) found))
                {
                    // Reported here (not in ValidateItem) so a sequence listed twice is not also
                    // "missing": the lookup is by the first occurrence.
                    violations.Add((path, $"sequence {compound.SequenceId} does not exist in this timeline"));
                    continue;
                }

                if (onPath.Contains(compound.SequenceId))
                {
                    violations.Add((path, $"sequence {compound.SequenceId} contains itself"));
                    continue;
                }

                if (depth >= MaxNestingDepth)
                {
                    violations.Add((path, $"compound clips may nest at most {MaxNestingDepth} deep"));
                    continue;
                }

                onPath.Add(compound.SequenceId);
                WalkCompounds(found.Sequence.Tracks ?? [], $"sequences[{found.Index}].tracks", depth + 1, sequences, onPath, violations);
                onPath.Remove(compound.SequenceId);
            }
        }
    }

    /// <summary>
    /// P8: the buses — unique ids, a name, the same audio ranges as a track, and routing that never
    /// cycles or exceeds <see cref="MaxNestingDepth"/>. A track or bus whose target bus does not
    /// exist is NOT a violation: like a colour-group member that was removed, it is tolerated and
    /// inert (the mix routes it to the master), so removing a bus never invalidates a document.
    /// </summary>
    private static void ValidateBuses(EditTimeline document, List<(string Path, string Message)> violations)
    {
        IReadOnlyList<AudioBus> buses = document.Buses ?? [];
        if (buses.Count > MaxBuses)
        {
            violations.Add(("buses", $"a timeline may carry at most {MaxBuses} buses, found {buses.Count}"));
        }

        Dictionary<Guid, AudioBus> byId = [];
        for (int i = 0; i < buses.Count; i++)
        {
            AudioBus? bus = buses[i];
            string path = $"buses[{i}]";
            if (bus is null)
            {
                violations.Add((path, "bus must not be null"));
                continue;
            }

            if (!byId.TryAdd(bus.Id, bus))
            {
                violations.Add((path + ".id", $"bus id {bus.Id} is duplicated"));
            }

            if (string.IsNullOrWhiteSpace(bus.Name))
            {
                violations.Add((path + ".name", "bus name must not be empty"));
            }

            if (bus.OutputBusId == bus.Id)
            {
                violations.Add((path + ".outputBusId", "a bus cannot feed itself"));
            }

            ValidateAudioChannel(bus.GainDb, bus.Pan, bus.Eq, bus.Dynamics, bus.Denoise, bus.Leveler, path, violations);
        }

        for (int i = 0; i < buses.Count; i++)
        {
            AudioBus? bus = buses[i];
            if (bus is null || bus.OutputBusId is null || bus.OutputBusId == bus.Id) continue;
            HashSet<Guid> seen = [bus.Id];
            Guid? next = bus.OutputBusId;
            int depth = 1;
            while (next is { } id && byId.TryGetValue(id, out AudioBus? target))
            {
                if (!seen.Add(id))
                {
                    violations.Add(($"buses[{i}].outputBusId", "bus routing forms a cycle"));
                    break;
                }

                depth++;
                if (depth > MaxNestingDepth)
                {
                    violations.Add(($"buses[{i}].outputBusId", $"buses may chain at most {MaxNestingDepth} deep"));
                    break;
                }

                next = target.OutputBusId;
            }
        }
    }

    /// <summary>
    /// Validates a single item's own fields: <c>recordIn</c>/<c>recordOut</c> sanity, its
    /// <see cref="Provenance"/>, its <see cref="AssetRef"/> (if it has one), its source extent, its
    /// keyframe count, and its text.
    /// </summary>
    private static void ValidateItem(
        Item item,
        string path,
        EditTimeline document,
        EditTimelineValidationContext context,
        List<(string Path, string Message)> violations)
    {
        // Checked before the per-kind switch and NOT inside it: Provenance sits on the base Item,
        // so every item kind — including the ones this switch has no case for — must be covered.
        ValidateProvenance(item.Provenance, path + ".provenance", context, violations);
        ValidateIntent(item.Intent, path + ".intent", violations);

        switch (item)
        {
            case MediaClip media:
                // Only worth checking the source extent when the ref itself is trustworthy — a
                // foreign or unknown ref is already reported and piling a second violation on it
                // would bury the security-relevant one in noise.
                if (ValidateAssetRef(media.AssetRef, path + ".assetRef", context, violations))
                {
                    ValidateMediaClipSourceExtent(media, path, context, violations);
                }

                ValidateMediaClipDepth(media, path, violations);
                ValidateMediaClipPicture(media, path, context, violations);
                ValidateMediaClipParity(media, path, violations);
                if (media.ChannelMap is null || !ChannelMaps.Contains(media.ChannelMap))
                {
                    violations.Add((path + ".channelMap", $"channelMap '{media.ChannelMap}' is not in the channel-map catalogue"));
                }

                if (media.Audio is { } audio && !AudioWords.Contains(audio))
                {
                    violations.Add((path + ".audio", $"audio '{audio}' is not in the clip-audio catalogue"));
                }

                // P3: the camera profile is a closed word. null means no transform, so only a
                // present value is checked; an audio-only asset may still carry one (ignored).
                if (media.InputProfile is { } inputProfile && !CameraProfiles.IsKnown(inputProfile))
                {
                    violations.Add((path + ".inputProfile", $"inputProfile '{inputProfile}' is not in the camera-profile catalogue"));
                }
                break;

            case CompoundClip compound:
                // The sequence lookup itself is reported by the nesting walk (ValidateSequences),
                // which also owns the cycle and depth rules; here only the clip's own fields.
                if (compound.SourceIn < 0)
                {
                    violations.Add((path + ".sourceIn", $"sourceIn must be >= 0, found {compound.SourceIn}"));
                }
                break;

            case MulticamClip multicam:
                ValidateMulticam(multicam, path, context, violations);
                break;

            case AdjustmentClip adjustment:
                ValidateGrade(adjustment.Grade, path + ".grade", context, violations);
                ValidateEffects(adjustment.Effects, path + ".effects", violations);
                break;

            case Transition transition:
                if (transition.TransitionType is null || !TransitionTypes.Contains(transition.TransitionType))
                {
                    violations.Add((
                        path + ".transitionType",
                        $"transitionType '{transition.TransitionType}' is not in the transition catalogue"));
                }

                if (transition.Easing is not null && !TransitionEasings.Contains(transition.Easing))
                {
                    violations.Add((path + ".easing", $"easing '{transition.Easing}' is not an interpolation kind"));
                }

                if (transition.AudioRamp is not null && !SeamAudioWords.Contains(transition.AudioRamp))
                {
                    violations.Add((path + ".audioRamp", $"audioRamp '{transition.AudioRamp}' is not in the seam-audio catalogue"));
                }

                break;

            case GeneratorClip generator:
                if (generator.GeneratorType is null || !GeneratorTypes.Contains(generator.GeneratorType))
                {
                    violations.Add((
                        path + ".generatorType",
                        $"generatorType '{generator.GeneratorType}' is not in the generator catalogue"));
                }

                ValidateKeyframedDouble(generator.Opacity, path + ".opacity", 0, 1, violations);
                if (generator.Purpose is not null && !PurposeWords.Contains(generator.Purpose))
                {
                    violations.Add((path + ".purpose", $"purpose '{generator.Purpose}' is not in the purpose catalogue"));
                }


                if (generator.GeneratorConfig is { } config && config.TryGetValue("color", out object? color))
                {
                    string? text = color switch
                    {
                        string str => str,
                        System.Text.Json.JsonElement { ValueKind: System.Text.Json.JsonValueKind.String } el => el.GetString(),
                        _ => null
                    };
                    if (text is null || !IsHexColor(text))
                    {
                        violations.Add((path + ".generatorConfig.color", "generator colour must be a #RRGGBB string"));
                    }
                }
                break;

            case InsertClip insert:
                if (insert.AssetRef is not null)
                {
                    ValidateAssetRef(insert.AssetRef, path + ".assetRef", context, violations);
                }

                ValidateQuadKeyframes(insert.Quad, path + ".quad", violations);
                ValidateInsertSurface(insert, path, context, violations);
                ValidateKeyer(insert.Matte, path + ".matte", violations);
                if (insert.InsertIntent is { } intent)
                {
                    ValidateInsertIntent(insert, intent, path, violations);
                }

                break;

            case TitleClip title:
                ValidateOverlayText(title.Text, path + ".text", violations);
                ValidateTitleParity(title, path, violations);
                if (title.Template is not null && !TitleTemplates.Contains(title.Template))
                {
                    violations.Add((path + ".template", $"template '{title.Template}' is not in the title-template catalogue"));
                }

                if (title.Position is not null && !TextPositions.Contains(title.Position))
                {
                    violations.Add((path + ".position", $"position '{title.Position}' is not on the text-position pad"));
                }

                if (title.Transform is { } titleTransform)
                {
                    ValidateClipTransform(titleTransform, path + ".transform", violations);
                }
                break;

            case Caption caption:
                ValidateOverlayText(caption.Text, path + ".text", violations);
                if (caption.Look is not null && !CaptionLooks.Contains(caption.Look))
                {
                    violations.Add((path + ".look", $"look '{caption.Look}' is not in the caption-look catalogue"));
                }

                if (caption.Position is not null && !TextPositions.Contains(caption.Position))
                {
                    violations.Add((path + ".position", $"position '{caption.Position}' is not on the text-position pad"));
                }

                if (caption.Font is not null && !CaptionFonts.Contains(caption.Font))
                {
                    violations.Add((path + ".font", $"font '{caption.Font}' is not in the caption-font catalogue"));
                }

                if (caption.HighlightColor is not null && !CaptionColorWord.IsMatch(caption.HighlightColor))
                {
                    violations.Add((path + ".highlightColor", $"highlight colour '{caption.HighlightColor}' is not a caption colour word"));
                }
                break;

            default:
                break;
        }
    }

    /// <summary>
    /// P8: a multicam clip's angles (1..<see cref="MaxMulticamAngles"/>, unique ids, each source
    /// owned by the project), its active angle, its cuts (strictly increasing, strictly inside the
    /// span, naming known angles) and its gain.
    /// </summary>
    private static void ValidateMulticam(MulticamClip multicam, string path, EditTimelineValidationContext context, List<(string Path, string Message)> violations)
    {
        if (multicam.SourceIn < 0)
        {
            violations.Add((path + ".sourceIn", $"sourceIn must be >= 0, found {multicam.SourceIn}"));
        }

        ValidateMulticamStructure(multicam, path, violations);

        if (multicam.Angles is { } assetAngles)
        {
            for (int a = 0; a < assetAngles.Count; a++)
            {
                MulticamAngle? angle = assetAngles[a];
                if (angle is null) continue;
                string anglePath = $"{path}.angles[{a}]";
                ValidateAssetRef(angle.AssetRef, anglePath + ".assetRef", context, violations);
                if (angle.InputProfile is { } angleProfile && !CameraProfiles.IsKnown(angleProfile))
                {
                    violations.Add((anglePath + ".inputProfile", $"inputProfile '{angleProfile}' is not in the camera-profile catalogue"));
                }
            }
        }

        ValidateKeyframedDouble(multicam.GainDb, path + ".gainDb", -60, 20, violations);
    }

    /// <summary>
    /// A multicam clip's structural shape (angles, active angle, cuts and sound source), shared by
    /// the full validator and the post-op structural check so an op can never strand a cut outside a
    /// trimmed span. Asset ownership and the camera profile are checked separately, with context.
    /// </summary>
    private static void ValidateMulticamStructure(MulticamClip multicam, string path, List<(string Path, string Message)> violations)
    {
        HashSet<Guid> angleIds = [];
        if (multicam.Angles is not { Count: > 0 } angles)
        {
            violations.Add((path + ".angles", "a multicam clip needs at least one angle"));
        }
        else
        {
            if (angles.Count > MaxMulticamAngles)
            {
                violations.Add((path + ".angles", $"at most {MaxMulticamAngles} angles, found {angles.Count}"));
            }

            for (int a = 0; a < angles.Count; a++)
            {
                MulticamAngle? angle = angles[a];
                string anglePath = $"{path}.angles[{a}]";
                if (angle is null)
                {
                    violations.Add((anglePath, "angle must not be null"));
                    continue;
                }

                if (!angleIds.Add(angle.Id))
                {
                    violations.Add((anglePath + ".id", $"angle id {angle.Id} is duplicated"));
                }
            }

            if (!angleIds.Contains(multicam.ActiveAngleId))
            {
                violations.Add((path + ".activeAngleId", $"activeAngleId {multicam.ActiveAngleId} is not one of the clip's angles"));
            }
        }

        if (multicam.Cuts is { } cuts)
        {
            if (cuts.Count > MaxMulticamCuts)
            {
                violations.Add((path + ".cuts", $"at most {MaxMulticamCuts} cuts, found {cuts.Count}"));
            }

            long previous = long.MinValue;
            for (int c = 0; c < cuts.Count; c++)
            {
                MulticamCut? cut = cuts[c];
                string cutPath = $"{path}.cuts[{c}]";
                if (cut is null)
                {
                    violations.Add((cutPath, "cut must not be null"));
                    continue;
                }

                if (cut.AtFrame <= multicam.RecordIn || cut.AtFrame >= multicam.RecordOut)
                {
                    violations.Add((cutPath + ".atFrame", $"a cut must fall strictly inside the clip's span ({multicam.RecordIn}, {multicam.RecordOut}), found {cut.AtFrame}"));
                }

                if (cut.AtFrame <= previous)
                {
                    violations.Add((cutPath + ".atFrame", $"cuts must be in strictly increasing frame order, but {cut.AtFrame} follows {previous}"));
                }

                previous = cut.AtFrame;

                if (!angleIds.Contains(cut.AngleId))
                {
                    violations.Add((cutPath + ".angleId", $"angleId {cut.AngleId} is not one of the clip's angles"));
                }
            }
        }

        if (multicam.AudioSource is { } audioSource
            && audioSource != "program" && audioSource != "none"
            && !(Guid.TryParse(audioSource, out Guid sourceAngle) && angleIds.Contains(sourceAngle)))
        {
            violations.Add((path + ".audioSource", "the sound source must be the program, none, or one of this clip's own angles"));
        }
    }

    /// <summary>
    /// Validates one item's <see cref="Provenance"/>: its <see cref="Provenance.StepResultId"/>,
    /// when present, must resolve through <see cref="EditTimelineValidationContext.StepResultOwners"/>
    /// to the expected project — absent or foreign is a violation, exactly as for
    /// <c>AssetRefKind.StepResult</c>.
    /// </summary>
    /// <param name="provenance">The item's provenance, or <c>null</c> when it carries none.</param>
    /// <param name="path">
    /// The dotted locator of the whole provenance object (e.g. <c>tracks[0].items[2].provenance</c>);
    /// the reported path appends <c>.stepResultId</c>.
    /// </param>
    /// <param name="context">The caller-supplied ownership lookups.</param>
    /// <param name="violations">The accumulator.</param>
    /// <remarks>
    /// <para>
    /// <b>A null <see cref="Provenance"/> — or one with a null <see cref="Provenance.StepResultId"/>
    /// — is NOT a violation.</b> Provenance is optional metadata: a hand-authored clip, a
    /// <c>Transition</c> and a v1 seed item that had no recorded step result all legitimately carry
    /// none, and the only thing that would be gained by demanding one is rejecting valid documents.
    /// The rule bites ONLY once the document actually names a step result — at which point that
    /// name is a cross-project reference and gets the same treatment as an <see cref="AssetRef"/>.
    /// </para>
    /// <para>
    /// <b><see cref="Provenance.AgentDefinitionId"/> and <see cref="Provenance.ProviderId"/> are
    /// deliberately NOT validated here.</b> They name rows in GLOBAL, non-project-scoped catalogues
    /// — <c>agent_definitions</c> and <c>inference_providers</c> carry no <c>ProjectId</c> column at
    /// all — so there is no cross-tenant boundary to enforce on them: any project may legitimately
    /// name any agent or provider, and "does this id exist?" would be a referential-integrity check
    /// with nothing to protect rather than a security one. They are also write-only today: nothing
    /// on the server reads either field, so a stale or invented id cannot currently influence any
    /// decision. That is a property of the CURRENT consumers, not of the fields, so a future
    /// consumer that starts acting on <see cref="Provenance.AgentDefinitionId"/> or
    /// <see cref="Provenance.ProviderId"/> must resolve-and-check it at its own point of use
    /// (where it also gets to decide what "unknown" should mean) rather than assuming validation
    /// happened here. Same reasoning for <see cref="Provenance.OfferedId"/>, which is an opaque
    /// analysis-scoped token that is not a row id in any table.
    /// </para>
    /// </remarks>
    private static void ValidateProvenance(
        Provenance? provenance,
        string path,
        EditTimelineValidationContext context,
        List<(string Path, string Message)> violations)
    {
        if (provenance?.StepResultId is not { } id)
        {
            return;
        }

        string idPath = path + ".stepResultId";

        if (!context.StepResultOwners.TryGetValue(id, out Guid owner))
        {
            violations.Add((
                idPath,
                NotFoundInProject("stepResultId", id)));
            return;
        }

        if (owner != context.ExpectedProjectId)
        {
            violations.Add((
                idPath,
                NotFoundInProject("stepResultId", id)));
        }
    }

    private static void ValidateOverlayBox(OverlayBox box, string path, List<(string Path, string Message)> violations)
    {
        ValidateRange(box.X, 0, 1, path + ".x", violations);
        ValidateRange(box.Y, 0, 1, path + ".y", violations);
        if (!double.IsFinite(box.Width) || box.Width <= 0 || box.Width > 1) violations.Add((path + ".width", $"overlay box width must be in (0, 1], found {box.Width}"));
        if (!double.IsFinite(box.Height) || box.Height <= 0 || box.Height > 1) violations.Add((path + ".height", $"overlay box height must be in (0, 1], found {box.Height}"));
        if (double.IsFinite(box.X) && double.IsFinite(box.Width) && box.X + box.Width > 1 + 1e-9) violations.Add((path + ".width", "overlay box runs past the right edge of the canvas"));
        if (double.IsFinite(box.Y) && double.IsFinite(box.Height) && box.Y + box.Height > 1 + 1e-9) violations.Add((path + ".height", "overlay box runs past the bottom edge of the canvas"));
    }

    /// <summary>
    /// One sentence for both unknown and foreign-owned ids, so a 400 never confirms cross-tenant
    /// existence or names the owning project.
    /// </summary>
    private static string NotFoundInProject(string idName, Guid id) => $"{idName} {id}{NotFoundInProjectSuffix}";

    private const string NotFoundInProjectSuffix = " not found in this project";

    /// <summary>
    /// True when <paramref name="message"/> is the sentence for an id that does not resolve inside the
    /// project (deleted, pruned or foreign: deliberately one case). Callers that treat this differently
    /// from a structural violation ask here, never by matching the wording themselves.
    /// </summary>
    public static bool IsNotFoundInProject(string message) =>
        message.EndsWith(NotFoundInProjectSuffix, StringComparison.Ordinal);

    /// <summary>
    /// Checks that the ref is well-formed AND resolves to the expected project.
    /// </summary>
    /// <returns>
    /// True only when the ref resolved cleanly to
    /// <see cref="EditTimelineValidationContext.ExpectedProjectId"/>; false when it is null,
    /// internally inconsistent, unknown, or owned by somebody else (each of which is reported).
    /// </returns>
    private static bool ValidateAssetRef(
        AssetRef? assetRef,
        string path,
        EditTimelineValidationContext context,
        List<(string Path, string Message)> violations)
    {
        if (assetRef is null)
        {
            violations.Add((path, "assetRef must not be null"));
            return false;
        }

        return assetRef.Kind switch
        {
            AssetRefKind.ProjectFile => ValidateGuardedOwnership(
                assetRef.Kind,
                assetRef.ProjectFileId,
                contradictoryId: assetRef.StepResultId,
                path,
                requiredIdName: "projectFileId",
                contradictoryIdName: "stepResultId",
                owners: context.ProjectFileOwners,
                context,
                violations),

            AssetRefKind.StepResult => ValidateGuardedOwnership(
                assetRef.Kind,
                assetRef.StepResultId,
                contradictoryId: assetRef.ProjectFileId,
                path,
                requiredIdName: "stepResultId",
                contradictoryIdName: "projectFileId",
                owners: context.StepResultOwners,
                context,
                violations),

            _ => RejectUnknownKind(assetRef.Kind, path, violations),
        };
    }

    /// <summary>
    /// The shared shape of both <see cref="AssetRefKind"/> branches: the id the kind calls for must
    /// be present, the id the kind does NOT call for must be absent, and the present id must be
    /// known to the ownership map and owned by the expected project.
    /// </summary>
    private static bool ValidateGuardedOwnership(
        AssetRefKind kind,
        Guid? requiredId,
        Guid? contradictoryId,
        string path,
        string requiredIdName,
        string contradictoryIdName,
        IReadOnlyDictionary<Guid, Guid> owners,
        EditTimelineValidationContext context,
        List<(string Path, string Message)> violations)
    {
        if (requiredId is not { } id)
        {
            violations.Add((path, $"assetRef.kind is {kind} but {requiredIdName} is null"));
            return false;
        }

        if (contradictoryId is not null)
        {
            violations.Add((
                path,
                $"assetRef.kind is {kind} but {contradictoryIdName} is also set; exactly one id may be populated"));
            return false;
        }

        if (!owners.TryGetValue(id, out Guid owner))
        {
            violations.Add((
                path,
                NotFoundInProject(requiredIdName, id)));
            return false;
        }

        if (owner != context.ExpectedProjectId)
        {
            violations.Add((
                path,
                NotFoundInProject(requiredIdName, id)));
            return false;
        }

        return true;
    }

    /// <summary>
    /// Rejects an unsupported <see cref="AssetRefKind"/>. Unreachable for today's two-value enum,
    /// but a deserialized out-of-range integer would otherwise fall through as "valid".
    /// </summary>
    private static bool RejectUnknownKind(
        AssetRefKind kind,
        string path,
        List<(string Path, string Message)> violations)
    {
        violations.Add((path, $"assetRef.kind '{kind}' is not a supported asset reference kind"));
        return false;
    }

    /// <summary>
    /// Enforces <c>sourceIn + (recordOut - recordIn) &lt;= assetDurationFrames</c> for a
    /// <see cref="MediaClip"/>, but ONLY when the caller actually knows the asset's duration.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Only called once <see cref="ValidateAssetRef"/> has confirmed the ref is owned by the
    /// expected project — a foreign or unknown ref is already reported, and piling a second
    /// violation on top would bury the security-relevant one in noise.
    /// </para>
    /// <para>
    /// <b>An unknown duration is skipped, not rejected.</b> This check can only ever PROVE an
    /// overrun: if the caller has a duration and the clip runs past it, the document is provably
    /// wrong. If the caller has NO duration for the asset, nothing has been proven — the duration
    /// is merely "not yet known" (no caller in this phase can supply one: <c>ProjectFile</c> has
    /// no duration column and the <c>MediaDerivative</c> table has no writer yet), so the clip
    /// degrades to unvalidated instead of being rejected. Rejecting it would fail every real
    /// document, which is a far worse defect than an unchecked source extent. Once a later phase
    /// starts populating <see cref="EditTimelineValidationContext.AssetDurationFrames"/> the
    /// overrun check re-arms automatically, with no change here.
    /// </para>
    /// </remarks>
    /// <summary>
    /// T-023: the media clips (<c>tracks[i].items[j]</c> paths) whose source length is NOT known, so the
    /// overrun check could not run for them. Never a violation (fail open) but reported, so the editor can say
    /// "length not checked" instead of silently passing. Mirrors the TS <c>uncheckedMediaClips</c>.
    /// </summary>
    public static IReadOnlyList<string> UncheckedMediaClips(EditTimeline document, IReadOnlyDictionary<AssetRef, long> assetDurationFrames)
    {
        List<string> paths = [];
        for (int t = 0; t < document.Tracks.Count; t++)
        {
            IReadOnlyList<Item> items = document.Tracks[t].Items;
            for (int i = 0; i < items.Count; i++)
            {
                if (items[i] is MediaClip clip
                    && clip.RecordOut > clip.RecordIn
                    && clip.AssetRef is { } reference
                    && (reference.ProjectFileId is not null || reference.StepResultId is not null)
                    && !assetDurationFrames.ContainsKey(reference))
                {
                    paths.Add($"tracks[{t}].items[{i}]");
                }
            }
        }

        return paths;
    }

    private static void ValidateMediaClipSourceExtent(
        MediaClip clip,
        string path,
        EditTimelineValidationContext context,
        List<(string Path, string Message)> violations)
    {
        long extent = clip.RecordOut - clip.RecordIn;
        if (extent <= 0)
        {
            // recordOut <= recordIn is already reported once, on recordOut; the arithmetic below
            // would only produce a second, redundant message about the same defect.
            return;
        }

        if (!context.AssetDurationFrames.TryGetValue(clip.AssetRef, out long availableFrames))
        {
            // Unknown duration = unvalidated, NOT a violation. See the remarks above; the
            // ownership maps are the asymmetric opposite and stay strict.
            return;
        }

        // The source frames the clip consumes: its record extent times the playback rate (a 2x clip
        // reads twice as much source, a 0.5x clip half), one frame for a freeze. Rounded UP is the
        // wrong way for a refusal, so a hair over is allowed: only a provable overrun is refused.
        double rate = double.IsFinite(clip.PlaybackRate) && clip.PlaybackRate > 0 ? clip.PlaybackRate : 1.0;
        long consumed = clip.Hold ? 1 : (long)Math.Floor(extent * rate);
        long requiredFrames = clip.SourceIn + Math.Max(1, consumed);
        if (requiredFrames > availableFrames)
        {
            string wording = context.FramesPerSecond is { } fps && fps > 0
                ? $"it needs {FormatSeconds(requiredFrames / fps)} of the source but the source is only {FormatSeconds(availableFrames / fps)} long"
                : $"it needs {requiredFrames} frames of the source but the source has only {availableFrames}";
            violations.Add((
                path + ".sourceIn",
                $"The clip \"{clip.Name}\" runs past the end of its source: {wording}. Shorten the clip or move its start earlier."));
        }
    }

    private static string FormatSeconds(double seconds) =>
        seconds.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) + " s";

    /// <summary>The channels of a <see cref="ClipTransform"/> (a media clip's, or a title's).</summary>
    private static void ValidateClipTransform(ClipTransform t, string path, List<(string Path, string Message)> violations)
    {
        ValidateKeyframedDouble(t.PositionX, path + ".positionX", -2, 2, violations);
        ValidateKeyframedDouble(t.PositionY, path + ".positionY", -2, 2, violations);
        ValidateKeyframedDouble(t.Scale, path + ".scale", 0, 8, violations, exclusiveMin: true);
        ValidateKeyframedDouble(t.ScaleY, path + ".scaleY", 0, 8, violations, exclusiveMin: true);
        ValidateKeyframedDouble(t.Rotation, path + ".rotation", -360, 360, violations);
        ValidateKeyframedDouble(t.Opacity, path + ".opacity", 0, 1, violations);
    }

    /// <summary>
    /// P5: the clip-depth fields of a <see cref="MediaClip"/> — transform channels, crop, fades,
    /// reverse and hold. Every number that can reach a filtergraph is range-checked HERE, so the
    /// renderer's builders only ever format values the validator already admitted.
    /// </summary>
    private static void ValidateMediaClipDepth(MediaClip media, string path, List<(string Path, string Message)> violations)
    {
        ValidateKeyframedDouble(media.GainDb, path + ".gainDb", -60, 20, violations);

        if (media.Transform is { } t)
        {
            ValidateClipTransform(t, path + ".transform", violations);
        }

        if (media.SourceRotation is { } sourceRotation && sourceRotation is not (0 or 90 or 180 or 270))
        {
            violations.Add((path + ".sourceRotation", $"sourceRotation must be 0, 90, 180 or 270 degrees clockwise, found {sourceRotation}"));
        }

        if (media.Crop is { } c)
        {
            foreach ((string name, double value) in new[] { ("left", c.Left), ("top", c.Top), ("right", c.Right), ("bottom", c.Bottom) })
            {
                if (!double.IsFinite(value) || value < 0 || value >= 1)
                {
                    violations.Add((path + ".crop." + name, $"crop {name} must be a fraction in [0, 1), found {value}"));
                }
            }

            if (c.Left + c.Right >= 1 || c.Top + c.Bottom >= 1)
            {
                violations.Add((path + ".crop", "crop must leave some picture: left+right and top+bottom must each stay below 1"));
            }
        }

        long duration = media.RecordOut - media.RecordIn;
        if (media.FadeInFrames < 0)
        {
            violations.Add((path + ".fadeInFrames", "fadeInFrames must not be negative"));
        }

        if (media.FadeOutFrames < 0)
        {
            violations.Add((path + ".fadeOutFrames", "fadeOutFrames must not be negative"));
        }

        if (media.FadeInFrames >= 0 && media.FadeOutFrames >= 0 && media.FadeInFrames + media.FadeOutFrames > duration)
        {
            violations.Add((path + ".fadeInFrames", $"the fades ({media.FadeInFrames} + {media.FadeOutFrames} frames) are longer than the clip ({duration} frames)"));
        }

        if (media.Reverse && media.Hold)
        {
            violations.Add((path + ".reverse", "a clip cannot be both reversed and held"));
        }

        if (media.Reverse && duration > MaxReverseFrames)
        {
            violations.Add((path + ".reverse", $"a reversed clip may span at most {MaxReverseFrames} frames, found {duration}"));
        }
    }

    private static readonly System.Text.RegularExpressions.Regex SegmentationTrackIdPattern = new(@"^g[0-9]{1,6}\z", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>
    /// The segmentation variant of a clip mask: 1..8 distinct <c>g{n}</c> track ids, <c>featherPx</c> in [0, 64],
    /// and every id present in the same-project VideoAnalyze result named by <c>analysisStepResultId</c>.
    /// A foreign/missing result and an unknown track share one message (no cross-project existence oracle).
    /// </summary>
    private static void ValidateSegmentationMask(MediaClip clip, ShapeMask mask, string path, EditTimelineValidationContext context, List<(string Path, string Message)> violations)
    {
        if (!double.IsFinite(mask.FeatherPx) || mask.FeatherPx < 0 || mask.FeatherPx > 64)
        {
            violations.Add((path + ".featherPx", $"mask featherPx must be in [0, 64], found {mask.FeatherPx}"));
        }

        IReadOnlyList<string> trackIds = mask.TrackIds ?? [];
        if (trackIds.Count < 1 || trackIds.Count > MaxSegmentationTracksPerMask)
        {
            violations.Add((path + ".trackIds", $"a segmentation mask needs 1 to {MaxSegmentationTracksPerMask} trackIds, found {trackIds.Count}"));
        }

        if (trackIds.Any(id => id is null || !SegmentationTrackIdPattern.IsMatch(id)) || trackIds.Distinct(StringComparer.Ordinal).Count() != trackIds.Count)
        {
            violations.Add((path + ".trackIds", "segmentation trackIds must be distinct ids of the form g{n}"));
            return;
        }

        IReadOnlySet<string>? known = null;
        bool resolved = mask.AnalysisStepResultId is { } stepResultId
            && context.SegmentationTrackIds is { } lookup
            && lookup.TryGetValue(stepResultId, out known);
        if (!resolved || known is null || trackIds.Any(id => !known.Contains(id)))
        {
            violations.Add((path + ".analysisStepResultId", "the segmentation mask does not name a video analysis of this project with all of its tracks"));
            return;
        }

        // The same binding rule the render applies: right source, whole source, covering the clip's range.
        if (context.SegmentationTrackFacts is { } factsByResult && mask.AnalysisStepResultId is { } resultId
            && factsByResult.TryGetValue(resultId, out IReadOnlyDictionary<string, SegmentationTrackFacts>? trackFacts))
        {
            foreach (string id in trackIds)
            {
                if (trackFacts.TryGetValue(id, out SegmentationTrackFacts? f) && SegmentationMaskBinding.Check(clip, context.FramesPerSecond, f) is { } refusal)
                {
                    violations.Add((path + ".trackIds", "the segmentation mask does not fit this clip: " + refusal));
                    return;
                }
            }
        }
    }

    /// <summary>the whips of a clip — at most one per side, whole frames within a short window, a signed slide offset of a fraction of the canvas, a horizontal blur, and the compile's linear easing.</summary>
    private static void ValidateWhips(IReadOnlyList<ClipWhip>? whips, string path, List<(string Path, string Message)> violations)
    {
        if (whips is null) return;
        if (whips.Count > 2)
        {
            violations.Add((path, $"at most 2 whips may be applied (one per side), found {whips.Count}"));
        }

        HashSet<string> seenSides = new(StringComparer.Ordinal);
        for (int i = 0; i < whips.Count; i++)
        {
            ClipWhip? whip = whips[i];
            if (whip is null)
            {
                violations.Add(($"{path}[{i}]", "whip must not be null"));
                continue;
            }

            if (!seenSides.Add(whip.Side))
            {
                violations.Add((path, "a clip may carry at most one whip per side"));
            }

            if (whip.Side is not (ClipWhip.SideIn or ClipWhip.SideOut))
            {
                violations.Add(($"{path}[{i}].side", $"whip side '{whip.Side}' must be in or out"));
            }

            if (whip.Frames < 1 || whip.Frames > MaxWhipFrames)
            {
                violations.Add(($"{path}[{i}].frames", $"whip frames must be in [1, {MaxWhipFrames}], found {whip.Frames}"));
            }

            if (!double.IsFinite(whip.FromOffset) || whip.FromOffset < -MaxWhipOffset || whip.FromOffset > MaxWhipOffset
                || !double.IsFinite(whip.ToOffset) || whip.ToOffset < -MaxWhipOffset || whip.ToOffset > MaxWhipOffset)
            {
                violations.Add(($"{path}[{i}].fromOffset", $"whip offsets must be finite and within ±{MaxWhipOffset}, found {whip.FromOffset} and {whip.ToOffset}"));
            }

            if (!double.IsFinite(whip.BlurSigma) || whip.BlurSigma < 0 || whip.BlurSigma > MaxWhipBlurSigma)
            {
                violations.Add(($"{path}[{i}].blurSigma", $"whip blurSigma must be in [0, {MaxWhipBlurSigma}], found {whip.BlurSigma}"));
            }

            if (whip.Easing != ClipWhip.EasingLinear)
            {
                violations.Add(($"{path}[{i}].easing", $"whip easing '{whip.Easing}' must be linear"));
            }
        }
    }

    /// <summary>P7: the picture fields of a <see cref="MediaClip"/> — grade, mask, keyer, effects, reframe, retime quality, corner pin.</summary>
    private static void ValidateMediaClipPicture(MediaClip media, string path, EditTimelineValidationContext context, List<(string Path, string Message)> violations)
    {
        ValidateGrade(media.Grade, path + ".grade", context, violations);
        ValidateEffects(media.Effects, path + ".effects", violations);
        ValidateWhips(media.Whips, path + ".whips", violations);
        ValidateRegionEffects(media, path + ".regionEffects", context, violations);
        ValidateReframeZoompan(media, path + ".reframeZoompan", violations);
        ValidateKeyer(media.Keyer, path + ".keyer", violations);

        if (media.Mask is { } segmentation && segmentation.IsSegmentationMask())
        {
            ValidateSegmentationMask(media, segmentation, path + ".mask", context, violations);
            if (media.Stabilize)
            {
                violations.Add((path + ".stabilize", "a clip cannot be stabilised and carry a segmentation mask"));
            }
        }
        else if (media.Mask is { } mask)
        {
            if (!MaskKinds.Contains(mask.Kind ?? string.Empty))
            {
                violations.Add((path + ".mask.kind", $"mask kind '{mask.Kind}' must be rect or ellipse"));
            }

            foreach ((string name, double value) in new[] { ("x", mask.X), ("y", mask.Y), ("w", mask.W), ("h", mask.H) })
            {
                if (!double.IsFinite(value) || value < 0 || value > 1)
                {
                    violations.Add((path + ".mask." + name, $"mask {name} must be a fraction in [0, 1], found {value}"));
                }
            }

            if (!double.IsFinite(mask.Feather) || mask.Feather < 0 || mask.Feather > 0.5)
            {
                violations.Add((path + ".mask.feather", $"mask feather must be in [0, 0.5], found {mask.Feather}"));
            }
        }

        if (media.Reframe is { } reframe)
        {
            foreach ((string name, double value) in new[] { ("x", reframe.X), ("y", reframe.Y) })
            {
                if (!double.IsFinite(value) || value < 0 || value > 1)
                {
                    violations.Add((path + ".reframe." + name, $"reframe {name} must be a fraction in [0, 1], found {value}"));
                }
            }
        }

        if (media.BlendMode is not null && !BlendModes.IsKnown(media.BlendMode))
        {
            violations.Add((path + ".blendMode", $"blendMode '{media.BlendMode}' is not one of {string.Join(", ", BlendModes.Words)}"));
        }

        if (media.RetimeQuality is not null && !RetimeQualities.Contains(media.RetimeQuality))
        {
            violations.Add((path + ".retimeQuality", $"retimeQuality '{media.RetimeQuality}' must be frame or opticalFlow"));
        }

        if (media.CornerPin is { } pin)
        {
            foreach ((string name, QuadPoint? point) in new[] { ("topLeft", pin.TopLeft), ("topRight", pin.TopRight), ("bottomRight", pin.BottomRight), ("bottomLeft", pin.BottomLeft) })
            {
                if (point is null || !double.IsFinite(point.X) || !double.IsFinite(point.Y) || point.X < -1 || point.X > 2 || point.Y < -1 || point.Y > 2)
                {
                    violations.Add((path + ".cornerPin." + name, "corner pin corners must be finite canvas fractions in [-1, 2]"));
                }
            }
        }
    }

    /// <summary>P7: a grade stack — node count, node ids, primaries ranges, curves, LUT ownership and intensity.</summary>
    private static void ValidateGrade(GradeStack? stack, string path, EditTimelineValidationContext context, List<(string Path, string Message)> violations)
    {
        if (stack?.Nodes is not { } nodes)
        {
            return;
        }

        if (nodes.Count > MaxGradeNodes)
        {
            violations.Add((path + ".nodes", $"a grade may carry at most {MaxGradeNodes} corrections, found {nodes.Count}"));
        }

        HashSet<Guid> ids = [];
        for (int i = 0; i < nodes.Count; i++)
        {
            GradeNode? node = nodes[i];
            string nodePath = $"{path}.nodes[{i}]";
            if (node is null)
            {
                violations.Add((nodePath, "grade node must not be null"));
                continue;
            }

            if (!ids.Add(node.Id))
            {
                violations.Add((nodePath + ".id", $"grade node id {node.Id} is duplicated"));
            }

            if (node.Primaries is { } p)
            {
                ValidateWheel(p.Lift, nodePath + ".primaries.lift", violations);
                ValidateWheel(p.Gamma, nodePath + ".primaries.gamma", violations);
                ValidateWheel(p.Gain, nodePath + ".primaries.gain", violations);
                ValidateWheel(p.Offset, nodePath + ".primaries.offset", violations);
                ValidateRange(p.Contrast, 0.25, 3, nodePath + ".primaries.contrast", violations);
                ValidateRange(p.Pivot, 0, 1, nodePath + ".primaries.pivot", violations);
                ValidateRange(p.Saturation, 0, 3, nodePath + ".primaries.saturation", violations);
                ValidateRange(p.Hue, -180, 180, nodePath + ".primaries.hue", violations);
                ValidateRange(p.Temperature, -1, 1, nodePath + ".primaries.temperature", violations);
                ValidateRange(p.Tint, -1, 1, nodePath + ".primaries.tint", violations);
                ValidateRange(p.Exposure, -4, 4, nodePath + ".primaries.exposure", violations);
            }

            if (node.Curves is { } c)
            {
                ValidateCurve(c.Y, nodePath + ".curves.y", violations);
                ValidateCurve(c.R, nodePath + ".curves.r", violations);
                ValidateCurve(c.G, nodePath + ".curves.g", violations);
                ValidateCurve(c.B, nodePath + ".curves.b", violations);
            }

            if (node.Lut is { } lut)
            {
                ValidateAssetRef(lut.File, nodePath + ".lut.file", context, violations);
                ValidateRange(lut.Intensity, 0, 1, nodePath + ".lut.intensity", violations);
            }

            if (node.Qualifier is { } q)
            {
                // P9: an HSL qualifier — hue centre [0, 360), half-width (0, 180] degrees, bands in [0, 1].
                if (!double.IsFinite(q.HueCenter) || q.HueCenter < 0 || q.HueCenter >= 360)
                {
                    violations.Add((nodePath + ".qualifier.hueCenter", $"hueCenter must be in [0, 360), found {q.HueCenter}"));
                }

                if (!double.IsFinite(q.HueWidth) || q.HueWidth <= 0 || q.HueWidth > 180)
                {
                    violations.Add((nodePath + ".qualifier.hueWidth", $"hueWidth must be in (0, 180], found {q.HueWidth}"));
                }

                ValidateRange(q.SatMin, 0, 1, nodePath + ".qualifier.satMin", violations);
                ValidateRange(q.SatMax, 0, 1, nodePath + ".qualifier.satMax", violations);
                ValidateRange(q.LumMin, 0, 1, nodePath + ".qualifier.lumMin", violations);
                ValidateRange(q.LumMax, 0, 1, nodePath + ".qualifier.lumMax", violations);
                ValidateRange(q.Softness, 0, 0.5, nodePath + ".qualifier.softness", violations);
                if (q.SatMin > q.SatMax) violations.Add((nodePath + ".qualifier.satMin", "satMin must not exceed satMax"));
                if (q.LumMin > q.LumMax) violations.Add((nodePath + ".qualifier.lumMin", "lumMin must not exceed lumMax"));
            }

            if (node.Window is { } window)
            {
                // P9: a (tracked) power window — the P7 mask rules, plus keyframed offsets in [-1, 1].
                ShapeMask? shape = window.Shape;
                if (shape is null)
                {
                    violations.Add((nodePath + ".window.shape", "a window needs a shape"));
                }
                else
                {
                    if (!MaskKinds.Contains(shape.Kind ?? string.Empty))
                    {
                        violations.Add((nodePath + ".window.shape.kind", $"window kind '{shape.Kind}' must be rect or ellipse"));
                    }

                    ValidateRange(shape.X, 0, 1, nodePath + ".window.shape.x", violations);
                    ValidateRange(shape.Y, 0, 1, nodePath + ".window.shape.y", violations);
                    ValidateRange(shape.W, 0, 1, nodePath + ".window.shape.w", violations);
                    ValidateRange(shape.H, 0, 1, nodePath + ".window.shape.h", violations);
                    ValidateRange(shape.Feather, 0, 0.5, nodePath + ".window.shape.feather", violations);
                }

                ValidateKeyframedDouble(window.OffsetX, nodePath + ".window.offsetX", -1, 1, violations);
                ValidateKeyframedDouble(window.OffsetY, nodePath + ".window.offsetY", -1, 1, violations);
            }
        }
    }

    private static void ValidateWheel(GradeWheel? wheel, string path, List<(string Path, string Message)> violations)
    {
        if (wheel is null) return;
        ValidateRange(wheel.R, -1, 1, path + ".r", violations);
        ValidateRange(wheel.G, -1, 1, path + ".g", violations);
        ValidateRange(wheel.B, -1, 1, path + ".b", violations);
        ValidateRange(wheel.Master, -1, 1, path + ".master", violations);
    }

    private static void ValidateCurve(IReadOnlyList<CurvePoint>? points, string path, List<(string Path, string Message)> violations)
    {
        if (points is null) return;
        if (points.Count > MaxCurvePoints)
        {
            violations.Add((path, $"a curve may carry at most {MaxCurvePoints} points, found {points.Count}"));
        }

        for (int i = 0; i < points.Count; i++)
        {
            CurvePoint? point = points[i];
            if (point is null || !double.IsFinite(point.X) || !double.IsFinite(point.Y) || point.X < 0 || point.X > 1 || point.Y < 0 || point.Y > 1)
            {
                violations.Add(($"{path}[{i}]", "curve points must have both coordinates in [0, 1]"));
                continue;
            }

            if (i > 0 && points[i - 1] is { } previous && point.X <= previous.X)
            {
                violations.Add(($"{path}[{i}].x", $"curve points must be strictly increasing by x; {point.X} does not follow {previous.X}"));
            }
        }
    }

    private static void ValidateEffects(IReadOnlyList<ClipEffect>? effects, string path, List<(string Path, string Message)> violations)
    {
        if (effects is null) return;
        if (effects.Count > MaxEffects)
        {
            violations.Add((path, $"at most {MaxEffects} effects may be applied, found {effects.Count}"));
        }

        for (int i = 0; i < effects.Count; i++)
        {
            ClipEffect? effect = effects[i];
            if (effect is null)
            {
                violations.Add(($"{path}[{i}]", "effect must not be null"));
                continue;
            }

            if (effect.Type is null || !EffectTypes.Contains(effect.Type))
            {
                violations.Add(($"{path}[{i}].type", $"effect '{effect.Type}' is not in the effects catalogue"));
            }

            ValidateRange(effect.Amount, 0, string.Equals(effect.Type, "blur", StringComparison.Ordinal) ? MaxBlurAmount : 1, $"{path}[{i}].amount", violations);
        }
    }

    /// <summary>A carried compile reframe — its window and key times finite, ordered, zoom 1..8, centre 0..1, and no crop, border or source rotation it cannot compose with.</summary>
    private static void ValidateReframeZoompan(MediaClip media, string path, List<(string Path, string Message)> violations)
    {
        if (media.ReframeZoompan is not { } track) return;
        if (media.Crop is not null || media.Border is not null || (media.SourceRotation is { } rotation && rotation != 0))
        {
            violations.Add((path, "a carried reframe cannot be combined with a crop, a border or a source rotation"));
            return;
        }

        if (!double.IsFinite(track.StartSec) || track.StartSec < 0 || !double.IsFinite(track.EndSec) || track.EndSec <= track.StartSec)
        {
            violations.Add((path, "the reframe window must be finite, start at or after 0 and end after it starts"));
            return;
        }

        if (track.Keys is not { Count: >= 2 })
        {
            violations.Add((path + ".keys", "a carried reframe needs at least two keys"));
            return;
        }

        if (track.Keys.Count > VideoReframe.MaxKeyframes)
        {
            violations.Add((path + ".keys", $"at most {VideoReframe.MaxKeyframes} keys"));
            return;
        }

        double previous = double.NegativeInfinity;
        for (int i = 0; i < track.Keys.Count; i++)
        {
            ReframeZoompanKey key = track.Keys[i];
            if (key is null || !double.IsFinite(key.AtSec) || key.AtSec < 0 || key.AtSec <= previous)
            {
                violations.Add((path + $".keys[{i}].atSec", "key times must be non-negative and strictly increasing"));
                return;
            }

            previous = key.AtSec;
            if (key.AtSec > track.EndSec - track.StartSec + 1e-9)
            {
                violations.Add((path + $".keys[{i}].atSec", "a key must lie inside the reframe window"));
                return;
            }

            if (!double.IsFinite(key.Zoom) || key.Zoom < VideoReframe.MinZoom || key.Zoom > VideoReframe.MaxZoom)
            {
                violations.Add((path + $".keys[{i}].zoom", $"zoom must be {VideoReframe.MinZoom} to {VideoReframe.MaxZoom}"));
                return;
            }

            if (!double.IsFinite(key.CenterX) || !double.IsFinite(key.CenterY) || key.CenterX < 0 || key.CenterX > 1 || key.CenterY < 0 || key.CenterY > 1)
            {
                violations.Add((path + $".keys[{i}].centerX", "a key's centre must be 0..1 on both axes"));
                return;
            }

            if (!Enum.TryParse(key.Easing, ignoreCase: true, out ReframeEasing easing) || !Enum.IsDefined(easing) || int.TryParse(key.Easing, out _))
            {
                violations.Add((path + $".keys[{i}].easing", "the easing is not a known easing"));
                return;
            }
        }
    }

    private static void ValidateRegionEffects(MediaClip media, string path, EditTimelineValidationContext context, List<(string Path, string Message)> violations)
    {
        if (media.RegionEffects is not { } effects) return;
        if (effects.Count > MaxRegionEffects)
        {
            violations.Add((path, $"at most {MaxRegionEffects} region effects may be applied, found {effects.Count}"));
        }

        for (int i = 0; i < effects.Count; i++)
        {
            RegionClipEffect? effect = effects[i];
            if (effect is null)
            {
                violations.Add(($"{path}[{i}]", "region effect must not be null"));
                continue;
            }

            if (effect.Effect is null || !RegionEffectWords.Contains(effect.Effect))
            {
                violations.Add(($"{path}[{i}].effect", $"region effect '{effect.Effect}' must be one of blur, pixelate, highlight, spotlight, colorpop, outline, flash, glow"));
            }

            if (effect.FromId is not null && !IsSafeId(effect.FromId))
            {
                violations.Add(($"{path}[{i}].fromId", "fromId must be 1-64 letters, digits, '-' or '_'"));
            }

            if (effect.ToId is not null && !IsSafeId(effect.ToId))
            {
                violations.Add(($"{path}[{i}].toId", "toId must be 1-64 letters, digits, '-' or '_'"));
            }

            ValidateRange(effect.Strength, 0, ReelBolt.Shared.Workflows.RegionEffectRules.MaxStrength, $"{path}[{i}].strength", violations);
            ValidateRange(effect.Opacity, 0, 1, $"{path}[{i}].opacity", violations);

            if (effect.Mask is null || !effect.Mask.IsSegmentationMask())
            {
                violations.Add(($"{path}[{i}].mask", "a region effect needs a segmentation mask"));
            }
            else
            {
                ValidateSegmentationMask(media, effect.Mask, $"{path}[{i}].mask", context, violations);
            }
        }

        if (effects.Count > 0 && media.Stabilize)
        {
            violations.Add((path.Replace(".regionEffects", ".stabilize", StringComparison.Ordinal), "a clip cannot be stabilised and carry region effects"));
        }
    }

    private static void ValidateKeyer(ChromaKeyer? keyer, string path, List<(string Path, string Message)> violations)
    {
        if (keyer is null) return;
        if (keyer.Color is null || !IsHexColor(keyer.Color))
        {
            violations.Add((path + ".color", "key colour must be a #RRGGBB string"));
        }

        if (!double.IsFinite(keyer.Similarity) || keyer.Similarity <= 0 || keyer.Similarity > 1)
        {
            violations.Add((path + ".similarity", $"similarity must be in (0, 1], found {keyer.Similarity}"));
        }

        ValidateRange(keyer.Blend, 0, 1, path + ".blend", violations);
        ValidateRange(keyer.Spill, 0, 1, path + ".spill", violations);
        if (keyer.PlateDominance is int dominance && dominance is < 0 or > MaxPlateDominance)
        {
            violations.Add((path + ".plateDominance", $"plate dominance must be in [0, {MaxPlateDominance}], found {dominance}"));
        }
    }

    private const int MaxPlateDominance = 255;

    private static void ValidateRange(double value, double min, double max, string path, List<(string Path, string Message)> violations)
    {
        if (!double.IsFinite(value) || value < min || value > max)
        {
            violations.Add((path, $"{path[(path.LastIndexOf('.') + 1)..]} must be in [{min}, {max}], found {value}"));
        }
    }

    /// <summary>P7: colour groups — count, unique ids, each clip in one group only (a member that no longer exists is tolerated), the group grade.</summary>
    private static void ValidateColorGroups(EditTimeline document, EditTimelineValidationContext context, List<(string Path, string Message)> violations)
    {
        if (document.ColorGroups is not { } groups) return;
        if (groups.Count > MaxColorGroups)
        {
            violations.Add(("colorGroups", $"a timeline may carry at most {MaxColorGroups} colour groups, found {groups.Count}"));
        }

        HashSet<Guid> groupIds = [];
        HashSet<Guid> seenMembers = [];
        for (int i = 0; i < groups.Count; i++)
        {
            ColorGroup? group = groups[i];
            string path = $"colorGroups[{i}]";
            if (group is null)
            {
                violations.Add((path, "colour group must not be null"));
                continue;
            }

            if (!groupIds.Add(group.Id))
            {
                violations.Add((path + ".id", $"colour group id {group.Id} is duplicated"));
            }

            if (string.IsNullOrWhiteSpace(group.Name))
            {
                violations.Add((path + ".name", "colour group name must not be empty"));
            }

            if (group.ClipIds is { } members)
            {
                for (int m = 0; m < members.Count; m++)
                {
                    // A member that no longer names a media clip is tolerated (the clip was removed
                    // after it was grouped) and inert — the same rule the TS engine applies, so a
                    // document the client holds valid is never refused here for that reason alone.
                    if (!seenMembers.Add(members[m]))
                    {
                        violations.Add(($"{path}.clipIds[{m}]", $"clip {members[m]} is in more than one colour group"));
                    }
                }
            }

            ValidateGrade(group.Grade, path + ".grade", context, violations);
        }
    }

    /// <summary>P5: the audio fields of a <see cref="Track"/> — fader, pan and EQ; P8 adds dynamics, denoise and leveler.</summary>
    private static void ValidateTrackAudio(Track track, string trackPath, List<(string Path, string Message)> violations) =>
        ValidateAudioChannel(track.GainDb, track.Pan, track.Eq, track.Dynamics, track.Denoise, track.Leveler, trackPath, violations);

    /// <summary>P8: the processing a track or a bus carries — one definition for both.</summary>
    private static void ValidateAudioChannel(
        Keyframed<double>? gainDb,
        double pan,
        TrackEq? eq,
        AudioDynamics? dynamics,
        AudioDenoise? denoise,
        AudioLeveler? leveler,
        string trackPath,
        List<(string Path, string Message)> violations)
    {
        ValidateKeyframedDouble(gainDb, trackPath + ".gainDb", -60, 20, violations);

        if (!double.IsFinite(pan) || pan < -1 || pan > 1)
        {
            violations.Add((trackPath + ".pan", $"pan must be in [-1, 1], found {pan}"));
        }

        if (dynamics is { } dyn)
        {
            if (dyn.Compressor is { } comp)
            {
                ValidateRange(comp.ThresholdDb, -60, 0, trackPath + ".dynamics.compressor.thresholdDb", violations);
                ValidateRange(comp.Ratio, 1, 20, trackPath + ".dynamics.compressor.ratio", violations);
                ValidateRange(comp.AttackMs, 1, 2000, trackPath + ".dynamics.compressor.attackMs", violations);
                ValidateRange(comp.ReleaseMs, 1, 2000, trackPath + ".dynamics.compressor.releaseMs", violations);
                ValidateRange(comp.MakeupDb, 0, 24, trackPath + ".dynamics.compressor.makeupDb", violations);
            }

            if (dyn.Limiter is { } lim)
            {
                ValidateRange(lim.CeilingDb, -24, 0, trackPath + ".dynamics.limiter.ceilingDb", violations);
            }

            if (dyn.Gate is { } gate)
            {
                ValidateRange(gate.ThresholdDb, -90, 0, trackPath + ".dynamics.gate.thresholdDb", violations);
                ValidateRange(gate.Ratio, 1, 20, trackPath + ".dynamics.gate.ratio", violations);
                ValidateRange(gate.AttackMs, 1, 2000, trackPath + ".dynamics.gate.attackMs", violations);
                ValidateRange(gate.ReleaseMs, 1, 2000, trackPath + ".dynamics.gate.releaseMs", violations);
            }

            if (dyn.Deesser is { } de)
            {
                ValidateRange(de.Intensity, 0, 1, trackPath + ".dynamics.deesser.intensity", violations);
            }
        }

        if (denoise is { } dn)
        {
            if (dn.Kind is null || !DenoiseKinds.Contains(dn.Kind))
            {
                violations.Add((trackPath + ".denoise.kind", $"denoise kind '{dn.Kind}' is not in the denoiser catalogue"));
            }

            ValidateRange(dn.Strength, 0, 1, trackPath + ".denoise.strength", violations);
        }

        if (leveler is { } lv)
        {
            if (lv.Kind is null || !LevelerKinds.Contains(lv.Kind))
            {
                violations.Add((trackPath + ".leveler.kind", $"leveler kind '{lv.Kind}' is not in the leveler catalogue"));
            }

            ValidateRange(lv.TargetDb, -40, 0, trackPath + ".leveler.targetDb", violations);
        }

        if (eq is null)
        {
            return;
        }

        if (eq.LowCutHz is { } low && (!double.IsFinite(low) || low < 20 || low > 20000))
        {
            violations.Add((trackPath + ".eq.lowCutHz", $"lowCutHz must be in [20, 20000], found {low}"));
        }

        if (eq.HighCutHz is { } high && (!double.IsFinite(high) || high < 20 || high > 20000))
        {
            violations.Add((trackPath + ".eq.highCutHz", $"highCutHz must be in [20, 20000], found {high}"));
        }

        if (eq.LowCutHz is { } l2 && eq.HighCutHz is { } h2 && l2 >= h2)
        {
            violations.Add((trackPath + ".eq", "lowCutHz must be below highCutHz"));
        }

        if (eq.Bands is { } bands)
        {
            if (bands.Count > MaxEqBands)
            {
                violations.Add((trackPath + ".eq.bands", $"at most {MaxEqBands} EQ bands, found {bands.Count}"));
            }

            for (int i = 0; i < bands.Count; i++)
            {
                EqBand? band = bands[i];
                string bandPath = $"{trackPath}.eq.bands[{i}]";
                if (band is null)
                {
                    violations.Add((bandPath, "band must not be null"));
                    continue;
                }

                if (!double.IsFinite(band.FrequencyHz) || band.FrequencyHz < 20 || band.FrequencyHz > 20000)
                {
                    violations.Add((bandPath + ".frequencyHz", $"frequencyHz must be in [20, 20000], found {band.FrequencyHz}"));
                }

                if (!double.IsFinite(band.GainDb) || band.GainDb < -24 || band.GainDb > 24)
                {
                    violations.Add((bandPath + ".gainDb", $"gainDb must be in [-24, 24], found {band.GainDb}"));
                }

                if (!double.IsFinite(band.Q) || band.Q <= 0 || band.Q > 10)
                {
                    violations.Add((bandPath + ".q", $"q must be in (0, 10], found {band.Q}"));
                }
            }
        }
    }

    /// <summary>
    /// P5: a <see cref="Keyframed{T}"/> number whose static value and every key value must be
    /// finite and inside <paramref name="min"/>..<paramref name="max"/>, with at most
    /// <see cref="MaxKeyframes"/> keys in strictly increasing frame order.
    /// </summary>
    private static void ValidateKeyframedDouble(
        Keyframed<double>? keyframed,
        string path,
        double min,
        double max,
        List<(string Path, string Message)> violations,
        bool exclusiveMin = false,
        int maxKeys = MaxKeyframes)
    {
        if (keyframed is null)
        {
            return;
        }

        bool InRange(double v) => double.IsFinite(v) && (exclusiveMin ? v > min : v >= min) && v <= max;

        // A missing JSON `value` deserializes as 0. For a range that excludes 0 (scale), 0 therefore
        // reads as "no static value" — the identity — rather than as a violation.
        bool valueUnset = exclusiveMin && keyframed.Value == 0;
        if (!valueUnset && !InRange(keyframed.Value))
        {
            violations.Add((path + ".value", $"value must be in {(exclusiveMin ? "(" : "[")}{min}, {max}], found {keyframed.Value}"));
        }

        if (keyframed.Keys is not { } keys)
        {
            return;
        }

        if (keys.Count > maxKeys)
        {
            violations.Add((path + ".keys", $"a keyframed value must carry at most {maxKeys} keyframes, found {keys.Count}"));
        }

        for (int i = 0; i < keys.Count; i++)
        {
            Keyframe<double>? key = keys[i];
            if (key is null)
            {
                violations.Add(($"{path}.keys[{i}]", "keyframe must not be null"));
                continue;
            }

            if (!InRange(key.Value))
            {
                violations.Add(($"{path}.keys[{i}].value", $"keyframe value must be in {(exclusiveMin ? "(" : "[")}{min}, {max}], found {key.Value}"));
            }

            if (i > 0 && keys[i - 1] is { } previous && key.Frame <= previous.Frame)
            {
                violations.Add(($"{path}.keys[{i}].frame", $"keyframes must be strictly increasing by frame; {key.Frame} does not follow {previous.Frame}"));
            }
        }
    }

    /// <summary>C2: a plate's tracked quad: keys required (1..<see cref="MaxDenseKeyframes"/>), strictly increasing frames, every corner finite and in [-1, 2].</summary>
    private static void ValidatePlateQuad(Keyframed<QuadCorners>? quad, string path, List<(string Path, string Message)> violations)
    {
        if (quad?.Keys is not { Count: > 0 } keys)
        {
            violations.Add((path + ".keys", "a plate needs a tracked quad with at least one keyframe"));
            return;
        }

        if (keys.Count > MaxDenseKeyframes)
        {
            violations.Add((path + ".keys", $"a plate quad must carry at most {MaxDenseKeyframes} keyframes, found {keys.Count}"));
            return;
        }

        bool Bad(QuadPoint? p) => p is null || !double.IsFinite(p.X) || !double.IsFinite(p.Y) || p.X < -1 || p.X > 2 || p.Y < -1 || p.Y > 2;
        for (int i = 0; i < keys.Count; i++)
        {
            Keyframe<QuadCorners>? key = keys[i];
            if (key is not null && !Enum.IsDefined(key.Interp))
            {
                violations.Add(($"{path}.keys[{i}].interp", "unknown interpolation kind"));
            }

            if (key?.Value is null || Bad(key.Value.TopLeft) || Bad(key.Value.TopRight) || Bad(key.Value.BottomRight) || Bad(key.Value.BottomLeft))
            {
                violations.Add(($"{path}.keys[{i}].value", "quad corners must be finite and in [-1, 2]"));
            }

            if (i > 0 && keys[i - 1] is { } previous && key is not null && key.Frame <= previous.Frame)
            {
                violations.Add(($"{path}.keys[{i}].frame", $"keyframes must be strictly increasing by frame; {key.Frame} does not follow {previous.Frame}"));
            }
        }
    }

    /// <summary>The longest stored anchor id: a namespaced catalogue id is <c>kind:{16-hex}:{localId}</c>, a marker id <c>marker:{guid}</c>.</summary>
    private const int MaxAnchorIdLength = 96;

    /// <summary>
    /// C2: an anchor id is either an id word (1..64 characters of <c>[A-Za-z0-9_-]</c>) or a namespaced catalogue id:
    /// <c>marker:{guid}</c> or <c>kind:{mediaKey}:{localId}</c>, where the kind is in the catalogue, the media key is
    /// sixteen hex digits and the local id is an id word.
    /// </summary>
    private static bool IsAnchorId(string? id)
    {
        if (id is null || id.Length == 0 || id.Length > MaxAnchorIdLength)
            return false;
        if (IsSafeId(id))
            return true;

        string[] part = id.Split(':');
        if (part.Length == 2)
            return part[0] == TimelineAnchorKinds.Marker && Guid.TryParse(part[1], out _);
        return part.Length == 3
            && TimelineAnchorKinds.All.Contains(part[0]) && part[0] != TimelineAnchorKinds.Marker
            && part[1].Length == 16 && part[1].All(IsHex)
            && IsSafeId(part[2]);
    }

    private static bool IsHex(char c) => c is (>= '0' and <= '9') or (>= 'a' and <= 'f');

    /// <summary>C2: an id word: 1..64 characters of <c>[A-Za-z0-9_-]</c>, like a linkId.</summary>
    private static bool IsSafeId(string? id) =>
        id is { Length: > 0 and <= MaxLinkIdLength } && id.All(c => c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_' or '-');

    /// <summary>C2: free note text may not carry a NUL, CR, any other C0/C1 control character, a bidi override/isolate/mark, a zero-width or invisible format character or a Unicode tag character; LF and TAB are allowed.</summary>
    private static bool HasUnsafeText(string text) =>
        text.EnumerateRunes().Any(r => r.Value is (>= 0xE0000 and <= 0xE007F)) || text.Any(c => c is (>= '\u200B' and <= '\u200D') or (>= '\u2060' and <= '\u2064') or '\uFEFF' or '\u180E' or '\u00AD') ||
        text.Any(c => (char.IsControl(c) && c is not ('\n' or '\t')) || c is (>= '\u202A' and <= '\u202E') or (>= '\u2066' and <= '\u2069') or '\u200E' or '\u200F' or '\u061C');

    private static void ValidateIntent(ItemIntent? intent, string path, List<(string Path, string Message)> violations)
    {
        if (intent is null)
        {
            return;
        }

        if (intent.Kind is null || !IntentKinds.Contains(intent.Kind))
        {
            violations.Add((path + ".kind", $"intent kind '{intent.Kind}' is not in the intent catalogue"));
        }

        if (intent.AnchorId is not null && !IsAnchorId(intent.AnchorId))
        {
            violations.Add((path + ".anchorId", "anchorId must be an engine id (1-64 letters, digits, '-' or '_') or a namespaced catalogue id"));
        }

        if (intent.Text is { } intentText && (intentText.Length > MaxNoteLength || HasUnsafeText(intentText)))
        {
            violations.Add((path + ".text", $"intent text must be at most {MaxNoteLength} characters with no control or bidi characters"));
        }
    }

    private static string? PlaybackRateProblem(double playbackRate) =>
        !double.IsFinite(playbackRate) || playbackRate < MinPlaybackRate || playbackRate > MaxPlaybackRate
            ? $"playbackRate must be in [{MinPlaybackRate}, {MaxPlaybackRate}], found {playbackRate}"
            : null;

    private static void ValidateMediaClipParity(MediaClip media, string path, List<(string Path, string Message)> violations)
    {
        if (PlaybackRateProblem(media.PlaybackRate) is { } rateProblem)
        {
            violations.Add((path + ".playbackRate", rateProblem));
        }

        if (media.SpeedRamp is { } ramp)
        {
            if (!double.IsFinite(ramp.FromRate) || ramp.FromRate < 0.1 || ramp.FromRate > 16)
            {
                violations.Add((path + ".speedRamp.fromRate", $"fromRate must be in [0.1, 16], found {ramp.FromRate}"));
            }

            if (!double.IsFinite(ramp.ToRate) || ramp.ToRate < 0.1 || ramp.ToRate > 16)
            {
                violations.Add((path + ".speedRamp.toRate", $"toRate must be in [0.1, 16], found {ramp.ToRate}"));
            }

            if (ramp.Easing is null || !RampEasings.Contains(ramp.Easing))
            {
                violations.Add((path + ".speedRamp.easing", $"easing '{ramp.Easing}' is not in the ramp-easing catalogue"));
            }

            if (media.Hold)
            {
                violations.Add((path + ".speedRamp", "a held clip cannot carry a speed ramp"));
            }

            // playbackRate stays the figure the source-extent check and the flattener read, so it must be what the ramp averages to.
            if (ramp.FromRate is >= 0.1 and <= 16 && ramp.ToRate is >= 0.1 and <= 16 && ramp.Easing is not null && RampEasings.Contains(ramp.Easing))
            {
                double mean = RampAverageRate(ramp);
                if (!double.IsFinite(media.PlaybackRate) || Math.Abs(media.PlaybackRate - mean) > RampRateTolerance)
                {
                    violations.Add((path + ".playbackRate", $"playbackRate must equal the speed ramp's average rate {mean:0.###} (within {RampRateTolerance}), found {media.PlaybackRate}"));
                }
            }
        }

        if (media.Purpose is not null && !PurposeWords.Contains(media.Purpose))
        {
            violations.Add((path + ".purpose", $"purpose '{media.Purpose}' is not in the purpose catalogue"));
        }

        if (media.Overlay is { } overlay)
        {
            if (overlay.Form is null || !OverlayForms.Contains(overlay.Form))
            {
                violations.Add((path + ".overlay.form", $"overlay form '{overlay.Form}' is not in the overlay catalogue"));
            }

            if (overlay.Anchor is null || !TextPositions.Contains(overlay.Anchor))
            {
                violations.Add((path + ".overlay.anchor", $"anchor '{overlay.Anchor}' is not on the position pad"));
            }

            if (overlay.Audio is null || !OverlayAudioWords.Contains(overlay.Audio))
            {
                violations.Add((path + ".overlay.audio", $"overlay audio '{overlay.Audio}' is not in the overlay-audio catalogue"));
            }

            if (!double.IsFinite(overlay.Size) || overlay.Size <= 0 || overlay.Size > 1)
            {
                violations.Add((path + ".overlay.size", $"overlay size must be in (0, 1], found {overlay.Size}"));
            }

            ValidateRange(overlay.Opacity, 0, 1, path + ".overlay.opacity", violations);
            if (overlay.SafeMargin is { } safeMargin) ValidateRange(safeMargin, 0, 0.15, path + ".overlay.safeMargin", violations);
            if (overlay.Box is { } box) ValidateOverlayBox(box, path + ".overlay.box", violations);
        }

        if (media.Border is { } border)
        {
            ValidateRange(border.Width, 0, 0.1, path + ".border.width", violations);
            ValidateRange(border.Radius, 0, 0.5, path + ".border.radius", violations);
            if (border.Color is null || !IsHexColor(border.Color))
            {
                violations.Add((path + ".border.color", "border colour must be a #RRGGBB string"));
            }
        }
    }

    private static void ValidateTitleParity(TitleClip title, string path, List<(string Path, string Message)> violations)
    {
        if (title.Box is { } box)
        {
            ValidateRange(box.Opacity, 0, 1, path + ".box.opacity", violations);
            ValidateRange(box.Padding, 0, 0.2, path + ".box.padding", violations);
            if (box.Color is null || !IsHexColor(box.Color))
            {
                violations.Add((path + ".box.color", "box colour must be a #RRGGBB string"));
            }
        }

        if (title.SizePolicy is not null && !TitleSizePolicies.Contains(title.SizePolicy))
        {
            violations.Add((path + ".sizePolicy", $"sizePolicy '{title.SizePolicy}' is not in the size-policy catalogue"));
        }

        if (title.LegibilityFloor is { } floor)
        {
            ValidateRange(floor, 0, 0.2, path + ".legibilityFloor", violations);
        }

        // N2: the compile's drawn-graphic layout.
        if (title.Box is { WidthPct: { } widthPct } && widthPct is < 30 or > 100)
        {
            violations.Add((path + ".box.widthPct", "box widthPct must be between 30 and 100"));
        }

        if (title.Box is { HeightPct: { } heightPct } && heightPct is < 6 or > 40)
        {
            violations.Add((path + ".box.heightPct", "box heightPct must be between 6 and 40"));
        }

        if (title.Band is { } band)
        {
            ValidateRange(band.X, 0, 1, path + ".band.x", violations);
            ValidateRange(band.Y, 0, 1, path + ".band.y", violations);
            ValidateRange(band.W, 0.01, 1, path + ".band.w", violations);
            ValidateRange(band.H, 0.01, 1, path + ".band.h", violations);
            ValidateRange(band.TextHeight, 0.005, 0.5, path + ".band.textHeight", violations);
            if (double.IsFinite(band.X) && double.IsFinite(band.W) && band.X + band.W > 1 + 1e-9)
            {
                violations.Add((path + ".band.w", "the band must end inside the canvas (x + w <= 1)"));
            }

            if (double.IsFinite(band.Y) && double.IsFinite(band.H) && band.Y + band.H > 1 + 1e-9)
            {
                violations.Add((path + ".band.h", "the band must end inside the canvas (y + h <= 1)"));
            }

            if (band.Edge is null || !TitleBandEdges.Contains(band.Edge))
            {
                violations.Add((path + ".band.edge", $"band edge '{band.Edge}' is not top, center or bottom"));
            }

            if (title.Text is { Length: > MaxBandTextChars })
            {
                violations.Add((path + ".text", $"a band title's text is at most {MaxBandTextChars} characters"));
            }
            else if (OverlayTextSanitizer.Sanitize(title.Text, int.MaxValue).Length == 0)
            {
                violations.Add((path + ".text", "a band title's text must have something that renders"));
            }

            if (title.Template is not null) violations.Add((path + ".template", BandTitleEdit.StoredFieldMessage("template")));
            if (title.Position is not null) violations.Add((path + ".position", BandTitleEdit.StoredFieldMessage("position")));
            if (title.Transform is not null) violations.Add((path + ".transform", BandTitleEdit.StoredFieldMessage("transform")));
        }

        if (title.Subtext is not null)
        {
            if (title.Band is null)
            {
                violations.Add((path + ".subtext", "subtext needs a band"));
            }
            else if (title.Subtext.Length > MaxBandTextChars || OverlayTextSanitizer.Sanitize(title.Subtext, int.MaxValue).Length == 0)
            {
                violations.Add((path + ".subtext", $"subtext must be 1 to {MaxBandTextChars} characters with something that renders"));
            }
        }

        if (title.FadeMs is { } fadeMs && (fadeMs is < 0 or > 5000 || title.Band is null))
        {
            violations.Add((path + ".fadeMs", "fadeMs must be between 0 and 5000, on a band title"));
        }
    }

    /// <summary>
    /// N41: an insert intent is an ALTERNATIVE to explicit geometry — never both, never a partial block. Its
    /// closed words and numeric knobs mirror the compile's own insert configuration.
    /// </summary>
    private static void ValidateInsertIntent(
        InsertClip insert, InsertIntent intent, string path, List<(string Path, string Message)> violations)
    {
        string ip = path + ".insertIntent";

        if (insert.Quad is not null || insert.Surface is not null || insert.Plates is { Count: > 0 })
        {
            violations.Add((ip, "an insert carries either explicit geometry (quad, surface or plates) or an intent, never both"));
        }

        if (string.IsNullOrWhiteSpace(intent.MediaRef))
        {
            violations.Add((ip + ".mediaRef", "an insert intent needs the analysed media it names"));
        }

        if (string.IsNullOrWhiteSpace(intent.RegionId))
        {
            violations.Add((ip + ".regionId", "an insert intent needs the tracked region it names"));
        }

        if (intent.Content is null)
        {
            violations.Add((ip + ".content", "an insert intent needs the content it places"));
        }
        else if (intent.Content.Validate() is { } contentProblem)
        {
            violations.Add((ip + ".content", contentProblem));
        }

        if (!InsertIntentSurfaceWords.Contains(intent.Surface))
        {
            violations.Add((ip + ".surface", "an insert intent surface is 'auto', 'flat' or 'mesh'"));
        }

        if (!InsertIntentMatteWords.Contains(intent.Matte))
        {
            violations.Add((ip + ".matte", "an insert intent matte is 'inherit' or 'none'"));
        }

        if (!InsertIntentReflectionWords.Contains(intent.Reflections))
        {
            violations.Add((ip + ".reflections", "an insert intent reflections choice is 'inherit' or 'none'"));
        }

        if (intent.Fit is { } fit && !InsertIntentFitWords.Contains(fit))
        {
            violations.Add((ip + ".fit", "an insert intent fit is 'auto', 'contain', 'cover' or 'stretch'"));
        }

        if (intent.SourceIndex is < 0)
        {
            violations.Add((ip + ".sourceIndex", "an insert intent source index must be >= 0"));
        }

        ValidateRange(intent.Overscan, 0, 0.1, ip + ".overscan", violations);
        ValidateRange(intent.MinConfidence, 0, 1, ip + ".minConfidence", violations);

        if (intent.MaxMeshCells is < 1 or > 64)
        {
            violations.Add((ip + ".maxMeshCells", "an insert intent carries 1..64 mesh cells"));
        }

        if (!double.IsFinite(intent.MeshTolerancePx) || intent.MeshTolerancePx < 0.05 || intent.MeshTolerancePx > 8)
        {
            violations.Add((ip + ".meshTolerancePx", "an insert intent mesh tolerance is 0.05..8 pixels"));
        }

        if (!double.IsFinite(intent.MinCurvature) || intent.MinCurvature < 0)
        {
            violations.Add((ip + ".minCurvature", "an insert intent curvature floor is >= 0"));
        }
    }

    private static void ValidateInsertSurface(InsertClip insert, string path, EditTimelineValidationContext context, List<(string Path, string Message)> violations)
    {
        if (insert.Plates is { } plates)
        {
            if (plates.Count > MaxInsertPlates)
            {
                violations.Add((path + ".plates", $"an insert carries at most {MaxInsertPlates} extra plates, found {plates.Count}"));
            }

            for (int i = 0; i < plates.Count; i++)
            {
                InsertPlate? plate = plates[i];
                if (plate is null)
                {
                    violations.Add(($"{path}.plates[{i}]", "plate must not be null"));
                    continue;
                }

                if (plate.AssetRef is not null)
                {
                    ValidateAssetRef(plate.AssetRef, $"{path}.plates[{i}].assetRef", context, violations);
                }

                ValidatePlateQuad(plate.Quad, $"{path}.plates[{i}].quad", violations);
            }
        }

        if (insert.Reflections is { } reflections)
        {
            ValidateRange(reflections.Strength, 0, 1, path + ".reflections.strength", violations);
            ValidateRange(reflections.Blur, 0, 1, path + ".reflections.blur", violations);
        }

        if (insert.ContentFit is { } contentFit)
        {
            if (contentFit.Mode is not ("contain" or "cover" or "stretch"))
            {
                violations.Add((path + ".contentFit.mode", "an insert content fit is 'contain', 'cover' or 'stretch'"));
            }

            if (contentFit.Mode is "contain" or "cover")
            {
                if (contentFit.TargetWidth < 2 || contentFit.TargetHeight < 2 || contentFit.TargetWidth > 32768 || contentFit.TargetHeight > 32768)
                {
                    violations.Add((path + ".contentFit", "an insert content fit target box is 2..32768 pixels a side"));
                }
            }
            else if (contentFit.Mode == "stretch" && (contentFit.TargetWidth != 0 || contentFit.TargetHeight != 0))
            {
                violations.Add((path + ".contentFit", "a stretch content fit carries no target box"));
            }

            ValidateRange(contentFit.Overscan, 0, 1, path + ".contentFit.overscan", violations);
        }

        if (insert.ContentDips is { } contentDips && contentDips is not ("Freeze" or "Cut"))
        {
            violations.Add((path + ".contentDips", "an insert content dip treatment is 'Freeze' or 'Cut'"));
        }

        if (insert.ContentFill is { } contentFill)
        {
            if (!IsHexColor(contentFill))
            {
                violations.Add((path + ".contentFill", "an insert content fill is a '#RRGGBB' colour"));
            }
            else if (insert.AssetRef is not null || insert.InsertIntent is not null)
            {
                violations.Add((path + ".contentFill", "an insert shows a solid fill or its content, never both"));
            }
        }

        if (insert.Surface is not { } surface)
        {
            return;
        }

        string sp = path + ".surface";
        if (surface.Kind is null || !SurfaceKinds.Contains(surface.Kind))
        {
            violations.Add((sp + ".kind", $"surface kind '{surface.Kind}' is not in the surface catalogue"));
            return;
        }

        if (surface.Kind == "flat")
        {
            if (surface.Points is { Count: > 0 } || surface.Columns != 0 || surface.Rows != 0)
            {
                violations.Add((sp, "a flat surface carries no mesh points"));
            }

            return;
        }

        if (surface.Columns < 2 || surface.Columns > MaxMeshSide || surface.Rows < 2 || surface.Rows > MaxMeshSide)
        {
            violations.Add((sp + ".columns", $"a mesh needs columns and rows in [2, {MaxMeshSide}]"));
            return;
        }

        if (surface.Points is null || surface.Points.Count != surface.Columns * surface.Rows)
        {
            violations.Add((sp + ".points", $"a mesh needs exactly columns x rows ({surface.Columns * surface.Rows}) points"));
            return;
        }

        for (int i = 0; i < surface.Points.Count; i++)
        {
            QuadPoint? p = surface.Points[i];
            if (p is null || !double.IsFinite(p.X) || !double.IsFinite(p.Y) || p.X < -1 || p.X > 2 || p.Y < -1 || p.Y > 2)
            {
                violations.Add(($"{sp}.points[{i}]", "mesh points must be finite and in [-1, 2]"));
            }
        }

        if (surface.Frames is not { Count: > 0 } frames)
        {
            return;
        }

        if (frames.Count > MaxMeshFrames)
        {
            violations.Add((sp + ".frames", $"a moving mesh carries at most {MaxMeshFrames} frames, found {frames.Count}"));
            return;
        }

        long previous = long.MinValue;
        for (int f = 0; f < frames.Count; f++)
        {
            InsertSurfaceFrame? frame = frames[f];
            if (frame is null)
            {
                violations.Add(($"{sp}.frames[{f}]", "mesh frame must not be null"));
                continue;
            }

            if (frame.Frame < 0 || frame.Frame <= previous)
            {
                violations.Add(($"{sp}.frames[{f}].frame", "mesh frames are non-negative and strictly increasing"));
            }

            previous = frame.Frame;
            if (frame.Points is null || frame.Points.Count != surface.Columns * surface.Rows)
            {
                violations.Add(($"{sp}.frames[{f}].points", $"a mesh frame needs exactly columns x rows ({surface.Columns * surface.Rows}) points"));
                continue;
            }

            for (int i = 0; i < frame.Points.Count; i++)
            {
                QuadPoint? p = frame.Points[i];
                if (p is null || !double.IsFinite(p.X) || !double.IsFinite(p.Y) || p.X < -1 || p.X > 2 || p.Y < -1 || p.Y > 2)
                {
                    violations.Add(($"{sp}.frames[{f}].points[{i}]", "mesh points must be finite and in [-1, 2]"));
                }
            }
        }
    }

    private static void ValidateParity(EditTimeline document, List<(string Path, string Message)> violations)
    {
        if (document.Settings?.Program is { } program)
        {
            if (program.Loudness is not null && !LoudnessWords.Contains(program.Loudness))
            {
                violations.Add(("settings.program.loudness", $"loudness '{program.Loudness}' is not in the loudness catalogue"));
            }

            if (program.AudioLayout is not null && !ProgramAudioLayout.Words.Contains(program.AudioLayout))
            {
                violations.Add(("settings.program.audioLayout", $"audio layout '{program.AudioLayout}' is not mono, stereo or 5.1"));
            }

            if (program.Grade is { } grade)
            {
                if (grade.Look is null || !GradeLooks.Contains(grade.Look))
                {
                    violations.Add(("settings.program.grade.look", $"look '{grade.Look}' is not in the grade-look catalogue"));
                }

                if (grade.Strength is null || !GradeStrengths.Contains(grade.Strength))
                {
                    violations.Add(("settings.program.grade.strength", $"strength '{grade.Strength}' is not in the grade-strength catalogue"));
                }

                if (grade.ShadowTone is null || !GradeShadowTones.Contains(grade.ShadowTone))
                {
                    violations.Add(("settings.program.grade.shadowTone", $"shadowTone '{grade.ShadowTone}' is not in the shadow-tone catalogue"));
                }

                if (grade.HighlightTone is null || !GradeHighlightTones.Contains(grade.HighlightTone))
                {
                    violations.Add(("settings.program.grade.highlightTone", $"highlightTone '{grade.HighlightTone}' is not in the highlight-tone catalogue"));
                }
            }

            if (program.VoiceOverMode is not null && !VoiceOverModes.Contains(program.VoiceOverMode))
            {
                violations.Add(("settings.program.voiceOverMode", $"voiceOverMode '{program.VoiceOverMode}' is not in the voice-over catalogue"));
            }

            if (program.DuckDepth is not null && !DuckDepths.Contains(program.DuckDepth))
            {
                violations.Add(("settings.program.duckDepth", $"duckDepth '{program.DuckDepth}' is not in the duck-depth catalogue"));
            }

            if (program.DuckRamp is not null && !DuckRamps.Contains(program.DuckRamp))
            {
                violations.Add(("settings.program.duckRamp", $"duckRamp '{program.DuckRamp}' is not in the duck-ramp catalogue"));
            }

            if (program.SeamAudio is not null && !SeamAudioWords.Contains(program.SeamAudio))
            {
                violations.Add(("settings.program.seamAudio", $"seamAudio '{program.SeamAudio}' is not in the seam-audio catalogue"));
            }

            if (program.TransitionFrames is { } tf && (tf < 1 || tf > 120))
            {
                violations.Add(("settings.program.transitionFrames", $"transitionFrames must be in [1, 120], found {tf}"));
            }

            if (program.Fades is { } fades)
            {
                foreach ((string name, double value) in new[] { ("videoInMs", fades.VideoInMs), ("videoOutMs", fades.VideoOutMs), ("audioInMs", fades.AudioInMs), ("audioOutMs", fades.AudioOutMs) })
                {
                    if (!double.IsFinite(value) || value < 0 || value > ProgramFades.MaxMs)
                    {
                        violations.Add(($"settings.program.fades.{name}", $"{name} must be in [0, {ProgramFades.MaxMs}] milliseconds, found {value}"));
                    }
                }

                if (fades.Color is not ("black" or "white"))
                {
                    violations.Add(("settings.program.fades.color", $"color '{fades.Color}' must be black or white"));
                }
            }

            if (program.Transition is not null && !TransitionTypes.Contains(program.Transition) && program.Transition != "cut")
            {
                violations.Add(("settings.program.transition", $"transition '{program.Transition}' is not in the transition catalogue"));
            }
        }

        if (document.Annotations is not { } annotations)
        {
            return;
        }

        if (annotations.Count > MaxAnnotations)
        {
            violations.Add(("annotations", $"a timeline must carry at most {MaxAnnotations} annotations, found {annotations.Count}"));
        }

        HashSet<Guid> ids = [];
        for (int i = 0; i < annotations.Count; i++)
        {
            EditAnnotation? a = annotations[i];
            string p = $"annotations[{i}]";
            if (a is null)
            {
                violations.Add((p, "annotation must not be null"));
                continue;
            }

            if (!ids.Add(a.Id))
            {
                violations.Add((p + ".id", $"duplicates annotation id '{a.Id}'"));
            }

            if (a.Kind is null || !AnnotationKinds.Contains(a.Kind))
            {
                violations.Add((p + ".kind", $"annotation kind '{a.Kind}' is not in the annotation catalogue"));
            }

            if (a.Text is null || a.Text.Length > MaxNoteLength || HasUnsafeText(a.Text))
            {
                violations.Add((p + ".text", $"annotation text must be at most {MaxNoteLength} characters with no control or bidi characters"));
            }

            if (a.ByRole is { } byRole && (byRole.Length > 64 || HasUnsafeText(byRole)))
            {
                violations.Add((p + ".byRole", "byRole must be at most 64 characters with no control or bidi characters"));
            }

            if (a.Anchor is not { } anchor)
            {
                violations.Add((p + ".anchor", "annotation must be anchored"));
                continue;
            }

            if (anchor.OfferedId is null && anchor.SourceIndex is null)
            {
                violations.Add((p + ".anchor", "an anchor names an offeredId or a sourceIndex"));
            }

            if (anchor.OfferedId is not null && !IsSafeId(anchor.OfferedId))
            {
                violations.Add((p + ".anchor.offeredId", "offeredId must be 1-64 letters, digits, '-' or '_'"));
            }

            if (anchor.SourceIndex is < 0)
            {
                violations.Add((p + ".anchor.sourceIndex", "sourceIndex must be >= 0"));
            }

            if ((anchor.SourceInFrame is null) != (anchor.SourceOutFrame is null)
                || (anchor.SourceInFrame is { } si && anchor.SourceOutFrame is { } so && (si < 0 || so <= si)))
            {
                violations.Add((p + ".anchor.sourceOutFrame", "a source range needs 0 <= sourceInFrame < sourceOutFrame"));
            }
        }
    }

    private static bool IsHexColor(string text)
    {
        if (text.Length != 7 || text[0] != '#')
        {
            return false;
        }

        for (int i = 1; i < 7; i++)
        {
            if (!Uri.IsHexDigit(text[i]))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Enforces the per-<see cref="Keyframed{T}"/> keyframe bound.
    /// </summary>
    private static void ValidateQuadKeyframes(
        Keyframed<QuadCorners>? keyframed,
        string path,
        List<(string Path, string Message)> violations)
    {
        if (keyframed?.Keys is { } keys && keys.Count > MaxKeyframes)
        {
            violations.Add((
                path + ".keys",
                $"a keyframed value must carry at most {MaxKeyframes} keyframes, found {keys.Count}"));
        }
    }

    /// <summary>
    /// Enforces the "unsanitizable text" rule (see the remarks on <see cref="EditTimelineValidator"/>)
    /// for one <c>TitleClip</c>/<c>Caption</c> text field.
    /// </summary>
    private static void ValidateOverlayText(
        string? text,
        string path,
        List<(string Path, string Message)> violations)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            violations.Add((path, "text must not be null or whitespace-only"));
            return;
        }

        // The limit is irrelevant here: the only question is whether ANYTHING renderable would
        // survive sanitization, not how long the rendered string is.
        if (OverlayTextSanitizer.Sanitize(text, int.MaxValue).Length == 0)
        {
            violations.Add((
                path,
                "text contains no character that survives overlay-text sanitization, so nothing would render"));
        }
    }

    /// <summary>
    /// Enforces "sorted by <c>recordIn</c>" and "non-overlapping, with a <see cref="Transition"/>
    /// sitting exactly at the boundary between its neighbours" across one track's items.
    /// </summary>
    /// <remarks>
    /// The two rules are checked per adjacent pair. Once a pair is out of order the overlap test is
    /// SKIPPED for that pair: adjacency is meaningless in an unsorted list, so the overlap rule
    /// would flag a legitimately later predecessor and report a second, fabricated violation for a
    /// defect that has already been reported once.
    /// </remarks>
    private static void ValidateTrackOrdering(
        IReadOnlyList<Item> items,
        string trackPath,
        List<(string Path, string Message)> violations)
    {
        for (int i = 1; i < items.Count; i++)
        {
            Item? previous = items[i - 1];
            Item? current = items[i];

            if (previous is null || current is null)
            {
                continue;
            }

            string recordInPath = $"{trackPath}.items[{i}].recordIn";

            if (current.RecordIn < previous.RecordIn)
            {
                violations.Add((
                    recordInPath,
                    $"items must be sorted by recordIn, but recordIn {current.RecordIn} follows {previous.RecordIn}"));
                continue;
            }

            if (previous is Transition || current is Transition)
            {
                if (current.RecordIn != previous.RecordOut)
                {
                    violations.Add((
                        recordInPath,
                        $"a transition must sit exactly at the boundary between its neighbours: expected recordIn {previous.RecordOut}, found {current.RecordIn}"));
                }
            }
            else if (current.RecordIn < previous.RecordOut)
            {
                violations.Add((
                    recordInPath,
                    $"item overlaps the previous item: it starts at {current.RecordIn} but the previous item ends at {previous.RecordOut}"));
            }
        }
    }
}
