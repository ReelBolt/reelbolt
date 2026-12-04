using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;

namespace ReelBolt.WorkflowEngine.Services.Video.Timeline.Translators;

/// <summary>
/// The graphics family: a drawn overlay (title, lower third, callout, tag) is an <c>AddTitle</c> with its kind as a word;
/// a rendered-asset overlay is an <c>AddGraphicAsset</c> naming the placement.
/// </summary>
public static class GraphicsTranslator
{
    public static TranslationResult Translate(TranslatorAuthor author, IReadOnlyList<ResolvedOverlay>? overlays)
    {
        List<TimelineAction> actions = [];
        foreach (ResolvedOverlay overlay in overlays ?? [])
        {
            if (overlay.RenderedAssetLocalPath is not null)
            {
                actions.Add(TranslatorSupport.Make(
                    author, TimelineActionKind.AddGraphicAsset, [overlay.PlacementId],
                    TranslatorSupport.WordsOf(("kind", overlay.Kind), ("emphasis", overlay.Emphasis))));
                continue;
            }

            string text = string.IsNullOrWhiteSpace(overlay.SanitizedSubtext)
                ? overlay.SanitizedText
                : overlay.SanitizedText + " - " + overlay.SanitizedSubtext;
            actions.Add(TranslatorSupport.Make(
                author, TimelineActionKind.AddTitle, [overlay.PlacementId],
                TranslatorSupport.WordsOf(("kind", overlay.Kind), ("emphasis", overlay.Emphasis)), text));
        }

        return new TranslationResult(actions, []);
    }

    private static readonly IReadOnlyDictionary<string, string> NamedColors = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["white"] = "#FFFFFF",
        ["black"] = "#000000",
        ["yellow"] = "#FFFF00",
    };

    /// <summary>
    /// How the compile draws each drawn overlay on a <paramref name="width"/> x <paramref name="height"/> canvas, as a title look: the
    /// same font size (<see cref="DrawtextFilterBuilder.ComputeFontSize(int, int, string, double?, double)"/>, as a fraction of the height),
    /// colours, accent box size, band and edge, and fade. One per placement (the first wins); a rendered asset or a colour outside the
    /// compile's allowlist has none.
    /// </summary>
    public static IReadOnlyList<(string PlacementId, AnchorTitleLook Look)> TitleLooks(
        IReadOnlyList<ResolvedOverlay>? overlays, VideoCompileStepConfig config, int width, int height)
    {
        List<(string, AnchorTitleLook)> looks = [];
        if (width <= 0 || height <= 0) return looks;
        HashSet<string> seen = new(StringComparer.Ordinal);
        string? color = HexOf(config.OverlayFontColor);
        TitleBox? box = BoxOf(config.OverlayBoxColor, config.OverlayBoxWidthPct, config.OverlayBoxHeightPct);
        if (color is null || box is null) return looks;
        foreach (ResolvedOverlay overlay in overlays ?? [])
        {
            if (overlay.IsAssetOverlay || overlay.SanitizedText.Length == 0 || overlay.PlacementId.Length == 0 || !seen.Add(overlay.PlacementId)) continue;
            // A look the document could not hold (a band title's text is capped) is left out: the graphic stays a plain title.
            if (overlay.SanitizedText.Length > EditTimelineValidator.MaxBandTextChars || overlay.SanitizedSubtext.Length > EditTimelineValidator.MaxBandTextChars) continue;
            int fontPx = DrawtextFilterBuilder.ComputeFontSize(height, config.OverlayFontSizePct, overlay.Emphasis, overlay.TextCapHeightPct, config.ClampedMinOverlayCapHeightPct);
            string edge = (overlay.Anchor switch { "Top" => "UpperThird", "Bottom" => "LowerThird", "Center" => "CenterBand", _ => overlay.PlacementRegion }) switch
            {
                "UpperThird" => "top",
                "LowerThird" => "bottom",
                _ => "center"
            };
            VideoAnalysisRect r = overlay.Rect;
            TitleBand band = new(r.X, r.Y, r.W, r.H, edge, fontPx / (double)height);
            looks.Add((overlay.PlacementId, new AnchorTitleLook(
                overlay.SanitizedText, overlay.SanitizedSubtext.Length > 0 ? overlay.SanitizedSubtext : null, color, box, band, Math.Max(0, config.OverlayFadeMs))));
        }

        return looks;
    }

    private static string? HexOf(string? color) =>
        color is null ? null
        : NamedColors.TryGetValue(color.Trim(), out string? hex) ? hex
        : System.Text.RegularExpressions.Regex.IsMatch(color.Trim(), "^#[0-9A-Fa-f]{6}$") ? color.Trim().ToUpperInvariant()
        : null;

    /// <summary>The compile's box word as a title box: <c>name@opacity</c>, or <c>none</c> as an undrawn box of the same size.</summary>
    private static TitleBox? BoxOf(string? boxColor, int widthPct, int heightPct)
    {
        int w = Math.Clamp(widthPct, 30, 100), h = Math.Clamp(heightPct, 6, 40);
        if (string.Equals(boxColor?.Trim(), "none", StringComparison.OrdinalIgnoreCase)) return new TitleBox("#000000", 0, 0.02, w, h);
        string[] parts = (boxColor ?? string.Empty).Trim().Split('@');
        if (HexOf(parts[0]) is not { } hex) return null;
        double opacity = 1;
        if (parts.Length == 2 && !double.TryParse(parts[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out opacity)) return null;
        if (parts.Length > 2 || !double.IsFinite(opacity) || opacity is < 0 or > 1) return null;
        return new TitleBox(hex, opacity, 0.02, w, h);
    }

    /// <summary>The program-time window the compile drew each overlay over: one entry per placement (the first wins), in order.</summary>
    public static IReadOnlyList<(string PlacementId, double StartSec, double EndSec)> ProgramWindows(IReadOnlyList<ResolvedOverlay>? overlays)
    {
        List<(string, double, double)> windows = [];
        HashSet<string> seen = new(StringComparer.Ordinal);
        foreach (ResolvedOverlay overlay in overlays ?? [])
        {
            if (overlay.PlacementId.Length > 0 && overlay.OutputEndSec > overlay.OutputStartSec && seen.Add(overlay.PlacementId))
                windows.Add((overlay.PlacementId, overlay.OutputStartSec, overlay.OutputEndSec));
        }

        return windows;
    }
}
