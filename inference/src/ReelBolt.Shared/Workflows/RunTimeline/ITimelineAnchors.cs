using System.Text.Json.Serialization;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;

namespace ReelBolt.Shared.Workflows.RunTimeline;

/// <summary>Which clock an anchor's seconds are on.</summary>
public enum AnchorDomain
{
    /// <summary>Seconds in a source clip (a shot, an event, a placement, a region track): the fold maps them through the cut.</summary>
    Source,

    /// <summary>Seconds on the program (a caption line, a voice line): used as they are.</summary>
    Program
}

/// <summary>A resolved anchor id: where it is, from the analysis artifact, never from an agent.</summary>
public sealed record AnchorSpan(AnchorDomain Domain, double StartSec, double EndSec, int SourceIndex = 0);

/// <summary>A file an action may place; <paramref name="DurationSec"/> is null when the artifact does not know it.</summary>
public sealed record AnchorAsset(AssetRef Ref, double? DurationSec);

/// <summary>
/// Turns ids into places and files. The VideoAnalyze artifact backs it in the engine, so every number the fold writes
/// comes from the artifact and the fold's tables, never from the action.
/// </summary>
public interface ITimelineAnchors : ITimelineAnchorsCarry
{
    /// <summary>The program settings the shadow document starts with; null keeps the document's own.</summary>
    EditTimelineSettings? Settings { get; }

    /// <summary>Where an offered id is, or null when it is not in the artifact.</summary>
    AnchorSpan? Resolve(string id);

    /// <summary>The file of a source clip (by source index).</summary>
    AnchorAsset? SourceAsset(int sourceIndex);

    /// <summary>The file an id names (a music track, a sound clip, a voice line, a rendered graphic or insert), or null.</summary>
    AnchorAsset? Asset(string id);

    /// <summary>Every file the anchors know, for the validator's ownership and duration checks.</summary>
    IReadOnlyList<AnchorAsset> KnownAssets { get; }

    /// <summary>How the compile drew the graphic an offered id names (its texts, colours, band, box and fade), or null.</summary>
    AnchorTitleLook? TitleLook(string id) => null;

    /// <summary>How the compile placed the picture or video an offered id names over the film (its form, box words, border, audio and window), or null.</summary>
    AnchorMediaOverlay? MediaOverlay(string id) => null;

    /// <summary>Where and how large the compile composited the rendered graphic an offered id names, or null.</summary>
    GraphicAssetPlacement? GraphicAsset(string id) => null;

    /// <summary>The screen insert the compile composited for an offered id (its window, tracked quad, matte, reflections, surface and sound), or null.</summary>
    AnchorInsert? Insert(string id) => null;

    /// <summary>What the compile resolved for the whole program: the music level, the start and end fades and each seam's treatment. Null when it resolved none.</summary>
    AnchorProgramPlan? ProgramPlan => null;

    /// <summary>The voice lines the compile placed and how it treated the film's own sound under them. Null when it placed none.</summary>
    AnchorVoiceMix? VoiceMix => null;

    /// <summary>The music bed and the sound-effect cues as the compile resolved them (levels, lengths, fades). Null when the compile kept none.</summary>
    AnchorSoundMix? SoundMix => null;

    /// <summary>The program's stretches as the compile resolved them, in play order, each the clip the fold lays. Null when the compile kept none.</summary>
    IReadOnlyList<AnchorResolvedSpan>? ResolvedSpans => null;

    /// <summary>How the compile laid the burned captions on the canvas (style, size, colours, band and text inset). Null when it burned none.</summary>
    AnchorCaptionLook? CaptionLook() => null;

    /// <summary>The region effects the compile resolved (its effect, strength, feather, opacity, mask tracks and window). Null when it resolved none.</summary>
    IReadOnlyList<AnchorRegionEffect>? RegionEffects => null;

    /// <summary>The analysis tracks the kept region effects name, by analysis step result id (the validator's mask check). Null when there are none.</summary>
    IReadOnlyDictionary<Guid, IReadOnlySet<string>>? SegmentationTracks() => null;

    /// <summary>True only when the implementation checked every carried region effect against its analysis artifact (the id and each track's source); the fold refuses the carry otherwise.</summary>
    bool RegionEffectsTrusted => false;

    /// <summary>Every reframe the compile resolved, in its own order (a hand-written one, a follow, an event move, a dynamics punch). Null when it resolved none.</summary>
    IReadOnlyList<AnchorReframe>? Reframes => null;

    /// <summary>The reframe an offered id names, or null.</summary>
    AnchorReframe? Reframe(string id) => null;

    /// <summary>The canvas and each source's fit into it, as the compile resolved them before it encoded. Null when not resolved.</summary>
    AnchorCanvasFit? CanvasFit => null;

    /// <summary>The program-time spans the compile's SilenceTrim <c>Mute</c> silenced. Null when it set no Mute or planned none.</summary>
    IReadOnlyList<AnchorWindow>? SilenceMuteWindows => null;
}

/// <summary>
/// One analysis source's fit into the program canvas, as the compile resolved it: the source's own size, the canvas,
/// whether the picture covers the canvas (crop) or is padded into it, where a subject crop sits, and the camera profile
/// the compile laid on it, and whether the compile dropped this source's own sound (a generated plate under <c>Mute</c>).
/// Written by first-party code only, from the compile's own fit plan.
/// </summary>
public sealed record AnchorSourceFit(
    int SourceWidth, int SourceHeight, int CanvasWidth, int CanvasHeight,
    bool Cover, double FocusX, double FocusY, bool Pad, string? InputProfile = null, bool MuteAudio = false);

/// <summary>
/// The program canvas the compile encoded at and each source's fit into it, plus what fills the bars beside a padded
/// picture (<c>black</c> or <c>blur</c>) and whether the clips' own sound is muted.
/// </summary>
public sealed record AnchorCanvasFit(
    int Width, int Height, int FpsNum, int FpsDen, int SampleRateHz, string Fill, bool MuteSourceAudio,
    IReadOnlyDictionary<int, AnchorSourceFit> Sources)
{
    /// <summary>The fit of the source clip <paramref name="sourceIndex"/> plays, or null when the compile fitted it as it was.</summary>
    public AnchorSourceFit? SourceFit(int sourceIndex) => Sources.GetValueOrDefault(sourceIndex);
}

/// <summary>One keyframe of a resolved reframe: seconds after its start, the zoom, the centre in source fractions and the compile's easing word.</summary>
public sealed record AnchorReframeKey(double AtSec, double Zoom, double CenterX, double CenterY, string Easing);

/// <summary>
/// One reframe as the compile resolved it, on the source clock: <see cref="StartSec"/>/<see cref="EndSec"/> bound the window,
/// <see cref="SourceIndex"/> names the clip and <see cref="Keyframes"/> are the compile's own (times after <see cref="StartSec"/>).
/// Written by first-party code only, from the compile's validated list; the id is the compile's own (<c>rf0</c>, <c>rf1</c>...).
/// </summary>
public sealed record AnchorReframe(
    string Id, int SourceIndex, double StartSec, double EndSec, IReadOnlyList<AnchorReframeKey> Keyframes, bool OpenEnded = false)
{
    public const string IdPrefix = "rf";

    /// <summary>
    /// The compile's validated reframes as anchors, ids in list order; the same list feeds the action and the fold. A reframe with no
    /// <c>ToSec</c> is open-ended: the compile holds its last framing to the end of the span, so <see cref="EndSec"/> is only the last
    /// key's time and <see cref="OpenEnded"/> tells the fold to run it to the cut clip's own end.
    /// </summary>
    public static IReadOnlyList<AnchorReframe> From(IReadOnlyList<VideoReframe> reframes) =>
        [.. reframes.Select((reframe, index) => new AnchorReframe(
            $"{IdPrefix}{index}",
            reframe.SourceIndex,
            reframe.StartSec,
            reframe.ToSec ?? (reframe.StartSec + (reframe.Keyframes.Count > 0 ? reframe.Keyframes[^1].AtSec : 0)),
            [.. reframe.Keyframes.Select(key => new AnchorReframeKey(key.AtSec, key.Zoom, key.CenterX, key.CenterY, key.Easing.ToString()))],
            OpenEnded: reframe.ToSec is null))];
}

/// <summary>
/// One region effect exactly as the compile resolved it: the effect word, how strong, the mask's feather and opacity, the analysis artifact and the
/// tracks (with their source) it paints through, and the optional program window. The fold lays a clip effect from these numbers and words.
/// </summary>
public sealed record AnchorRegionEffect(
    string Key, string Effect, bool Invert, double Strength, double FeatherPx, double Opacity, string? AnalysisStepResultId,
    IReadOnlyList<AnchorRegionTrack> Tracks, double? FromSec = null, double? ToSec = null, bool Never = false);

/// <summary>One source's tracks a region effect paints through, and the output windows in which each survives into the cut.</summary>
public sealed record AnchorRegionTrack(int SourceIndex, IReadOnlyList<string> TrackIds, IReadOnlyList<AnchorWindow> Windows);

/// <summary>One sound-effect cue as the compile resolved it: its level in dB, where it starts on the program in seconds (the anchor's mapped moment with the compile's lead or lag), how long it plays and the length of the fade-out at its end, both in seconds.</summary>
public sealed record AnchorSfxCue(string SfxId, string AnchorId, double GainDb, double PlaySec, double FadeOutSec, double StartSec);

/// <summary>
/// The music bed as the compile resolved it: the bed level and the dipped level under speech in dB (the bed plays at the dipped level except over the
/// <see cref="LiftWindows"/>, with a linear ramp of <see cref="RampSec"/> at each edge), the fades, how long it plays, whether the track loops to fill
/// the program, and the shift of its start (positive delays it, negative trims its head), all in seconds, and whether it is the whole soundtrack and so plays through a peak limiter.
/// <see cref="TrackFileId"/> and <see cref="TrackDurationSec"/> name the project file the bed plays and its length, so a fold that rebuilds the
/// anchors from the kept mix lays the same file the compile mixed.
/// </summary>
public sealed record AnchorMusicBed(
    string TrackId, double BedGainDb, double DuckGainDb, double RampSec, double FadeInSec, double FadeOutSec, double PlayEndSec,
    bool Loop, double StartShiftSec, IReadOnlyList<AnchorWindow> LiftWindows, bool Limit = false, Guid? TrackFileId = null, double? TrackDurationSec = null);

/// <summary>What the compile resolved for the sound it mixed in: the sound-effect cues, each keyed by its sound and anchor ids, and the music bed.</summary>
public sealed record AnchorSoundMix(IReadOnlyList<AnchorSfxCue> Sfx, AnchorMusicBed? Music = null);

/// <summary>
/// How the compile laid its burned captions: the style word, the resolved font size in pixels, the text and box colours, the band rectangle in canvas
/// pixels, the text inset from the band's left edge (a karaoke cue) and the resolved position word. The fold lays a caption clip with exactly these.
/// </summary>
public sealed record AnchorCaptionLook(
    string Style, int FontSizePx, string FontColor, string BoxColor, int BoxX, int BoxY, int BoxW, int BoxH, int TextPadX, string Position,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Font = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? HighlightColor = null);

/// <summary>
/// One stretch of the program as the compile resolved it (after coalescing, splitting and the minimum length): <see cref="Id"/> is the compile's own
/// (<c>rs0</c>, <c>rs1</c>...), <see cref="Kind"/> says what it became (<see cref="AnchorResolvedSpanKinds.Footage"/> is the only kind written so far),
/// <see cref="SourceStartSec"/> and <see cref="SourceEndSec"/> are the frame-snapped source range, <see cref="OutputStartSec"/> where it starts in the
/// program, <see cref="Speed"/> the source seconds per program second, and <see cref="OriginIds"/> the offered ids of the decision's kept spans it came from.
/// </summary>
public sealed record AnchorResolvedSpan(
    string Id, string Kind, int SourceIndex, double SourceStartSec, double SourceEndSec, double OutputStartSec, double Speed, IReadOnlyList<string> OriginIds,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] Guid FileId = default,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] double OutputEndSec = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Audio = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Purpose = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? AnchorId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<AnchorSpanFlash>? Flashes = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? SafePadScale = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<AnchorSpanWhip>? Whips = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Reason = null);

/// <summary>
/// One duration-neutral whip on a resolved span's edge as the compile resolved it: <see cref="Side"/> <c>in</c> covers
/// the span's first <see cref="Frames"/> frames, <c>out</c> its last. The picture slides from <see cref="FromOffset"/> to
/// <see cref="ToOffset"/> (fractions of the canvas width, signed) with a horizontal Gaussian blur of <see cref="BlurSigma"/>
/// pixels, <see cref="Easing"/> is the compile's easing word. The fold lays it on the clip; nothing moves the cut.
/// </summary>
public sealed record AnchorSpanWhip(string Side, int Frames, double FromOffset, double ToOffset, double BlurSigma, string Easing)
{
    /// <summary>The whip covers the span's first frames.</summary>
    public const string SideIn = "in";

    /// <summary>The whip covers the span's last frames.</summary>
    public const string SideOut = "out";

    /// <summary>The compile's own whip easing word.</summary>
    public const string EasingLinear = "linear";
}

/// <summary>
/// One dynamics flash on a resolved span: <see cref="Frame"/> counts the span's own program frames from 0 and
/// <see cref="Color"/> is the compile's <c>white</c> or <c>black</c>. The fold lays it as a one-frame flash generator.
/// </summary>
public sealed record AnchorSpanFlash(int Frame, string Color)
{
    public const string White = "white";
    public const string Black = "black";
}

/// <summary>The words a resolved span's kind may hold.</summary>
public static class AnchorResolvedSpanKinds
{
    /// <summary>A stretch of the analysed footage.</summary>
    public const string Footage = "footage";

    /// <summary>A generated picture laid over its anchor window.</summary>
    public const string Cutaway = "cutaway";

    /// <summary>A generated clip prepended before the body.</summary>
    public const string ColdOpen = "coldOpen";

    /// <summary>A generated clip appended after the body.</summary>
    public const string EndCard = "endCard";

    /// <summary>A generated clip spliced before its anchor within the compile's cap.</summary>
    public const string SeamBridge = "seamBridge";

    /// <summary>A generated clip routed to the tracked-insert path; it is carried as an insert clip, never a generated span.</summary>
    public const string ScreenContent = "screenContent";

    /// <summary>
    /// The <see cref="AnchorResolvedSpan.Purpose"/> of a footage span cut from a generated clip a dynamics alternation names: its
    /// <see cref="AnchorResolvedSpan.FileId"/> is the clip, it is picture only and cover-fit, as the compile lays it.
    /// </summary>
    public const string AlternationPurpose = "alternation";

    private static readonly string[] Generated = [Cutaway, ColdOpen, EndCard, SeamBridge, ScreenContent];

    /// <summary>True for a kind a generated clip is carried as.</summary>
    public static bool IsGenerated(string kind) => Generated.Contains(kind, StringComparer.Ordinal);

    /// <summary>Every kind the timeline can lay today: footage and the generated clips the generated family places (screen content is laid through the insert path).</summary>
    public static bool IsLaid(string kind) => kind == Footage || kind is Cutaway or ColdOpen or EndCard or SeamBridge;

    /// <summary>The generated kind a laid generated clip is carried as.</summary>
    public static bool IsLaidGenerated(string kind) => kind is Cutaway or ColdOpen or EndCard or SeamBridge;
}

/// <summary>
/// One spoken line the compile placed on the program: its offered id (a pickup's starts with <c>pickup:</c>), its file, where it starts and how long it plays,
/// and <paramref name="Voice"/>: the project voice it was spoken in (its id) or <c>library</c>, recorded when the line was registered. Consent is read from this
/// record, never from where the file is kept now. <paramref name="RemoteVoiceId"/> is the vendor voice id it was spoken in, so a render can ask again whether that voice may be spoken.
/// </summary>
public sealed record AnchorVoiceLine(string LineId, Guid FileId, double StartSec, double DurationSec, string? Voice = null, string? RemoteVoiceId = null);

/// <summary>A stretch of the program, in seconds.</summary>
public sealed record AnchorWindow(double StartSec, double EndSec);

/// <summary>
/// What the compile did to the film's own sound under the spoken lines: dipped to <see cref="DuckGainDb"/> over the <see cref="DuckWindows"/>,
/// silent over the <see cref="MuteWindows"/> (a replaced line, a pickup), with a linear ramp of <see cref="RampMs"/> at each edge of a window
/// (never longer than half of it). <see cref="Mode"/> is the compile's own word.
/// </summary>
public sealed record AnchorDialogueGate(
    string Mode, double DuckGainDb, int RampMs, IReadOnlyList<AnchorWindow> DuckWindows, IReadOnlyList<AnchorWindow> MuteWindows);

/// <summary>The voice lines of a timeline-edition compile, its dialogue gate (null when the film's sound is left as it is) and the seconds it held the last picture so the last line could finish (0 when none).</summary>
public sealed record AnchorVoiceMix(IReadOnlyList<AnchorVoiceLine> Lines, AnchorDialogueGate? Gate, double HoldSec = 0);

/// <summary>The start and end fades the compile resolved (after its own collapse of a fade-in and fade-out longer than the program), in seconds.</summary>
public sealed record AnchorProgramFade(double VideoInSec, double VideoOutSec, double AudioInSec, double AudioOutSec, string Color);

/// <summary>
/// One seam as the compile resolved it. <c>SpanId</c> is the offered id of the kept span the seam leads into. <c>Treatment</c> is one of
/// <c>audioOnly</c>, <c>dipCut</c> or <c>blend</c>; a blend carries the overlap in seconds (the program is that much shorter) and the xfade name.
/// </summary>
public sealed record AnchorSeam(string SpanId, string Treatment, double DurationSec, double OverlapSec, string Xfade);

public sealed record AnchorProgramPlan(double? MusicGainDb, AnchorProgramFade? Fade, IReadOnlyList<AnchorSeam> Seams, string? AudioLayout = null);

/// <summary>
/// One picture or video the compile placed over the film, as it resolved it, so the run timeline places it the same way. Written by
/// first-party code only: the id is the compile's own (<c>mo0</c>, <c>mo1</c>...), the content is a project file of the run, and every
/// other member is a word or a number the compile computed. <see cref="Anchor"/> is a position-pad word, <see cref="Size"/> the inset
/// width as a fraction of the safe width, <see cref="Border"/> is <c>none</c>, <c>light</c> or <c>dark</c>, <see cref="Audio"/> is
/// <c>mute</c> or <c>keep</c> (with <see cref="GainDb"/>), and <see cref="CardMute"/> says the film's own sound is silent across a card.
/// </summary>
public sealed record AnchorMediaOverlay(
    string Id, double StartSec, double EndSec, Guid FileId, bool IsVideo, double? ContentDurationSec,
    string Form, string Anchor, double Size, double Opacity, string Border, double SafeMargin,
    string Audio, double GainDb, bool CardMute, bool PlayOnce, int CanvasWidth, int CanvasHeight);

/// <summary>
/// The look the compile resolved for one drawn graphic, so its title clip draws the same: the sanitized text and subtext, the
/// text colour (#RRGGBB), the box (null draws none) and the band, and the text fade. Written by first-party code only.
/// </summary>
public sealed record AnchorTitleLook(string Text, string? Subtext, string Color, TitleBox? Box, TitleBand Band, int FadeMs);

/// <summary>No anchors known: every anchored action drops.</summary>
public sealed class NoTimelineAnchors : ITimelineAnchors
{
    public EditTimelineSettings? Settings => null;

    public AnchorSpan? Resolve(string id) => null;

    public AnchorAsset? SourceAsset(int sourceIndex) => null;

    public AnchorAsset? Asset(string id) => null;

    public IReadOnlyList<AnchorAsset> KnownAssets => [];
}
