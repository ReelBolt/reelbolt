using System.Text.Json.Serialization;
using ReelBolt.Shared.Workflows;

namespace ReelBolt.Shared.Editing;

// C2 (shared-project-engine): the additive, identity-default fields the timeline renderer needs for parity
// with the render plan. Every one is optional and absent in an old document; none has a render stage here.
// schemaVersion stays 2: each is optional, an old reader ignores it, and annotations/intents are non-rendered.

/// <summary>A non-rendered intent on an item: why it is there, anchored to an offered id, so a re-cut can re-solve or drop it.</summary>
public sealed record ItemIntent(string Kind, string? AnchorId = null, string? Text = null)
{
    public string Kind { get; } = Kind;

    public string? AnchorId { get; } = AnchorId;

    public string? Text { get; } = Text;
}

/// <summary>Where in the SOURCE an annotation points: an offered id and/or a source index with a source frame range, so it survives re-cuts.</summary>
public sealed record AnnotationAnchor(string? OfferedId = null, int? SourceIndex = null, long? SourceInFrame = null, long? SourceOutFrame = null)
{
    public string? OfferedId { get; } = OfferedId;

    public int? SourceIndex { get; } = SourceIndex;

    public long? SourceInFrame { get; } = SourceInFrame;

    public long? SourceOutFrame { get; } = SourceOutFrame;
}

/// <summary>A source-anchored, non-rendered note on the timeline: a removed span and why, an intent, a note or a to-do.</summary>
public sealed record EditAnnotation(Guid Id, string Kind, AnnotationAnchor Anchor, string Text, string? ByRole = null)
{
    public Guid Id { get; } = Id;

    public string Kind { get; } = Kind;

    public AnnotationAnchor Anchor { get; } = Anchor;

    public string Text { get; } = Text;

    public string? ByRole { get; } = ByRole;
}

/// <summary>Variable speed across a clip: the rate runs from <see cref="FromRate"/> at recordIn to <see cref="ToRate"/> at recordOut along <see cref="Easing"/>. <c>playbackRate</c> stays the average the source-extent check uses.</summary>
public sealed record SpeedRamp(double FromRate, double ToRate, string Easing = "linear")
{
    public double FromRate { get; } = FromRate;

    public double ToRate { get; } = ToRate;

    public string Easing { get; } = Easing;
}

/// <summary>A border around a clip's picture: <see cref="Width"/> and <see cref="Radius"/> as fractions of the canvas width, <see cref="Color"/> #RRGGBB.</summary>
public sealed record ClipBorder(double Width, string Color = "#FFFFFF", double Radius = 0)
{
    public double Width { get; } = Width;

    public string Color { get; } = Color;

    public double Radius { get; } = Radius;
}

/// <summary>
/// The box behind a title's text: colour, opacity 0..1 and padding as a fraction of the canvas height. On a band title
/// (<see cref="TitleClip.Band"/>) the box is the compile's accent box, <see cref="WidthPct"/> percent of the band's width
/// (30..100, absent 82) by <see cref="HeightPct"/> percent of the canvas height (6..40, absent 16); opacity 0 draws no box.
/// </summary>
public sealed record TitleBox(string Color = "#000000", double Opacity = 0.6, double Padding = 0.02, int? WidthPct = null, int? HeightPct = null)
{
    public string Color { get; } = Color;

    public double Opacity { get; } = Opacity;

    public double Padding { get; } = Padding;

    /// <summary>N2: the accent box width in percent of the band width, 30..100. <c>null</c> is 82.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? WidthPct { get; } = WidthPct;

    /// <summary>N2: the accent box height in percent of the canvas height, 6..40 (never taller than the band). <c>null</c> is 16.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? HeightPct { get; } = HeightPct;
}

/// <summary>
/// Where a band title is drawn: the band (X, Y, W, H as fractions of the canvas), the edge of it the box hugs
/// (<see cref="EditTimelineValidator.TitleBandEdges"/>), and the text height as a fraction of the canvas height (0.005..0.5).
/// </summary>
public sealed record TitleBand(double X, double Y, double W, double H, string Edge = "center", double TextHeight = 0.05)
{
    public double X { get; } = X;

    public double Y { get; } = Y;

    public double W { get; } = W;

    public double H { get; } = H;

    public string Edge { get; } = Edge;

    public double TextHeight { get; } = TextHeight;
}

/// <summary>One tracked frame of a mesh surface: the control grid in canvas fractions, row-major, relative to the insert's own first frame.</summary>
public sealed record InsertSurfaceFrame(long Frame, IReadOnlyList<QuadPoint> Points)
{
    public long Frame { get; } = Frame;

    public IReadOnlyList<QuadPoint> Points { get; } = Points;
}

/// <summary>
/// The surface an insert is pinned to: <c>flat</c> (the quad) or <c>mesh</c> (Columns x Rows points in canvas fractions, row-major).
/// <paramref name="Frames"/> holds every tracked frame's grid when the surface moves; <c>null</c> uses <paramref name="Points"/> for the whole window.
/// </summary>
public sealed record InsertSurface(
    string Kind = "flat",
    int Columns = 0,
    int Rows = 0,
    IReadOnlyList<QuadPoint>? Points = null,
    IReadOnlyList<InsertSurfaceFrame>? Frames = null)
{
    public string Kind { get; } = Kind;

    public int Columns { get; } = Columns;

    public int Rows { get; } = Rows;

    public IReadOnlyList<QuadPoint>? Points { get; } = Points;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<InsertSurfaceFrame>? Frames { get; } = Frames;
}

/// <summary>
/// An insert expressed as INTENT rather than geometry: which analysed media's tracked screen (<see cref="RegionId"/>)
/// receives which content (<see cref="Content"/>), and how the engine should composite it. The document carries no
/// quad, mesh or matte numbers; the render resolves them through the engine's one screen-insert resolver, so a curved
/// plate comes out curved and the resolution — not this block — is what the region cache is keyed on.
/// <para>
/// <see cref="MediaRef"/> is the same media reference the insert-regions reader lists a source by
/// (<c>&lt;guid&gt;</c> or <c>ProjectFile:&lt;guid&gt;</c> / <c>StepResult:&lt;guid&gt;</c>). <see cref="Surface"/>,
/// <see cref="Matte"/> and <see cref="Reflections"/> are closed words; the numeric knobs mirror the compile's own
/// configuration and default to its values. A flat or ignored value is a defect: the intent must reproduce the
/// compile's resolved insert for that region.
/// </para>
/// </summary>
public sealed record InsertIntent(
    string MediaRef,
    string RegionId,
    InsertContentRef Content,
    string Surface = "auto",
    string Matte = "inherit",
    string Reflections = "inherit",
    string? Fit = null,
    double Overscan = 0.02,
    int? SourceIndex = null,
    double MinConfidence = 0.5,
    int MaxMeshCells = 24,
    double MeshTolerancePx = 0.6,
    double MinCurvature = 0.01)
{
    public string MediaRef { get; } = MediaRef;

    public string RegionId { get; } = RegionId;

    public InsertContentRef Content { get; } = Content;

    public string Surface { get; } = Surface;

    public string Matte { get; } = Matte;

    public string Reflections { get; } = Reflections;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Fit { get; } = Fit;

    public double Overscan { get; } = Overscan;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? SourceIndex { get; } = SourceIndex;

    public double MinConfidence { get; } = MinConfidence;

    public int MaxMeshCells { get; } = MaxMeshCells;

    public double MeshTolerancePx { get; } = MeshTolerancePx;

    public double MinCurvature { get; } = MinCurvature;
}

/// <summary>
/// How insert content is shaped to its plate before the warp: pad to the target box (<c>contain</c>) or crop to it
/// (<c>cover</c>), then the compile's matted overscan pad when <paramref name="Overscan"/> is above 0.
/// </summary>
public sealed record InsertContentFitShape(int TargetWidth, int TargetHeight, string Mode = "contain", double Overscan = 0)
{
    public int TargetWidth { get; } = TargetWidth;

    public int TargetHeight { get; } = TargetHeight;

    public string Mode { get; } = Mode;

    public double Overscan { get; } = Overscan;
}

/// <summary>A reflection of the surroundings on an insert: strength and blur, each 0..1.</summary>
public sealed record InsertReflections(double Strength = 0.3, double Blur = 0.2)
{
    public double Strength { get; } = Strength;

    public double Blur { get; } = Blur;
}

/// <summary>
/// The fade at the start and the end of the whole finished program, picture and sound apart (milliseconds, 0 is none), and the colour the picture
/// fades from and to (<c>black</c> or <c>white</c>). The picture fade is the last picture stage, over titles and overlays; the sound fade is the last
/// sound stage, before the loudness target.
/// </summary>
public sealed record ProgramFades(double VideoInMs = 0, double VideoOutMs = 0, double AudioInMs = 0, double AudioOutMs = 0, string Color = "black")
{
    /// <summary>The longest fade, in milliseconds.</summary>
    public const double MaxMs = 600_000;

    public double VideoInMs { get; } = VideoInMs;

    public double VideoOutMs { get; } = VideoOutMs;

    public double AudioInMs { get; } = AudioInMs;

    public double AudioOutMs { get; } = AudioOutMs;

    public string Color { get; } = Color;
}

/// <summary>Program-level intent in the settings: the loudness target word and the default seam transition word. Render settings, not items.</summary>
public sealed record ProgramIntent(
    string? Loudness = null,
    string? Transition = null,
    string? VoiceOverMode = null,
    string? DuckDepth = null,
    string? DuckRamp = null,
    int? TransitionFrames = null,
    string? SeamAudio = null,
    ProgramGrade? Grade = null,
    ProgramFades? Fades = null,
    string? AudioLayout = null)
{
    /// <summary>The channel layout of the delivered sound (<see cref="ProgramAudioLayout"/>): mono, stereo or 5.1. <c>null</c> is stereo.</summary>
    public string? AudioLayout { get; } = AudioLayout;

    /// <summary>The start and end fades of the whole program, picture and sound. <c>null</c> is none.</summary>
    public ProgramFades? Fades { get; } = Fades;

    /// <summary>A whole-program grade in words (the colour-grade plan's own vocabulary), no nodes. <c>null</c> is no program grade.</summary>
    public ProgramGrade? Grade { get; } = Grade;

    /// <summary>Voice-over mode word: overMusic, duckDialogue or replaceDialogue.</summary>
    public string? VoiceOverMode { get; } = VoiceOverMode;

    /// <summary>How deep the duck goes: light, medium or deep.</summary>
    public string? DuckDepth { get; } = DuckDepth;

    /// <summary>How fast the duck ramps: fast, medium or slow.</summary>
    public string? DuckRamp { get; } = DuckRamp;

    /// <summary>Default seam transition length in frames (1..120).</summary>
    public int? TransitionFrames { get; } = TransitionFrames;

    /// <summary>Audio at a seam: none, crossfade or dipToSilence.</summary>
    public string? SeamAudio { get; } = SeamAudio;

    public string? Loudness { get; } = Loudness;

    public string? Transition { get; } = Transition;
}

/// <summary>One extra plate on an insert: its own asset and tracked quad, composited with the clip's main plate.</summary>
public sealed record InsertPlate(AssetRef? AssetRef = null, Keyframed<QuadCorners>? Quad = null)
{
    public AssetRef? AssetRef { get; } = AssetRef;

    public Keyframed<QuadCorners>? Quad { get; } = Quad;
}

/// <summary>
/// A media clip shown as an overlay on the picture below: form (card or pictureInPicture), pad anchor, size as a fraction of the safe width, opacity 0..1 and an audio word (keep, mute or duck).
/// <see cref="SafeMargin"/> (0..0.15) is the fraction of the canvas kept clear around an inset; absent is 0.04 and the inset is placed as before. Present, the inset is
/// placed exactly as the compile places one: its picture is fitted into the box, and a clip border is drawn around the box, outside the picture.
/// </summary>
public sealed record MediaOverlay(string Form, string Anchor = "bottomRight", double Size = 0.3, double Opacity = 1, string Audio = "mute", double? SafeMargin = null, OverlayBox? Box = null)
{
    public string Form { get; } = Form;

    public string Anchor { get; } = Anchor;

    public double Size { get; } = Size;

    public double Opacity { get; } = Opacity;

    public string Audio { get; } = Audio;

    /// <summary>The fraction of the canvas kept clear around an inset, 0..0.15. <c>null</c> is 0.04 with the earlier placement.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? SafeMargin { get; } = SafeMargin;

    /// <summary>The exact rectangle the content is scaled into, as fractions of the canvas. When set it replaces <see cref="Anchor"/>, <see cref="Size"/> and <see cref="SafeMargin"/> in placing the overlay.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public OverlayBox? Box { get; } = Box;
}

/// <summary>A rectangle on the canvas: its top-left corner and its size, each as a fraction of the canvas width or height (<see cref="Width"/> and <see cref="Height"/> above 0, the rectangle inside the canvas).</summary>
public sealed record OverlayBox(double X, double Y, double Width, double Height)
{
    public double X { get; } = X;

    public double Y { get; } = Y;

    public double Width { get; } = Width;

    public double Height { get; } = Height;
}

/// <summary>A whole-program grade in the colour-grade plan's words: look, strength, shadow tone and highlight tone. The render maps each word to its own first-party parameters.</summary>
public sealed record ProgramGrade(string Look = "none", string Strength = "normal", string ShadowTone = "neutral", string HighlightTone = "neutral")
{
    public string Look { get; } = Look;

    public string Strength { get; } = Strength;

    public string ShadowTone { get; } = ShadowTone;

    public string HighlightTone { get; } = HighlightTone;
}
