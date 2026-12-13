using System.Text.Json.Serialization;
using ReelBolt.Shared.Data.Models;

namespace ReelBolt.Shared.Editing;

/// <summary>
/// Base type for timeline items (clips, effects, transitions, etc).
/// Uses JSON polymorphism with type discriminator "type".
/// </summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(MediaClip), "mediaClip")]
[JsonDerivedType(typeof(TitleClip), "titleClip")]
[JsonDerivedType(typeof(GeneratorClip), "generatorClip")]
[JsonDerivedType(typeof(InsertClip), "insertClip")]
[JsonDerivedType(typeof(Caption), "caption")]
[JsonDerivedType(typeof(Transition), "transition")]
[JsonDerivedType(typeof(CompoundClip), "compoundClip")]
[JsonDerivedType(typeof(MulticamClip), "multicamClip")]
[JsonDerivedType(typeof(AdjustmentClip), "adjustmentClip")]
public abstract record Item(
    Guid Id,
    string Name,
    long RecordIn,
    long RecordOut,
    Provenance? Provenance = null)
{
    /// <summary>
    /// The unique identifier for this item.
    /// </summary>
    public Guid Id { get; } = Id;

    /// <summary>
    /// Human-readable name for this item.
    /// </summary>
    public string Name { get; } = Name;

    /// <summary>
    /// Start position on the record (output) clock in frames.
    /// </summary>
    public long RecordIn { get; } = RecordIn;

    /// <summary>
    /// End position on the record (output) clock in frames (exclusive).
    /// </summary>
    public long RecordOut { get; } = RecordOut;

    /// <summary>
    /// How this item was created (agent decision, import, manual edit), or null when unknown.
    /// </summary>
    public Provenance? Provenance { get; } = Provenance;

    /// <summary>C2: a non-rendered intent anchored to an offered id. <c>null</c> is none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ItemIntent? Intent { get; init; }
}

/// <summary>
/// A media clip referencing external source content.
/// </summary>
/// <summary>
/// A duration-neutral whip at one edge of a clip: over <see cref="Frames"/> frames the picture slides
/// horizontally from <see cref="FromOffset"/> to <see cref="ToOffset"/>, each a fraction of the canvas width, while a
/// horizontal Gaussian blur of <see cref="BlurSigma"/> pixels follows the same frames. The cut and the clip's length do
/// not move. <see cref="Side"/> is <see cref="SideIn"/> (the clip's first frames) or <see cref="SideOut"/> (its last).
/// </summary>
public sealed record ClipWhip(
    string Side,
    int Frames,
    double FromOffset,
    double ToOffset,
    double BlurSigma,
    string Easing)
{
    /// <summary>The whip covers the clip's first frames.</summary>
    public const string SideIn = "in";

    /// <summary>The whip covers the clip's last frames.</summary>
    public const string SideOut = "out";

    /// <summary>The compile's own easing word for a whip (the slide is a straight line).</summary>
    public const string EasingLinear = "linear";
}

/// <summary>
/// One key of a compile reframe kept for its render: seconds after <see cref="ReframeZoompanTrack.StartSec"/>, the zoom and the centre in source fractions, and the compile's easing word.</summary>
public sealed record ReframeZoompanKey(double AtSec, double Zoom, double CenterX, double CenterY, string Easing);

/// <summary>
/// A compile reframe as the compile resolved it, on the clip's source clock (seconds from its first source frame), so the renderer lays
/// the compile's own <c>fps,zoompan</c> crop with the compile's exact key times. First-party values only.
/// </summary>
public sealed record ReframeZoompanTrack(double StartSec, double EndSec, IReadOnlyList<ReframeZoompanKey> Keys)
{
    /// <summary>
    /// This track cut to a piece of the source that starts at <paramref name="pieceStartSec"/> and ends at <paramref name="pieceEndSec"/>
    /// (both seconds from the same origin as <see cref="StartSec"/>): the window is intersected with the piece and rebased so
    /// <see cref="StartSec"/> is never negative; when the window began before the piece, a key at the piece's first frame holds the
    /// value the compile's own easing gives there. Null when the piece holds no part of the window.
    /// </summary>
    public ReframeZoompanTrack? Slice(double pieceStartSec, double pieceEndSec)
    {
        if (Keys is not { Count: > 0 }) return null;
        double overlapStart = Math.Max(StartSec, pieceStartSec);
        double overlapEnd = Math.Min(EndSec, pieceEndSec);
        if (overlapEnd <= overlapStart) return null;

        double newStart = StartSec >= pieceStartSec ? StartSec - pieceStartSec : 0;
        double pieceLength = overlapEnd - pieceStartSec;
        List<ReframeZoompanKey> kept = [];
        if (StartSec < pieceStartSec)
        {
            double at = pieceStartSec - StartSec;
            (double zoom, double centerX, double centerY) = ValueAt(at);
            kept.Add(new ReframeZoompanKey(0, zoom, centerX, centerY, SegmentEasingAt(at)));
        }

        foreach (ReframeZoompanKey key in Keys)
        {
            double frame = StartSec + key.AtSec - pieceStartSec - newStart;
            if (frame < -1e-9 || frame > pieceLength - newStart + 1e-9) continue;
            double at = Math.Max(0, frame);
            if (kept.Count > 0 && Math.Abs(kept[^1].AtSec - at) < 1e-9) kept[^1] = new ReframeZoompanKey(at, key.Zoom, key.CenterX, key.CenterY, key.Easing);
            else kept.Add(new ReframeZoompanKey(at, key.Zoom, key.CenterX, key.CenterY, key.Easing));
        }

        if (kept.Count == 1)
        {
            double end = pieceLength - newStart;
            if (end <= kept[0].AtSec) return null;
            kept.Add(new ReframeZoompanKey(end, kept[0].Zoom, kept[0].CenterX, kept[0].CenterY, nameof(Workflows.ReframeEasing.Linear)));
        }

        return kept.Count < 2 ? null : new ReframeZoompanTrack(newStart, pieceLength, kept);
    }

    private (double Zoom, double CenterX, double CenterY) ValueAt(double at)
    {
        if (at <= Keys[0].AtSec) return (Keys[0].Zoom, Keys[0].CenterX, Keys[0].CenterY);
        for (int i = 0; i < Keys.Count - 1; i++)
        {
            ReframeZoompanKey from = Keys[i], to = Keys[i + 1];
            if (at > to.AtSec) continue;
            double u = Math.Clamp((at - from.AtSec) / (to.AtSec - from.AtSec), 0, 1);
            double e = Ease(from.Easing, u);
            return (from.Zoom + (to.Zoom - from.Zoom) * e, from.CenterX + (to.CenterX - from.CenterX) * e, from.CenterY + (to.CenterY - from.CenterY) * e);
        }

        ReframeZoompanKey last = Keys[^1];
        return (last.Zoom, last.CenterX, last.CenterY);
    }

    private string SegmentEasingAt(double at)
    {
        for (int i = 0; i < Keys.Count - 1; i++)
            if (at <= Keys[i + 1].AtSec) return Keys[i].Easing;
        return Keys[^1].Easing;
    }

    private static double Ease(string easing, double u) => easing switch
    {
        nameof(Workflows.ReframeEasing.EaseIn) => u * u,
        nameof(Workflows.ReframeEasing.EaseOut) => u * (2 - u),
        nameof(Workflows.ReframeEasing.EaseInOut) => u * u * (3 - 2 * u),
        nameof(Workflows.ReframeEasing.Hold) => 0,
        _ => u
    };
}

public record MediaClip(
    Guid Id,
    string Name,
    long RecordIn,
    long RecordOut,
    AssetRef AssetRef,
    long SourceIn = 0,
    double PlaybackRate = 1.0,
    bool Enabled = true,
    Provenance? Provenance = null,
    Keyframed<double>? GainDb = null,
    ClipTransform? Transform = null,
    ClipCrop? Crop = null,
    bool Reverse = false,
    bool Hold = false,
    long FadeInFrames = 0,
    long FadeOutFrames = 0,
    GradeStack? Grade = null,
    ShapeMask? Mask = null,
    ChromaKeyer? Keyer = null,
    IReadOnlyList<ClipEffect>? Effects = null,
    bool Stabilize = false,
    ReframeTarget? Reframe = null,
    string RetimeQuality = "frame",
    QuadCorners? CornerPin = null,
    string ChannelMap = "stereo",
    string? LinkId = null,
    IReadOnlyList<RegionClipEffect>? RegionEffects = null,
    string? InputProfile = null,
    int? SourceRotation = null,
    string? BlendMode = null,
    SpeedRamp? SpeedRamp = null,
    ClipBorder? Border = null,
    string? Purpose = null,
    MediaOverlay? Overlay = null,
    double? FadeOutSec = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    ReframeZoompanTrack? ReframeZoompan = null,
    IReadOnlyList<ClipWhip>? Whips = null,
    string? Audio = null
) : Item(Id, Name, RecordIn, RecordOut, Provenance)
{
    /// <summary>
    /// Reference to the source media asset, resolvable against the timeline's own project.
    /// </summary>
    public AssetRef AssetRef { get; } = AssetRef;

    /// <summary>
    /// Offset into the source asset in frames.
    /// </summary>
    public long SourceIn { get; } = SourceIn;

    /// <summary>
    /// Playback speed multiplier.
    /// </summary>
    public double PlaybackRate { get; } = PlaybackRate;

    /// <summary>
    /// Whether this clip is enabled in the output.
    /// </summary>
    public bool Enabled { get; } = Enabled;

    /// <summary>
    /// Clip gain in dB. <c>Value</c> is the clip's static gain/level; <c>Keys</c>, when present, is
    /// a time-varying gain envelope that overrides <c>Value</c> from each keyframe's frame onward
    /// — the same clip-gain-plus-automation split a DAW uses.
    /// </summary>
    public Keyframed<double>? GainDb { get; init; } = GainDb;

    /// <summary>
    /// P5: the picture transform (position, scale, rotation, opacity), every channel optionally
    /// keyframed. <c>null</c> is the identity — a clip without a transform renders exactly as a P4
    /// clip did, fitted to the canvas with the document's aspect policy.
    /// </summary>
    public ClipTransform? Transform { get; } = Transform;

    /// <summary>P5: a static crop, as fractions of the source picture. <c>null</c> crops nothing.</summary>
    public ClipCrop? Crop { get; } = Crop;

    /// <summary>
    /// P5: play the source backwards. The clip then shows source position
    /// <c>sourceIn + (recordOut - frame) * playbackRate</c> at timeline <c>frame</c>, so
    /// <c>sourceIn</c> is still the lowest source frame the clip touches. Bounded by
    /// <see cref="EditTimelineValidator.MaxReverseFrames"/>, because reversing buffers the segment.
    /// </summary>
    public bool Reverse { get; } = Reverse;

    /// <summary>
    /// P5: a freeze frame — every timeline frame of the clip shows source frame <c>sourceIn</c>, and
    /// the clip contributes no audio. Mutually exclusive with <see cref="Reverse"/>.
    /// </summary>
    public bool Hold { get; } = Hold;

    /// <summary>P5: picture AND sound fade in over this many timeline frames from <c>recordIn</c>.</summary>
    public long FadeInFrames { get; } = FadeInFrames;

    /// <summary>P5: picture AND sound fade out over this many timeline frames before <c>recordOut</c>.</summary>
    public long FadeOutFrames { get; } = FadeOutFrames;

    /// <summary>P7: the clip's own grade stack, applied after its colour group's. <c>null</c> is no grade.</summary>
    public GradeStack? Grade { get; } = Grade;

    /// <summary>P7: a shape mask on the picture. <c>null</c> shows the whole picture.</summary>
    public ShapeMask? Mask { get; } = Mask;

    /// <summary>P7: a chroma keyer. <c>null</c> keys nothing.</summary>
    public ChromaKeyer? Keyer { get; } = Keyer;

    /// <summary>P7: effects from the closed catalogue, applied in order after the grade. <c>null</c>/empty is none.</summary>
    public IReadOnlyList<ClipEffect>? Effects { get; } = Effects;

    /// <summary>P7: stabilise the picture (two-pass <c>vidstab</c> at render time; not previewed).</summary>
    public bool Stabilize { get; } = Stabilize;

    /// <summary>P7: crop the source to the canvas aspect around a subject point. <c>null</c> keeps the aspect policy's fit.</summary>
    public ReframeTarget? Reframe { get; } = Reframe;

    /// <summary>P7: <c>"frame"</c> (duplicate/drop frames) or <c>"opticalFlow"</c> (motion-interpolated slow motion) — <see cref="EditTimelineValidator.RetimeQualities"/>.</summary>
    public string RetimeQuality { get; } = RetimeQuality;

    /// <summary>P7: a manual corner pin of the whole picture onto the canvas, corners in canvas fractions. <c>null</c> is no pin.</summary>
    public QuadCorners? CornerPin { get; } = CornerPin;

    /// <summary>
    /// P8: how the source's channels reach the stereo mix — <c>stereo</c> (as is, the default),
    /// <c>left</c>/<c>right</c> (that channel on both sides), <c>mono</c> (the sum on both sides) or
    /// <c>swap</c>. Words only; the mix resolves them.
    /// </summary>
    public string ChannelMap { get; } = ChannelMap;

    /// <summary>R08.1: clips sharing a link id form a link group (typically a video clip and its camera-audio companion). <c>null</c> is not linked.</summary>
    public string? LinkId { get; } = LinkId;

    /// <summary>Prompted region effects (blur, pixelate, ...) applied to the object a segmentation mask follows, in order. <c>null</c>/empty is none; at most <see cref="EditTimelineValidator.MaxRegionEffects"/>.</summary>
    public IReadOnlyList<RegionClipEffect>? RegionEffects { get; } = RegionEffects;

    /// <summary>
    /// P3: the camera log profile the source was shot in — one of <c>CameraProfiles.Ids</c>
    /// (<c>appleLog</c>, <c>sonySLog3</c>, …), or <c>null</c> for a source already in display
    /// space. Saved on the clip and exported; the renderer applies the matching input transform.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? InputProfile { get; } = InputProfile;

    /// <summary>
    /// An extra clockwise quarter turn of the SOURCE picture (0, 90, 180 or 270), on top of the
    /// display orientation the engine already autorotates to. Applied before crop and fit, so width
    /// and height swap for 90/270 and crop fractions refer to the rotated picture. <c>null</c>/0 is the identity.
    /// </summary>
    [System.Text.Json.Serialization.JsonNumberHandling(System.Text.Json.Serialization.JsonNumberHandling.Strict)]
    public int? SourceRotation { get; } = SourceRotation;

    /// <summary>
    /// How this clip's picture combines with what is composited below it: one of <see cref="BlendModes.Words"/>
    /// (JSON <c>blendMode</c>, a word, never a number). <c>null</c> or <c>"normal"</c> is plain alpha-over,
    /// byte-identical to a clip without the field. Video tracks only; on the bottom-most picture it blends over black.
    /// </summary>
    public string? BlendMode { get; } = BlendMode;

    /// <summary>C2: variable speed across the clip. <c>null</c> is constant <c>playbackRate</c>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SpeedRamp? SpeedRamp { get; } = SpeedRamp;

    /// <summary>C2: a border around the picture (overlay clips). <c>null</c> is none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ClipBorder? Border { get; } = Border;

    /// <summary>C2: why the clip is there (<see cref="EditTimelineValidator.PurposeWords"/>). <c>null</c> is none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Purpose { get; } = Purpose;

    /// <summary>C2: the clip is an overlay on the picture below. <c>null</c> is a full-frame clip.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public MediaOverlay? Overlay { get; } = Overlay;

    /// <summary>N16: the compile's exact fade-out length in seconds, used for the sound mix instead of the whole-frame <see cref="FadeOutFrames"/>. <c>null</c> is the frame length.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? FadeOutSec { get; } = FadeOutSec;

    /// <summary>duration-neutral whips at the clip's own edges — a horizontal slide and a horizontal Gaussian blur over its first or last frames, from the compile's whip seams. <c>null</c> is none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ClipWhip>? Whips { get; } = Whips;

    /// <summary>
    /// The clip's own program audio: <c>"muted"</c> contributes none of the source's sound, <c>"mix"</c> (and absent)
    /// lets it play. <c>null</c> is <c>"mix"</c>, so a document without the field serializes and renders exactly as before.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Audio { get; } = Audio;
}

/// <summary>
/// A media clip's picture transform (P5). Every channel is a <see cref="Keyframed{T}"/> number so a
/// move, a zoom or a fade can be animated; a <c>null</c> channel is its identity value.
/// </summary>
/// <param name="PositionX">Horizontal offset of the clip's centre from the canvas centre, as a fraction of the canvas WIDTH (0 = centred, 0.5 = right edge at the centre). Range [-2, 2].</param>
/// <param name="PositionY">Vertical offset, as a fraction of the canvas HEIGHT, positive = down. Range [-2, 2].</param>
/// <param name="Scale">Uniform scale relative to the fitted size (1 = fitted). Range (0, 8].</param>
/// <param name="Rotation">Rotation about the clip's centre, degrees, positive = clockwise. Range [-360, 360].</param>
/// <param name="Opacity">Opacity, 0..1 (1 = opaque).</param>
/// <param name="ScaleY">Vertical scale, range (0, 8]. Absent = the same as <paramref name="Scale"/> (uniform); when present, <paramref name="Scale"/> is the horizontal scale.</param>
public sealed record ClipTransform(
    Keyframed<double>? PositionX = null,
    Keyframed<double>? PositionY = null,
    Keyframed<double>? Scale = null,
    Keyframed<double>? Rotation = null,
    Keyframed<double>? Opacity = null,
    Keyframed<double>? ScaleY = null)
{
    /// <summary>Vertical scale; <c>null</c> means "same as <see cref="Scale"/>".</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Keyframed<double>? ScaleY { get; } = ScaleY;

    public Keyframed<double>? PositionX { get; } = PositionX;

    public Keyframed<double>? PositionY { get; } = PositionY;

    public Keyframed<double>? Scale { get; } = Scale;

    public Keyframed<double>? Rotation { get; } = Rotation;

    public Keyframed<double>? Opacity { get; } = Opacity;
}

/// <summary>
/// A static crop of a media clip's source picture (P5), each edge a fraction of the source's own
/// dimension in [0, 1). <c>Left + Right</c> and <c>Top + Bottom</c> must each stay below 1.
/// </summary>
public sealed record ClipCrop(double Left = 0, double Top = 0, double Right = 0, double Bottom = 0)
{
    public double Left { get; } = Left;

    public double Top { get; } = Top;

    public double Right { get; } = Right;

    public double Bottom { get; } = Bottom;
}

/// <summary>
/// A title/text clip with formatting.
/// </summary>
public record TitleClip(
    Guid Id,
    string Name,
    long RecordIn,
    long RecordOut,
    string Text,
    double FontSize = 48,
    string FontFamily = "Arial",
    string Color = "#FFFFFF",
    bool Enabled = true,
    Provenance? Provenance = null,
    string? Template = null,
    string? Position = null,
    ClipTransform? Transform = null,
    TitleBox? Box = null,
    string? SizePolicy = null,
    double? LegibilityFloor = null,
    TitleBand? Band = null,
    string? Subtext = null,
    int? FadeMs = null
) : Item(Id, Name, RecordIn, RecordOut, Provenance)
{
    /// <summary>
    /// N2: the band a compile-drawn title sits in and its text height. Set, the title is drawn as the render plan draws a graphic:
    /// the accent box (<see cref="Box"/>, its width and height percentages) inside the band, the text centred in it, the
    /// subtext under it. <c>null</c> keeps every other title field's own rendering.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TitleBand? Band { get; } = Band;

    /// <summary>N2: the second, smaller line under the text (a band title only). <c>null</c> is none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Subtext { get; } = Subtext;

    /// <summary>N2: the text fades in and out over this many milliseconds, 0..5000 (a band title only). <c>null</c> is no fade.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? FadeMs { get; } = FadeMs;

    /// <summary>C2: the box behind the text. <c>null</c> is none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TitleBox? Box { get; } = Box;

    /// <summary>C2: how the text size is chosen (<see cref="EditTimelineValidator.TitleSizePolicies"/>). <c>null</c> is <c>fixed</c>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SizePolicy { get; } = SizePolicy;

    /// <summary>C2: the smallest legible text height as a fraction of the canvas height, 0..0.2. <c>null</c> is no floor.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? LegibilityFloor { get; } = LegibilityFloor;

    /// <summary>Free move/scale/rotate/opacity around the title's own anchor; <c>null</c> keeps today's drawtext line.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ClipTransform? Transform { get; } = Transform;

    /// <summary>R10.5: where the title sits on a 3x3 pad (<see cref="EditTimelineValidator.TextPositions"/>); <c>null</c> is centred.</summary>
    public string? Position { get; } = Position;

    /// <summary>
    /// Title text content.
    /// </summary>
    public string Text { get; } = Text;

    /// <summary>P7: a title template from the closed catalogue (<see cref="EditTimelineValidator.TitleTemplates"/>); <c>null</c> is the plain centred title.</summary>
    public string? Template { get; } = Template;

    /// <summary>
    /// Font size in points.
    /// </summary>
    public double FontSize { get; } = FontSize;

    /// <summary>
    /// Font family name.
    /// </summary>
    public string FontFamily { get; } = FontFamily;

    /// <summary>
    /// Text color hex code.
    /// </summary>
    public string Color { get; } = Color;

    /// <summary>
    /// Whether this clip is enabled in the output.
    /// </summary>
    public bool Enabled { get; } = Enabled;
}

/// <summary>
/// A generated clip (bars, noise, color, etc).
/// </summary>
public record GeneratorClip(
    Guid Id,
    string Name,
    long RecordIn,
    long RecordOut,
    string GeneratorType,
    Dictionary<string, object>? GeneratorConfig = null,
    bool Enabled = true,
    Provenance? Provenance = null,
    Keyframed<double>? Opacity = null,
    string? Purpose = null
) : Item(Id, Name, RecordIn, RecordOut, Provenance)
{
    /// <summary>C2: why the clip is there (<see cref="EditTimelineValidator.PurposeWords"/>). <c>null</c> is none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Purpose { get; } = Purpose;

    /// <summary>C2: opacity 0..1 over the clip's frames (a flash or tint fades with it). <c>null</c> is opaque.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Keyframed<double>? Opacity { get; } = Opacity;

    /// <summary>
    /// Type of generated content (e.g., "bars", "noise", "color").
    /// </summary>
    public string GeneratorType { get; } = GeneratorType;

    /// <summary>
    /// Configuration specific to the generator type.
    /// </summary>
    public Dictionary<string, object>? GeneratorConfig { get; } = GeneratorConfig;

    /// <summary>
    /// Whether this clip is enabled in the output.
    /// </summary>
    public bool Enabled { get; } = Enabled;
}

/// <summary>
/// An insert clip for placing assets or composed content.
/// </summary>
public record InsertClip(
    Guid Id,
    string Name,
    long RecordIn,
    long RecordOut,
    AssetRef? AssetRef = null,
    Keyframed<QuadCorners>? Quad = null,
    bool Enabled = true,
    Provenance? Provenance = null,
    ChromaKeyer? Matte = null,
    InsertSurface? Surface = null,
    InsertReflections? Reflections = null,
    IReadOnlyList<InsertPlate>? Plates = null,
    InsertContentFitShape? ContentFit = null,
    string? ContentDips = null,
    InsertIntent? InsertIntent = null,
    string? ContentFill = null
) : Item(Id, Name, RecordIn, RecordOut, Provenance)
{
    /// <summary>
    /// A solid colour (<c>#RRGGBB</c>) the insert shows instead of a file: the screen a plate guard darkens where no content can follow
    /// the plate, pinned and matted exactly as file content is. Never with <see cref="AssetRef"/>. <c>null</c> shows the asset.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ContentFill { get; } = ContentFill;

    /// <summary>
    /// The insert as intent (which analysed screen takes which content), resolved to geometry at render time.
    /// An alternative to explicit geometry — never both. <c>null</c> (the only value on every document written
    /// before this field existed) is byte-identical.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public InsertIntent? InsertIntent { get; } = InsertIntent;
    /// <summary>C2: the surface the insert is pinned to. <c>null</c> is the flat quad.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public InsertSurface? Surface { get; } = Surface;

    /// <summary>C2: how the content is shaped to the plate before the warp. <c>null</c> warps the content's whole frame.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public InsertContentFitShape? ContentFit { get; } = ContentFit;

    /// <summary>
    /// The compile's treatment of near-black stretches in this insert's video content: <c>Freeze</c> holds the
    /// last good frame across each dip, <c>Cut</c> removes them. The render derives the same video-only copy
    /// with the compile's own thresholds before compositing. <c>null</c> composites the content as it is.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ContentDips { get; } = ContentDips;

    /// <summary>C2: reflections on the insert. <c>null</c> is none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public InsertReflections? Reflections { get; } = Reflections;

    /// <summary>C2: extra plates composited with the main one (at most <see cref="EditTimelineValidator.MaxInsertPlates"/>). <c>null</c>/empty is none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<InsertPlate>? Plates { get; } = Plates;

    /// <summary>
    /// Reference to an inserted asset.
    /// </summary>
    public AssetRef? AssetRef { get; } = AssetRef;

    /// <summary>P7: the matte parameters — the insert is keyed against the base with these before it is pinned. <c>null</c> is an opaque insert.</summary>
    public ChromaKeyer? Matte { get; } = Matte;

    /// <summary>
    /// Tracked corner-pin quad (keyframed over tracked frames), if this insert is corner-pinned.
    /// </summary>
    public Keyframed<QuadCorners>? Quad { get; } = Quad;

    /// <summary>
    /// Whether this clip is enabled in the output.
    /// </summary>
    public bool Enabled { get; } = Enabled;
}

/// <summary>
/// A caption/subtitle clip with language support.
/// </summary>
public record Caption(
    Guid Id,
    string Name,
    long RecordIn,
    long RecordOut,
    string Text,
    string Language = "en",
    bool Enabled = true,
    Provenance? Provenance = null,
    string? Look = null,
    string? Position = null,
    string? Style = null,
    int? FontSizePx = null,
    string? FontColor = null,
    string? BoxColor = null,
    int? BoxX = null,
    int? BoxY = null,
    int? BoxW = null,
    int? BoxH = null,
    int? TextPadX = null,
    string? Highlight = null,
    string? HighlightColor = null,
    string? Font = null
) : Item(Id, Name, RecordIn, RecordOut, Provenance)
{
    /// <summary>R09.6: the burn-in look (<see cref="EditTimelineValidator.CaptionLooks"/>); <c>null</c> is the clean look.</summary>
    public string? Look { get; } = Look;

    /// <summary>R09.6: where the caption sits on a 3x3 pad (<see cref="EditTimelineValidator.TextPositions"/>); <c>null</c> is bottom centre.</summary>
    public string? Position { get; } = Position;

    /// <summary>N16: the compile's caption style word; set together with the drawn geometry, it is laid exactly as the compile drew it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Style { get; } = Style;

    /// <summary>N16: the compile's resolved font size in pixels.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? FontSizePx { get; } = FontSizePx;

    /// <summary>N16: the compile's resolved text colour.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? FontColor { get; } = FontColor;

    /// <summary>N16: the compile's resolved box colour, or <c>none</c>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BoxColor { get; } = BoxColor;

    /// <summary>N16: the compile's resolved band rectangle, in canvas pixels.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? BoxX { get; } = BoxX;

    /// <summary>N16: the band's top edge, in canvas pixels.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? BoxY { get; } = BoxY;

    /// <summary>N16: the band's width, in canvas pixels.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? BoxW { get; } = BoxW;

    /// <summary>N16: the band's height, in canvas pixels.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? BoxH { get; } = BoxH;

    /// <summary>N16: the compile's text inset from the band's left edge for a karaoke cue, in canvas pixels.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? TextPadX { get; } = TextPadX;

    /// <summary>the spoken prefix a karaoke cue highlights over its text, as the compile drew it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Highlight { get; } = Highlight;

    /// <summary>the compile's resolved karaoke highlight colour, or <c>null</c> when the compile had no highlight.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? HighlightColor { get; } = HighlightColor;

    /// <summary>the caption font the compile resolved, as a <c>CaptionFont</c> word; <c>null</c> keeps the render's own font.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Font { get; } = Font;

    /// <summary>
    /// Caption text content.
    /// </summary>
    public string Text { get; } = Text;

    /// <summary>
    /// Language code (e.g., "en", "es", "fr").
    /// </summary>
    public string Language { get; } = Language;

    /// <summary>
    /// Whether this caption is enabled in the output.
    /// </summary>
    public bool Enabled { get; } = Enabled;
}

/// <summary>
/// A transition effect between clips.
/// </summary>
public record Transition(
    Guid Id,
    string Name,
    long RecordIn,
    long RecordOut,
    string TransitionType,
    string Easing = "linear",
    bool Enabled = true,
    Provenance? Provenance = null,
    string? AudioRamp = null
) : Item(Id, Name, RecordIn, RecordOut, Provenance)
{
    /// <summary>C2: the audio ramp across the seam (<see cref="EditTimelineValidator.SeamAudioWords"/>). <c>null</c> is none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AudioRamp { get; } = AudioRamp;

    /// <summary>
    /// Type of transition (e.g., "dissolve", "fade", "wipe").
    /// </summary>
    public string TransitionType { get; } = TransitionType;

    /// <summary>
    /// Easing function for the transition.
    /// </summary>
    public string Easing { get; } = Easing;

    /// <summary>
    /// Whether this transition is enabled.
    /// </summary>
    public bool Enabled { get; } = Enabled;
}

/// <summary>
/// A point in source-frame coordinates, used by <see cref="QuadCorners"/>.
/// </summary>
public record QuadPoint(double X, double Y);

/// <summary>
/// The four corner points of a (possibly non-planar) quad, corner-pinning an insert onto a
/// tracked region of the source video.
/// </summary>
public record QuadCorners(
    QuadPoint TopLeft,
    QuadPoint TopRight,
    QuadPoint BottomRight,
    QuadPoint BottomLeft);

/// <summary>
/// P8: a compound clip — plays the <see cref="EditSequence"/> named by <see cref="SequenceId"/>
/// (from <see cref="EditTimeline.Sequences"/>) from sequence frame <see cref="SourceIn"/> for its
/// span. The renderer and the preview FLATTEN it (<see cref="TimelineFlattener"/>): the sequence's
/// tracks are laid over the clip's span, so nothing downstream knows nesting exists.
/// </summary>
public record CompoundClip(
    Guid Id,
    string Name,
    long RecordIn,
    long RecordOut,
    Guid SequenceId,
    long SourceIn = 0,
    bool Enabled = true,
    Provenance? Provenance = null
) : Item(Id, Name, RecordIn, RecordOut, Provenance)
{
    /// <summary>The sequence this clip plays; must exist in the document's <c>sequences</c>.</summary>
    public Guid SequenceId { get; } = SequenceId;

    /// <summary>Offset into the sequence, in frames.</summary>
    public long SourceIn { get; } = SourceIn;

    /// <summary>Whether this clip is enabled in the output.</summary>
    public bool Enabled { get; } = Enabled;
}

/// <summary>
/// P8: a multicam clip — several synchronised <see cref="Angles"/> of the same moment, one of which
/// plays at any time: <see cref="ActiveAngleId"/> from the clip's start, then each <see cref="Cuts"/>
/// entry switches at its frame. Flattened into plain media clips by <see cref="TimelineFlattener"/>.
/// </summary>
public record MulticamClip(
    Guid Id,
    string Name,
    long RecordIn,
    long RecordOut,
    IReadOnlyList<MulticamAngle> Angles,
    Guid ActiveAngleId,
    IReadOnlyList<MulticamCut>? Cuts = null,
    long SourceIn = 0,
    bool Enabled = true,
    Provenance? Provenance = null,
    Keyframed<double>? GainDb = null,
    string? AudioSource = null
) : Item(Id, Name, RecordIn, RecordOut, Provenance)
{
    /// <summary>R08.2: whose sound the clip plays: <c>program</c> (absent; the first angle), an angle id of this clip, or <c>none</c>.</summary>
    public string? AudioSource { get; } = AudioSource;

    /// <summary>The synchronised angles (1..<see cref="EditTimelineValidator.MaxMulticamAngles"/>), each with its own source and sync offset.</summary>
    public IReadOnlyList<MulticamAngle> Angles { get; } = Angles;

    /// <summary>The angle playing from <c>recordIn</c> until the first cut.</summary>
    public Guid ActiveAngleId { get; } = ActiveAngleId;

    /// <summary>Angle switches in strictly increasing frame order, each strictly inside the span. <c>null</c>/empty is no switch.</summary>
    public IReadOnlyList<MulticamCut>? Cuts { get; } = Cuts;

    /// <summary>Offset into the synchronised multicam source, in frames.</summary>
    public long SourceIn { get; } = SourceIn;

    /// <summary>Whether this clip is enabled in the output.</summary>
    public bool Enabled { get; } = Enabled;

    /// <summary>Clip gain in dB for the active angle's audio, like <see cref="MediaClip.GainDb"/>.</summary>
    public Keyframed<double>? GainDb { get; } = GainDb;
}

/// <summary>
/// P7: an adjustment clip — a grade and effects applied to everything composited BELOW it on the
/// program for its span. It reads no source of its own.
/// </summary>
public record AdjustmentClip(
    Guid Id,
    string Name = "AdjustmentClip",
    long RecordIn = 0,
    long RecordOut = 0,
    Provenance? Provenance = null,
    GradeStack? Grade = null,
    IReadOnlyList<ClipEffect>? Effects = null,
    bool Enabled = true
) : Item(Id, Name, RecordIn, RecordOut, Provenance)
{
    /// <summary>The grade applied to the layers below.</summary>
    public GradeStack? Grade { get; } = Grade;

    /// <summary>Effects from the closed catalogue, applied after the grade.</summary>
    public IReadOnlyList<ClipEffect>? Effects { get; } = Effects;

    /// <summary>Whether this adjustment is applied in the output.</summary>
    public bool Enabled { get; } = Enabled;
}
