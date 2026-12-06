using System.ComponentModel;
using System.Text.Json.Serialization;

namespace ReelBolt.Inference.Api.Services.Assistant;

/// <summary>A kept window of a picture layer, as fractions of the layer's own bitmap measured from its top-left.</summary>
public sealed record PictureOpCrop(double X, double Y, double W, double H);

/// <summary>A text shadow: a CSS colour, the blur radius and the offset in pixels.</summary>
public sealed record PictureOpShadow(string Color, double Blur, double OffsetX, double OffsetY);

/// <summary>
/// One step of an <c>ApplyPictureOps</c> batch. <see cref="Op"/> picks the step; every other field is optional and
/// only the ones that step reads matter. Layers are addressed by their NAME (<see cref="Layer"/>), never by id.
/// </summary>
public sealed record PictureOp(
    [property: Description("setCanvas, addText, editLayer, deleteLayer or reorder.")] string Op,
    [property: Description("The layer's name as DescribePictureDocument shows it. For addText it is the NEW layer's name (default: its first words). Must name exactly one layer.")] string? Layer = null,
    [property: Description("editLayer only: the layer's new name.")] string? Rename = null,
    [property: Description("addText: the words (required). editLayer on a text layer: the new words.")] string? Text = null,
    string? FontFamily = null,
    [property: Description("Text only: 8 to 600.")] double? FontSize = null,
    [property: Description("Text only: 100 to 900.")] int? FontWeight = null,
    [property: Description("Text only: a CSS colour.")] string? Color = null,
    [property: Description("Text only: left, center or right.")] string? Align = null,
    string? StrokeColor = null,
    [property: Description("Text only: outline width 0 to 64 (0 removes it).")] double? StrokeWidth = null,
    [property: Description("Canvas pixels of the layer's left edge.")] double? X = null,
    [property: Description("Canvas pixels of the layer's top edge.")] double? Y = null,
    [property: Description("Uniform size multiplier of the layer's own pixels (1 = natural size).")] double? Scale = null,
    [property: Description("editLayer: width on the canvas in pixels (picture layers); setCanvas: the canvas width, with height.")] double? Width = null,
    [property: Description("setCanvas only: the canvas height, with width.")] double? Height = null,
    [property: Description("Degrees clockwise about the layer's centre.")] double? Rotation = null,
    bool? FlipX = null,
    bool? FlipY = null,
    bool? Visible = null,
    bool? Locked = null,
    [property: Description("0 to 1.")] double? Opacity = null,
    [property: Description("normal, multiply, screen, overlay, darken, lighten, soft-light, hard-light or difference.")] string? BlendMode = null,
    [property: Description("background, subject or overlay.")] string? Role = null,
    [property: Description("Stacking position, 1 = at the very back. Used by editLayer, addText and reorder.")] int? Position = null,
    [property: Description("editLayer on a picture layer: the kept window as fractions of its bitmap; {x:0,y:0,w:1,h:1} removes the crop.")] PictureOpCrop? Crop = null,
    [property: Description("setCanvas: a CSS colour, or an empty string to clear it.")] string? BackgroundColor = null,
    [property: Description("setCanvas: the picture's new name.")] string? Name = null,
    [property: Description("Text only: line height as a multiple of the font size.")] double? LineHeight = null,
    [property: Description("Text only: extra space between letters in pixels.")] double? LetterSpacing = null,
    [property: Description("Text only: show the words in capitals.")] bool? Uppercase = null,
    [property: Description("addText only: the width in pixels at which the words wrap.")] double? MaxWidth = null,
    [property: Description("addText only: the text shadow.")] PictureOpShadow? Shadow = null);

/// <summary>What one step of the batch did.</summary>
public sealed record PictureOpResult(int Index, string Op, string? Layer, string Summary);

/// <summary>The outcome of one <c>ApplyPictureOps</c> batch: a receipt, or the refusal that left the picture untouched.</summary>
public sealed record PictureOpsOutcome(
    string? Error,
    string? Code,
    int? Revision,
    int? PreviousRevision,
    int OpCount,
    IReadOnlyList<PictureOpResult> Results,
    IReadOnlyList<PictureOp> Inverse,
    IReadOnlyList<string> Irreversible)
{
    [JsonIgnore]
    public bool Ok => Error is null;

    public static PictureOpsOutcome Refused(string error, string? code = null, int? revision = null) =>
        new(error, code, revision, null, 0, [], [], []);
}
