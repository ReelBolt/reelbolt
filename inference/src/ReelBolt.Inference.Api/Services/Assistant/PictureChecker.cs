using System.Globalization;
using System.Text.Json;
using ReelBolt.Inference.Api.Controllers;
using ReelBolt.Inference.Api.Controllers.Dto;
using ReelBolt.Shared.Data.Models;

namespace ReelBolt.Inference.Api.Services.Assistant;

/// <summary>One thing wrong or risky about one layer: the layer's NAME, a stable issue code and a plain sentence.</summary>
public sealed record PictureFinding(string Layer, string Issue, string Detail);

/// <summary>The canvas and layer facts a check was made from, and what it found.</summary>
public sealed record PictureCheckReport(
    int CanvasWidth,
    int CanvasHeight,
    string Background,
    int Revision,
    int LayerCount,
    int VisibleLayerCount,
    IReadOnlyList<PictureFinding> Findings,
    int FindingsNotShown);

/// <summary>
/// The structural check of a picture: no model call and no pixels read. It measures every layer's box against the
/// canvas and flags what an editor would see at a glance. Sizes are estimates (text is measured from its font size,
/// not rendered), and contrast is judged against the canvas background colour only, not against a photograph.
/// </summary>
public static class PictureChecker
{
    public const int MaxFindings = 40;

    private const double TinyTextShare = 0.02;
    private const double MinContrast = 3.0;
    private const double AverageGlyphWidth = 0.55;
    private const double MostlyOffShare = 0.5;

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    public static PictureCheckReport Check(EditImageDocument document, int canvasWidth, int canvasHeight)
    {
        List<EditImageLayer> layers = [.. document.Layers.Where(l => l.DeletedAt is null).OrderBy(l => l.ZOrder).ThenBy(l => l.Id)];
        List<PictureFinding> findings = [];
        double shortSide = Math.Min(canvasWidth, canvasHeight);

        if (layers.Count == 0)
            findings.Add(new PictureFinding("(picture)", "noLayers", "The picture has no layers."));

        foreach (IGrouping<string, EditImageLayer> group in layers.GroupBy(l => l.Label.Trim(), StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
        {
            findings.Add(new PictureFinding(
                group.First().Label, "duplicateName", $"{group.Count()} layers share this name, so a batch cannot address it; rename them."));
        }

        foreach (EditImageLayer layer in layers)
        {
            EditImageLayerTransformDto t = EditImageDocumentSupport.ReadTransform(layer.TransformJson);
            TextContentDto? text = layer.Kind == EditImageLayerKind.Text && layer.ContentJson is { } json ? TryReadText(json) : null;

            if (!layer.Visible)
                findings.Add(new PictureFinding(layer.Label, "hidden", "The layer is hidden."));
            if (layer.Opacity <= 0.01)
                findings.Add(new PictureFinding(layer.Label, "zeroOpacity", "The layer's opacity is 0, so it cannot be seen."));

            if (layer.Kind == EditImageLayerKind.Text)
            {
                if (text is null || string.IsNullOrWhiteSpace(text.Text))
                    findings.Add(new PictureFinding(layer.Label, "emptyText", "The text layer has no words."));
            }
            else if (string.IsNullOrEmpty(layer.StorageKey) || HasNoCropArea(layer))
            {
                findings.Add(new PictureFinding(layer.Label, "emptyMatte", "The layer has no visible pixels (no stored image, or a crop window with no area)."));
            }

            (double width, double height)? size = SizeOf(layer, t, text);
            if (size is { } box && layer.Visible)
            {
                (double left, double top, double right, double bottom) = Bounds(t, box.width, box.height);
                double area = Math.Max(1, (right - left) * (bottom - top));
                double visibleWidth = Math.Max(0, Math.Min(right, canvasWidth) - Math.Max(left, 0));
                double visibleHeight = Math.Max(0, Math.Min(bottom, canvasHeight) - Math.Max(top, 0));
                double visibleShare = visibleWidth * visibleHeight / area;

                if (visibleShare <= 0)
                    findings.Add(new PictureFinding(layer.Label, "offCanvas", $"The layer lies entirely outside the {canvasWidth}x{canvasHeight} canvas."));
                else if (visibleShare < 0.98)
                {
                    string issue = text is not null && right > canvasWidth || text is not null && bottom > canvasHeight ? "textOverflowsCanvas" : "partlyOffCanvas";
                    string cut = visibleShare < MostlyOffShare ? "mostly" : "partly";
                    findings.Add(new PictureFinding(
                        layer.Label, issue, $"The layer is {cut} off the canvas: about {Math.Round(visibleShare * 100)}% of it shows."));
                }
            }

            if (text is not null && !string.IsNullOrWhiteSpace(text.Text))
            {
                double onCanvas = text.FontSize * t.Scale;
                if (onCanvas < shortSide * TinyTextShare)
                    findings.Add(new PictureFinding(layer.Label, "tinyText", $"The text is about {Math.Round(onCanvas)} px tall on a {canvasWidth}x{canvasHeight} canvas; it may be unreadable."));

                if (Luminance(text.Color) is { } textLuminance && Luminance(document.BackgroundColor) is { } backgroundLuminance)
                {
                    double ratio = (Math.Max(textLuminance, backgroundLuminance) + 0.05) / (Math.Min(textLuminance, backgroundLuminance) + 0.05);
                    if (ratio < MinContrast)
                        findings.Add(new PictureFinding(layer.Label, "lowContrast", $"The text colour has a contrast of {ratio:0.0}:1 against the canvas background ({document.BackgroundColor})."));
                }
            }
        }

        return new PictureCheckReport(
            canvasWidth,
            canvasHeight,
            document.BackgroundColor ?? "transparent",
            document.Revision,
            layers.Count,
            layers.Count(l => l.Visible),
            [.. findings.Take(MaxFindings)],
            Math.Max(0, findings.Count - MaxFindings));
    }

    private static bool HasNoCropArea(EditImageLayer layer)
    {
        if (layer.CropJson is not { } json)
            return false;
        try
        {
            EditImageLayerCropDto? crop = JsonSerializer.Deserialize<EditImageLayerCropDto>(json, Web);
            return crop is not null && (crop.W <= 0 || crop.H <= 0);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static (double width, double height)? SizeOf(EditImageLayer layer, EditImageLayerTransformDto t, TextContentDto? text)
    {
        if (text is not null)
        {
            string[] lines = (text.Text ?? string.Empty).Split('\n');
            double glyph = text.FontSize * AverageGlyphWidth;
            double natural = lines.Max(l => l.Length) * glyph;
            double width = text.MaxWidth is { } cap && cap > 0 ? Math.Min(natural, cap) : natural;
            int rows = text.MaxWidth is { } wrap && wrap > 0
                ? lines.Sum(l => Math.Max(1, (int)Math.Ceiling(l.Length * glyph / wrap)))
                : lines.Length;
            return (width * t.Scale, rows * text.FontSize * text.LineHeight * t.Scale);
        }

        if (layer.Width is not { } w || layer.Height is not { } h || w <= 0 || h <= 0)
            return null;

        double keptWidth = 1, keptHeight = 1;
        if (layer.CropJson is { } json)
        {
            try
            {
                EditImageLayerCropDto? crop = JsonSerializer.Deserialize<EditImageLayerCropDto>(json, Web);
                if (crop is not null)
                    (keptWidth, keptHeight) = (Math.Max(crop.W, 0), Math.Max(crop.H, 0));
            }
            catch (JsonException)
            {
                keptWidth = keptHeight = 1;
            }
        }

        return (w * keptWidth * t.Scale, h * keptHeight * t.Scale);
    }

    private static (double left, double top, double right, double bottom) Bounds(EditImageLayerTransformDto t, double width, double height)
    {
        if (Math.Abs(t.Rotation % 360) < 0.01)
            return (t.X, t.Y, t.X + width, t.Y + height);

        double radians = t.Rotation * Math.PI / 180;
        double cos = Math.Abs(Math.Cos(radians)), sin = Math.Abs(Math.Sin(radians));
        double boxWidth = width * cos + height * sin;
        double boxHeight = width * sin + height * cos;
        double centreX = t.X + width / 2, centreY = t.Y + height / 2;
        return (centreX - boxWidth / 2, centreY - boxHeight / 2, centreX + boxWidth / 2, centreY + boxHeight / 2);
    }

    private static double? Luminance(string? css)
    {
        if (string.IsNullOrWhiteSpace(css))
            return null;
        string hex = css.Trim().TrimStart('#');
        if (hex.Length == 3)
            hex = string.Concat(hex.Select(c => new string(c, 2)));
        if (hex.Length != 6 || !int.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int rgb))
            return null;

        static double Channel(int value)
        {
            double c = value / 255d;
            return c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }

        return 0.2126 * Channel((rgb >> 16) & 0xFF) + 0.7152 * Channel((rgb >> 8) & 0xFF) + 0.0722 * Channel(rgb & 0xFF);
    }

    private static TextContentDto? TryReadText(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<TextContentDto>(json, Web);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
