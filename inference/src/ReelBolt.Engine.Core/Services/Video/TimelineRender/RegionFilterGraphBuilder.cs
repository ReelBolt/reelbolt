using System.Globalization;
using System.Text.RegularExpressions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Editing.Color;
using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Services.Video;

namespace ReelBolt.WorkflowEngine.Services.Video.TimelineRender;

/// <summary>
/// Builds the ONE ffmpeg invocation that renders a region to its mezzanine.
/// </summary>
/// <remarks>
/// <para>
/// Shape: one <c>-ss/-t/-i</c> per media leg (seek before the input for speed, then an exact
/// <c>trim</c>/<c>setpts</c> inside the graph for frame accuracy), a black <c>color</c> base at the
/// target size and rate, each layer fitted into the canvas (<c>scale</c> with
/// <c>force_original_aspect_ratio=decrease</c> + <c>pad</c>, i.e. the document's <c>fit</c> policy),
/// overlaid bottom-to-top, then titles and captions as <c>drawtext</c> reading a sanitised
/// <c>textfile=</c> with <c>expansion=none</c>, and the mezzanine encoder with an exact
/// <c>-frames:v</c> cap so every region file is precisely its planned length.
/// </para>
/// <para>
/// <b>P5 layers.</b> A media clip that uses a transform, a crop or a fade takes the
/// <see cref="TransformFilterBuilder"/> chain instead of the fit+pad chain and is overlaid at its
/// position; a reversed clip is read forwards and <c>reverse</c>d; a held clip is one frame
/// <c>loop</c>ed; a generator is a <c>color</c>/<c>smptehdbars</c>/<c>testsrc2</c> source; a
/// transition is two legs — the outgoing clip continued past its end and the incoming clip pulled
/// back, each padded with its last frame if the source runs out (<c>tpad</c>), blended by
/// <c>xfade</c> over the WHOLE transition span and then <c>trim</c>med to the region. A clip that
/// uses none of this renders through the byte-identical P4 chain.
/// </para>
/// <para>
/// <b>Trust boundary.</b> Nothing from the document is interpolated into the filter string except
/// numbers this builder formats itself (every one range-checked by <c>EditTimelineValidator</c>),
/// a colour that matched <c>#RRGGBB</c>, and a transition/generator word that matched the closed
/// catalogue; text goes into a file, the font is the host's configured file, and paths are the
/// renderer's own scratch paths. A playback rate is clamped to [0.1, 10].
/// </para>
/// <para>
/// <b>Graph length.</b> A keyframed channel expands to an expression; a region with many of them can
/// exceed what a single argv string may carry (the P0-M1 spike measured ffmpeg dying at execve with an
/// empty stderr past a few hundred KB). Above <see cref="MaxInlineGraphChars"/> the graph is therefore
/// written to a file and passed as <c>-filter_complex_script</c>; below it the argv is unchanged.
/// </para>
/// </remarks>
public static class RegionFilterGraphBuilder
{
    public const int MaxTitleChars = 200;
    public const int MaxCaptionChars = 300;
    public const double MinPlaybackRate = 0.1;
    public const double MaxPlaybackRate = 10.0;
    public const int MaxInlineGraphChars = 60_000;

    private static readonly Regex HexColor = new("^#[0-9a-fA-F]{6}\\z", RegexOptions.Compiled);

    /// <summary>What the caller must write to disk before running the argv.</summary>
    public sealed record TextFile(string Path, string Contents);

    /// <summary>P7: a stabilisation detection pass the caller runs BEFORE the region's argv; it writes <paramref name="ResultPath"/>.</summary>
    public sealed record PrePass(IReadOnlyList<string> Args, string ResultPath);

    /// <summary>a camera-profile cube the caller must materialise at <paramref name="Path"/> before ffmpeg runs.</summary>
    public sealed record CameraProfileRequest(string ProfileId, string Path);

    /// <summary>The argv plus the files it reads. <paramref name="GraphFile"/> is set when the graph went to a script file. P7 adds the LUT files to materialise and the pre-passes to run first; T-011 adds the camera-profile cubes.</summary>
    public sealed record RegionArgv(
        IReadOnlyList<string> Args,
        IReadOnlyList<TextFile> TextFiles,
        TextFile? GraphFile = null,
        IReadOnlyList<GradeFilterBuilder.LutRequest>? LutFiles = null,
        IReadOnlyList<PrePass>? PrePasses = null,
        IReadOnlyList<CameraProfileRequest>? CameraProfileFiles = null,
        IReadOnlyList<string>? Approximations = null);

    /// <summary>The asset an insert's layer reads: its content file's derived copy for the insert's own treatment, else its own.</summary>
    internal static LocalAsset InsertAsset(
        InsertClip insert, IReadOnlyDictionary<AssetRef, LocalAsset> assets, IReadOnlyDictionary<InsertContentDipStage.ContentDipsRef, LocalAsset>? insertContentAssets) =>
        insert.AssetRef is { } reference && insert.ContentDips is { } treatment
            && insertContentAssets is not null
            && insertContentAssets.TryGetValue(new InsertContentDipStage.ContentDipsRef(reference, treatment), out LocalAsset? derived)
            ? derived
            : assets[insert.AssetRef!];

    /// <summary>P7: true when the clip uses a picture feature beyond the P5 chain (grade, mask, keyer, effects, stabilise, reframe, optical-flow retime, corner pin).</summary>
    public static bool HasPictureDepth(MediaClip clip, GradeStack? groupGrade = null) =>
        GradeFilterBuilder.IsActive(clip.Grade) || GradeFilterBuilder.IsActive(groupGrade) || clip.Mask is not null || clip.Keyer is not null
        || (clip.Effects is { Count: > 0 } && clip.Effects.Any(e => e.Enabled && e.Amount > 0)) || clip.Stabilize || clip.Reframe is not null
        || (clip.RetimeQuality == "opticalFlow" && Rate(clip) < 1.0) || clip.CornerPin is not null
        || EnabledRegionEffects(clip).Count > 0 || clip.Border is not null;

    /// <summary>
    /// True when a tone-mapped clip is DOWNSCALED to the canvas and nothing in its chain needs source pixels
    /// (no crop/transform/fades/grade/mask/keyer/effects/stabilise/reframe/corner pin, no pixel-altering
    /// autorotate): the leg then scales to its fitted size FIRST and tone-maps the small frame (the float
    /// zscale chain costs several times the rest at 4K). Shared with <see cref="RegionRecipeHasher"/> so the
    /// recipe changes for exactly the affected regions.
    /// </summary>
    internal static bool ToneMapAfterScale(
        MediaClip clip, GradeStack? groupGrade, ResolvedRenderTarget target,
        IReadOnlyDictionary<AssetRef, LocalAsset> assets, IReadOnlyDictionary<AssetRef, string>? hdrToneMaps)
    {
        if (hdrToneMaps is null || !hdrToneMaps.ContainsKey(clip.AssetRef) || !assets.TryGetValue(clip.AssetRef, out LocalAsset? asset))
            return false;
        MediaProbeResult? probe = asset.Probe;
        if (probe is null || probe.AltersPixelsOnDecode || probe.Width <= 0 || probe.Height <= 0)
            return false;
        if (clip.Transform is not null || clip.Crop is not null || clip.FadeInFrames > 0 || clip.FadeOutFrames > 0 || HasPictureDepth(clip, groupGrade))
            return false;
        return (long)target.Width * probe.Height < (long)probe.Width * target.Height
            ? target.Width < probe.Width
            : target.Height < probe.Height;
    }

    /// <summary>The amount a clip effect renders at, after the builder's own clamp (blur up to <see cref="EditTimelineValidator.MaxBlurAmount"/>, every other effect up to 1).</summary>
    internal static double ClampEffectAmount(ClipEffect effect) =>
        Math.Clamp(double.IsFinite(effect.Amount) ? effect.Amount : 0, 0, effect.Type == "blur" ? EditTimelineValidator.MaxBlurAmount : 1);

    /// <summary>The clip's enabled prompted region effects, in document order (the order they are applied in).</summary>
    internal static IReadOnlyList<RegionClipEffect> EnabledRegionEffects(MediaClip clip) =>
        // a windowed effect (fromId/toId) is gated to its window by RegionEffectWindowResolver + RegionEffectWindow, and hashed (window token).
        clip.RegionEffects is { Count: > 0 } all ? all.Where(e => e is { Enabled: true }).ToList() : [];

    /// <summary>
    /// The ONE mapping of a region effect's wire word (<c>EditTimelineValidator.RegionEffectWords</c>) to the
    /// workflow compile's <see cref="RegionEffect"/> enum. An unknown word is a programming error (validated upstream).
    /// </summary>
    internal static RegionEffect ToRegionEffect(string word) => word switch
    {
        "blur" => RegionEffect.Blur,
        "pixelate" => RegionEffect.Pixelate,
        "highlight" => RegionEffect.Highlight,
        "spotlight" => RegionEffect.Spotlight,
        "colorpop" => RegionEffect.ColorPop,
        "outline" => RegionEffect.Outline,
        "flash" => RegionEffect.Flash,
        "glow" => RegionEffect.Glow,
        _ => throw new InvalidOperationException($"Unknown region effect '{word}'.")
    };

    /// <summary>
    /// Builds the region's argv.
    /// </summary>
    /// <param name="region">The region.</param>
    /// <param name="target">The resolved target (size/rate).</param>
    /// <param name="assets">Local assets by ref.</param>
    /// <param name="outputPath">Mezzanine path.</param>
    /// <param name="fontFilePath">The host's font file for drawtext.</param>
    /// <param name="textFilePathFor">Scratch path for the n-th text file of this region (the graph file, when needed, is index -1).</param>
    /// <param name="threads">ffmpeg thread count (fixed, so encodes are reproducible).</param>
    /// <param name="lutFilePathFor">P7: scratch path for the n-th LUT file of this region (defaults to <c>textFilePathFor(-2 - n)</c>).</param>
    /// <param name="hdrToneMaps">R10.7: assets (by ref) whose decode chain starts with the HDR to SDR tone-map; null for none.</param>
    /// <param name="stabilizePathFor">P7: scratch path for the n-th stabilisation transforms file (defaults to <c>textFilePathFor(-100 - n)</c>).</param>
    /// <param name="cameraProfilePathFor">scratch path for the n-th camera-profile cube of this region (defaults to <c>textFilePathFor(-3 - n)</c>).</param>
    /// <param name="luts">The parsed LUTs by asset (parsed once before the region loop); null renders every LUT as a 3D cube, as before 1D support.</param>
    /// <param name="cameraProfileZscale">false when this host's ffmpeg has no <c>zscale</c>; the swscale fallback prefix is used instead.</param>
    /// <param name="insertContentAssets">derived insert content by (content file, treatment) (the dip stage); null composites every insert's original asset.</param>
    public static RegionArgv Build(
        RenderRegion region,
        ResolvedRenderTarget target,
        IReadOnlyDictionary<AssetRef, LocalAsset> assets,
        string outputPath,
        string fontFilePath,
        Func<int, string> textFilePathFor,
        int threads,
        Func<int, string>? lutFilePathFor = null,
        Func<int, string>? stabilizePathFor = null,
        IReadOnlyDictionary<AssetRef, string>? hdrToneMaps = null,
        IReadOnlyDictionary<SegmentationMaskRef, LocalSegmentationMask>? segmentationMasks = null,
        Func<int, string>? cameraProfilePathFor = null,
        bool cameraProfileZscale = true,
        IReadOnlyDictionary<AssetRef, CubeLut>? luts = null,
        string? captionFontsDir = null,
        IReadOnlyDictionary<InsertContentDipStage.ContentDipsRef, LocalAsset>? insertContentAssets = null)
    {
        // R10.7: a tone-mapped source gets the SDR conversion as the FIRST filters of its leg, before
        // trim/crop/transform/grade. Null/empty (every SDR render) leaves every leg byte-identical.
        string ToneMap(MediaClip c) => hdrToneMaps is not null && hdrToneMaps.TryGetValue(c.AssetRef, out string? kind)
            ? HdrToneMap.Filter(kind) + ","
            : string.Empty;
        // the camera-profile stage is the FIRST filter of an SDR leg that names a profile, before
        // trim/crop/transform/grade. HDR wins: a clip that also tone-maps never gets it. One cube per
        // distinct profile in the region, reported so the renderer materialises it.
        cameraProfilePathFor ??= n => textFilePathFor(-3 - n);
        Dictionary<string, int> cameraProfileIndex = [];
        List<CameraProfileRequest> cameraProfileRequests = [];
        string Profile(MediaClip c)
        {
            if (string.IsNullOrEmpty(c.InputProfile) || HdrToneMap.KindOf(assets[c.AssetRef].Probe) is not null)
                return string.Empty;
            if (!cameraProfileIndex.TryGetValue(c.InputProfile, out int index))
            {
                index = cameraProfileRequests.Count;
                cameraProfileIndex[c.InputProfile] = index;
                cameraProfileRequests.Add(new CameraProfileRequest(c.InputProfile, cameraProfilePathFor(index)));
            }

            return CameraProfileStage.Filter(c.InputProfile, cameraProfileRequests[index].Path, cameraProfileZscale) + ",";
        }

        lutFilePathFor ??= n => textFilePathFor(-2 - n);
        stabilizePathFor ??= n => textFilePathFor(-100 - n);
        List<GradeFilterBuilder.LutRequest> lutRequests = [];
        List<PrePass> prePasses = [];
        int lutIndex = 0;
        ArgumentNullException.ThrowIfNull(region);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(assets);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);

        double fps = target.Fps;
        double durationSec = region.DurationFrames / fps;
        List<string> args = ["-y", "-nostdin", "-hide_banner", "-loglevel", "error", "-threads", Num(threads)];
        List<string> graph = [];
        List<TextFile> textFiles = [];
        TransformFilterBuilder.LayerContext context = new(target, region.StartFrame, region.EndFrame);

        // Inputs: one per media leg, in stacking order (a transition contributes two).
        int inputIndex = 0;
        List<(RenderLayer Layer, int InputA, int InputB)> pictureLayers = [];
        // the mask videos of segmentation-masked clips, by picture-layer ordinal and side
        // ('m' = the layer's clip, 'a'/'b' = a transition's legs). Empty for every unmasked timeline.
        Dictionary<string, List<int>> maskInputs = [];
        // Magic blur: the mask videos of each enabled regionEffects entry, same keys; one list per entry, in
        // document order. They are separate extra inputs appended AFTER the clip's own mask inputs, so the
        // input indexing is deterministic and a clip with both a `mask` and regionEffects cannot clash.
        Dictionary<string, List<List<int>>> effectMaskInputs = [];
        List<int> AddTrackInputs(MediaClip masked, ShapeMask m, long start, long stop, bool continuePastEnd, bool pullBack)
        {
            List<int> indexes = [];
            foreach (LocalSegmentationMask local in ResolveMasks(m, segmentationMasks))
            {
                args.AddRange(InputArgsAt(local.LocalPath, masked, start, stop, fps, continuePastEnd, pullBack));
                indexes.Add(inputIndex++);
            }

            return indexes;
        }

        void AddMaskInputs(MediaClip masked, string key, long start, long stop, bool continuePastEnd, bool pullBack)
        {
            if (masked.Mask is { } m && m.IsSegmentationMask())
                maskInputs[key] = AddTrackInputs(masked, m, start, stop, continuePastEnd, pullBack);

            IReadOnlyList<RegionClipEffect> effects = EnabledRegionEffects(masked);
            if (effects.Count == 0)
                return;
            List<List<int>> perEntry = [];
            foreach (RegionClipEffect effect in effects)
            {
                List<int> indexes = AddTrackInputs(masked, effect.Mask, start, stop, continuePastEnd, pullBack);
                if (indexes.Count == 0)
                    throw new InvalidOperationException("A region effect has no segmentation mask track to render through.");
                perEntry.Add(indexes);
            }

            effectMaskInputs[key] = perEntry;
        }
        int effectSlot = 0;

        foreach (RenderLayer layer in region.Layers)
        {
            switch (layer.Item)
            {
                case MediaClip clip:
                    args.AddRange(InputArgs(clip, assets, region.StartFrame, region.EndFrame, fps));
                    pictureLayers.Add((layer, inputIndex, -1));
                    inputIndex++;
                    AddMaskInputs(clip, $"{pictureLayers.Count - 1}m", region.StartFrame, region.EndFrame, false, false);
                    break;
                case Transition when layer.Transition is { } neighbours:
                    // Both legs cover the WHOLE transition span, whatever part of it this region is.
                    args.AddRange(InputArgs(neighbours.From, assets, layer.Item.RecordIn, layer.Item.RecordOut, fps, continuePastEnd: true));
                    args.AddRange(InputArgs(neighbours.To, assets, layer.Item.RecordIn, layer.Item.RecordOut, fps, pullBack: true));
                    pictureLayers.Add((layer, inputIndex, inputIndex + 1));
                    inputIndex += 2;
                    AddMaskInputs(neighbours.From, $"{pictureLayers.Count - 1}a", layer.Item.RecordIn, layer.Item.RecordOut, true, false);
                    AddMaskInputs(neighbours.To, $"{pictureLayers.Count - 1}b", layer.Item.RecordIn, layer.Item.RecordOut, false, true);
                    break;
                case InsertClip insert when InsertLayerBuilder.IsRenderable(insert):
                    args.AddRange(InsertLayerBuilder.IsFill(insert)
                        ? InsertLayerBuilder.FillInputArgs(insert, region, target)
                        : InsertLayerBuilder.InputArgs(insert, InsertAsset(insert, assets, insertContentAssets), region, fps));
                    pictureLayers.Add((layer, inputIndex, -1));
                    inputIndex++;
                    // each extra plate is the next input after the main plate.
                    foreach (InsertClip plate in InsertLayerBuilder.PlateInserts(insert))
                    {
                        args.AddRange(InsertLayerBuilder.InputArgs(plate, InsertAsset(plate, assets, insertContentAssets), region, fps));
                        inputIndex++;
                    }
                    break;
                case GeneratorClip:
                case AdjustmentClip:
                case TitleClip:
                case Caption:
                    pictureLayers.Add((layer, -1, -1));
                    break;
                default:
                    break;
            }
        }

        graph.Add($"color=c=black:s={target.Width}x{target.Height}:r={target.RateArg}:d={Num(durationSec)}[base]");

        List<string> approximations = [];
        string current = "[base]";
        int layerNumber = 0;

        // A title or caption is drawn at its own track's place in the stack (as the viewer stacks it): over
        // every picture layer below it, under every picture layer above it.
        int textIndex = 0;

        // N2: a band title is drawn exactly as the render plan draws a graphic, through the same builder: the accent box inside its
        // band, the text (and subtext) centred in it, enabled over the title's own frames on the region's clock with the fade at each end.
        // Template, position and transform do not apply to it.
        void DrawBandTitle(TitleClip title)
        {
            TitleBand band = title.Band!;
            string text = OverlayTextSanitizer.Sanitize(title.Text, EditTimelineValidator.MaxBandTextChars);
            if (string.IsNullOrWhiteSpace(text)) return;
            string subtext = OverlayTextSanitizer.Sanitize(title.Subtext, EditTimelineValidator.MaxBandTextChars);

            string edge = band.Edge switch { "top" => "UpperThird", "bottom" => "LowerThird", _ => "CenterBand" };
            (int bx, int by, int bw, int bh) = DrawtextFilterBuilder.ComputeAccentBoxPixels(
                new VideoAnalysisRect(Fraction(band.X), Fraction(band.Y), Fraction(band.W), Fraction(band.H)), edge, target.Width, target.Height,
                title.Box?.HeightPct ?? 16, title.Box?.WidthPct ?? 82);
            string? boxColor = title.Box is { } box && double.IsFinite(box.Opacity) && box.Opacity > 0
                ? $"{(HexColor.IsMatch(box.Color ?? string.Empty) ? box.Color : "#000000")}@{Num(Math.Min(1, box.Opacity))}"
                : null;
            double textHeight = double.IsFinite(band.TextHeight) ? Math.Clamp(band.TextHeight, 0.005, 0.5) : 0.05;
            int fontSize = Math.Max(1, (int)Math.Round(textHeight * target.Height));
            string color = HexColor.IsMatch(title.Color ?? string.Empty) ? title.Color! : "#FFFFFF";

            string mainPath = textFilePathFor(textIndex);
            textFiles.Add(new TextFile(mainPath, text));
            string? subPath = null;
            if (subtext.Length > 0)
            {
                subPath = textFilePathFor(textIndex + 1);
                textFiles.Add(new TextFile(subPath, subtext));
            }

            double? fadeSec = title.FadeMs is { } fadeMs ? Math.Max(0.01, Math.Clamp(fadeMs, 0, 5000)) / 1000.0 : null;
            List<string> segments = [];
            DrawtextFilterBuilder.AppendOverlaySegments(
                segments, current, $"tb{textIndex}", $"[t{textIndex}]", (bx, by, bw, bh), boxColor, fontSize, color, fontFilePath, mainPath, subPath,
                (title.RecordIn - region.StartFrame) / fps, (title.RecordOut - region.StartFrame) / fps, fadeSec);
            graph.AddRange(segments);
            current = $"[t{textIndex}]";
            textIndex += subPath is null ? 1 : 2;
        }

        void DrawText(RenderLayer layer)
        {
            string? text = null;
            int fontSize;
            string color;
            string placement;
            TitleClip? transformedTitle = null;
            string? accentBox = null;
            string? highlight = null;
            string? highlightColor = null;
            string? captionFontFile = null;
            switch (layer.Item)
            {
                case TitleClip { Band: not null } bandTitle:
                    DrawBandTitle(bandTitle);
                    return;
                case TitleClip title:
                    {
                        if (title.Transform is not null) transformedTitle = title;
                        text = OverlayTextSanitizer.Sanitize(title.Text, MaxTitleChars);
                        fontSize = ClampFontSize(title.FontSize, target.Height);
                        color = HexColor.IsMatch(title.Color ?? string.Empty) ? title.Color! : "#FFFFFF";
                        // P7: the template decides decoration and position; "plain"/null is the P4 bytes.
                        (string position, string decoration) = GradeFilterBuilder.TitleTemplate(title.Template, target.Height);
                        if (title.Position is not null && title.Template is not ("lowerThird" or "card"))
                            position = CaptionBurnIn.Placement(title.Position, target.Width, target.Height, multiline: false);
                        if (title.Box is not null || title.SizePolicy is "fitWidth" or "autoShrink" || title.LegibilityFloor is not null)
                        {
                            TitleLook look = TitleParity(title, text, fontSize, decoration, target);
                            fontSize = look.FontSize;
                            decoration = look.Decoration;
                            accentBox = look.AccentBox;
                            if (look.PositionOverride is not null) position = look.PositionOverride;
                            if (look.Approximate) approximations.Add($"title {title.Id}: box drawn as drawtext box=1 (its position is a text-size expression, so the compile's fixed accent rectangle cannot be computed)");
                        }

                        placement = $"{decoration}:{position}";
                        break;
                    }
                case Caption { FontSizePx: int keptSize } caption:
                    {
                        text = OverlayTextSanitizer.Sanitize(caption.Text, MaxCaptionChars);
                        fontSize = ClampFontSize(keptSize, target.Height);
                        color = CaptionColor.TryParse(caption.FontColor, out _) ? caption.FontColor! : "#FFFFFF";
                        captionFontFile = CaptionFontFile(caption.Font, captionFontsDir);
                        if (caption.Highlight is { Length: > 0 } prefix && CaptionColor.TryParse(caption.HighlightColor, out _))
                        {
                            highlight = OverlayTextSanitizer.Sanitize(prefix, MaxCaptionChars);
                            highlightColor = caption.HighlightColor;
                        }

                        string style = caption.Style ?? string.Empty;
                        int bx = caption.BoxX ?? 0, by = caption.BoxY ?? 0, bw = caption.BoxW ?? 0, bh = caption.BoxH ?? 0;
                        if (!string.Equals(style, "Punch", StringComparison.OrdinalIgnoreCase) && !string.Equals(style, "Bold", StringComparison.OrdinalIgnoreCase)
                            && !string.Equals(caption.BoxColor, "none", StringComparison.OrdinalIgnoreCase)
                            && CaptionColor.TryParse(caption.BoxColor, out _) && bw > 0 && bh > 0)
                        {
                            accentBox = $"drawbox=x={bx}:y={by}:w={bw}:h={bh}:color={caption.BoxColor}:t=fill";
                        }

                        string x = string.Equals(style, "Karaoke", StringComparison.OrdinalIgnoreCase) ? $"x={bx + (caption.TextPadX ?? 0)}" : "x=(w-text_w)/2";
                        string y = string.Equals(style, "Punch", StringComparison.OrdinalIgnoreCase) ? "y=(h-text_h)*0.62" : $"y={by}+({bh}-text_h)/2";
                        placement = $"{x}:{y}";
                        break;
                    }
                case Caption caption:
                    if (CaptionBurnIn.IsLegacy(caption.Look, caption.Position) && !HasLineBreak(caption.Text))
                    {
                        text = OverlayTextSanitizer.Sanitize(caption.Text, MaxCaptionChars);
                        fontSize = ClampFontSize(target.Height * 0.045, target.Height);
                        color = "#FFFFFF";
                        placement = "borderw=2:bordercolor=black@0.6:x=(w-text_w)/2:y=h-text_h-h/12";
                    }
                    else
                    {
                        // R09.6: a look, a 3x3 position and/or lines; sized from the short side, wrapped to the frame.
                        (fontSize, color, string decoration) = CaptionBurnIn.Look(caption.Look, target.Width, target.Height);
                        IReadOnlyList<string> lines = CaptionBurnIn.Wrap(
                            CaptionBurnIn.Lines(caption.Text, MaxCaptionChars), CaptionBurnIn.CharsPerLine(target.Width, fontSize));
                        text = string.Join('\n', lines);
                        placement = $"{decoration}:{CaptionBurnIn.Placement(caption.Position, target.Width, target.Height, lines.Count > 1)}";
                    }

                    break;
                default:
                    return;
            }

            if (string.IsNullOrWhiteSpace(text)) return;

            string textPath = textFilePathFor(textIndex);
            textFiles.Add(new TextFile(textPath, text));
            string drawtext =
                $"drawtext=fontfile='{EscapeFilterPath(captionFontFile ?? fontFilePath)}':textfile='{EscapeFilterPath(textPath)}':expansion=none:" +
                $"fontsize={Num(fontSize)}:fontcolor={color}:{placement}";
            if (highlight is { Length: > 0 } && highlightColor is not null)
            {
                string highlightPath = textFilePathFor(textIndex + 1);
                textFiles.Add(new TextFile(highlightPath, highlight));
                drawtext +=
                    $",drawtext=fontfile='{EscapeFilterPath(captionFontFile ?? fontFilePath)}':textfile='{EscapeFilterPath(highlightPath)}':" +
                    $"expansion=none:fontsize={Num(fontSize)}:fontcolor={highlightColor}:{placement}";
                textIndex++;
            }

            if (accentBox is not null) drawtext = accentBox + "," + drawtext; // the compile's drawbox accent, then its drawtext
            if (transformedTitle?.Transform is { } titleTransform)
            {
                // A transformed title is drawn at its anchor on its own transparent canvas-size layer, scaled and
                // rotated there, then overlaid with its opacity and offset (the same channels a picture layer has).
                TransformFilterBuilder.LayerChain titleChain = TransformFilterBuilder.BuildTitle(
                    titleTransform, transformedTitle.RecordIn, transformedTitle.RecordOut,
                    new TransformFilterBuilder.LayerContext(target, region.StartFrame, region.EndFrame));
                graph.Add($"color=c=black@0:s={target.Width}x{target.Height}:r={target.RateArg}:d={Num(region.DurationFrames / fps)},format=rgba,{drawtext}[t{textIndex}s]");
                graph.Add($"[t{textIndex}s]{(titleChain.Chain.Length > 0 ? titleChain.Chain : "null")}[t{textIndex}l]");
                string titleOverlay = titleChain.OverlayOptions.Length == 0 ? "overlay=eof_action=pass" : $"overlay={titleChain.OverlayOptions}:eof_action=pass";
                graph.Add($"{current}[t{textIndex}l]{titleOverlay}[t{textIndex}]");
            }
            else
            {
                graph.Add($"{current}{drawtext}[t{textIndex}]");
            }

            current = $"[t{textIndex}]";
            textIndex++;
        }

        for (int pictureOrdinal = 0; pictureOrdinal < pictureLayers.Count; pictureOrdinal++)
        {
            (RenderLayer layer, int inputA, int inputB) = pictureLayers[pictureOrdinal];
            if (layer.Item is TitleClip or Caption)
            {
                DrawText(layer);
                continue;
            }
            string label = $"l{layerNumber}";
            string overlayOptions;
            switch (layer.Item)
            {
                case MediaClip clip:
                    {
                        MediaProbeResult? sourceProbe = assets.TryGetValue(clip.AssetRef, out LocalAsset? layerAsset) ? layerAsset.Probe : null;
                        TransformFilterBuilder.LayerChain chain = TransformFilterBuilder.Build(clip, context);
                        string preScale = ToneMapAfterScale(clip, layer.GroupGrade, target, assets, hdrToneMaps)
                            ? $"scale={target.Width}:{target.Height}:force_original_aspect_ratio=decrease:force_divisible_by=2,"
                            : string.Empty;
                        string leg = preScale + ToneMap(clip) + Profile(clip) + LegChain(clip, region.StartFrame, region.EndFrame, target, sourceProbe: sourceProbe);
                        string source = $"[{inputA}:v]";
                        if (effectMaskInputs.TryGetValue($"{pictureOrdinal}m", out List<List<int>>? layerEffects))
                        {
                            source = RegionEffectStages(graph, clip, assets, layerEffects, source, label, leg,
                                LegChain(clip, region.StartFrame, region.EndFrame, target, sourceProbe: sourceProbe, allowOpticalFlow: false), target, durationSec, region.StartFrame, ref effectSlot);
                            leg = "null";
                        }

                        if (maskInputs.TryGetValue($"{pictureOrdinal}m", out List<int>? layerMasks))
                        {
                            source = SegmentationMatte(graph, clip, source, layerMasks, label, leg, LegChain(clip, region.StartFrame, region.EndFrame, target, sourceProbe: sourceProbe, allowOpticalFlow: false));
                            leg = "null";
                        }

                        string body;
                        if (clip.Overlay?.Box is not null)
                        {
                            overlayOptions = string.Empty;
                            body = $"{leg},format=rgba";
                        }
                        else
                            body = ClipLayer(
                            clip, layer.GroupGrade, chain, leg, label, target, region.StartFrame,
                            lutFilePathFor, lutRequests, ref lutIndex, luts, stabilizePathFor, prePasses,
                            () => InputArgs(clip, assets, region.StartFrame, region.EndFrame, fps), threads,
                            clip.Overlay is { Box: not null } or { SafeMargin: not null, Form: not "card" } ? string.Empty : BorderStage(clip, target), out overlayOptions);
                        graph.Add($"{source}{body}[{label}]");
                        if (clip.Overlay is { } mediaOverlay)
                        {
                            // a media overlay is the finished layer shrunk to a fraction of the canvas, faded by its
                            // opacity and pinned at its pad anchor (card adds a white frame); it replaces the full-frame placement.
                            (string overlayChain, string overlayAt) = MediaOverlayGeometry(mediaOverlay, assets[clip.AssetRef].Probe, target, clip.Border);
                            graph.Add($"[{label}]{overlayChain}[{label}o]");
                            label = $"{label}o";
                            overlayOptions = overlayAt;
                        }

                        break;
                    }
                case AdjustmentClip adjustment:
                    {
                        // P7: an adjustment grades what is already composited below it; no input, no overlay.
                        List<string> parts = [];
                        Add(parts, GradeFilterBuilder.Build(adjustment.Grade, lutFilePathFor, lutRequests, ref lutIndex, $"adj{layerNumber}q", region.StartFrame, fps, luts));
                        Add(parts, GradeFilterBuilder.Effects(adjustment.Effects));
                        if (parts.Count == 0) continue;
                        graph.Add($"{current}{string.Join(',', parts)},format=yuv420p[v{layerNumber}]");
                        current = $"[v{layerNumber}]";
                        layerNumber++;
                        continue;
                    }
                case InsertClip insert:
                    {
                        // The media stretched to the canvas, pinned into the (keyframed) quad on a transparent layer.
                        // a mesh surface tiles the media into warped cells; a flat/absent surface is the single quad.
                        IReadOnlyList<InsertClip> plates = InsertLayerBuilder.PlateInserts(insert);
                        string mainLabel = plates.Count == 0 ? label : $"{label}m";
                        List<string>? meshGraph = InsertLayerBuilder.IsMesh(insert)
                            ? InsertLayerBuilder.MeshStatements(insert, $"{inputA}:v", mainLabel, $"im{layerNumber}", region, target)
                            : null;
                        if (meshGraph is not null) graph.AddRange(meshGraph);
                        else if (InsertLayerBuilder.IsMesh(insert))
                            throw new TimelineRenderException($"The insert \"{insert.Name}\" is pinned to a mesh surface whose cells cannot be warped.");
                        else if (insert.Matte is null)
                        {
                            string warped = $"im{layerNumber}w";
                            graph.Add($"[{inputA}:v]{InsertLayerBuilder.Chain(insert, region, target)}[{warped}]");
                            graph.Add($"[{warped}]split=2[{warped}c][{warped}p]");
                            graph.Add($"[{warped}p]alphaextract[{warped}m]");
                            graph.Add($"[{warped}c][{warped}m]alphamerge[{mainLabel}]");
                        }
                        else graph.Add($"[{inputA}:v]{InsertLayerBuilder.Chain(insert, region, target)}[{mainLabel}]");
                        string accumulated = mainLabel;
                        for (int p = 0; p < plates.Count; p++)
                        {
                            // Each extra plate is its own warped layer, composited onto the plates before it.
                            graph.Add($"[{inputA + 1 + p}:v]{InsertLayerBuilder.Chain(plates[p], region, target)}[{label}p{p}]");
                            string next = p == plates.Count - 1 ? label : $"{label}q{p}";
                            graph.Add($"[{accumulated}][{label}p{p}]overlay=eof_action=pass:format=auto,format=rgba[{next}]");
                            accumulated = next;
                        }

                        overlayOptions = string.Empty;
                        break;
                    }
                case GeneratorClip { GeneratorType: "flash", Opacity: null } flashFrame:
                    {
                        graph.Add(FlashFrameSource(flashFrame, region.StartFrame, target, durationSec) + $"[{label}]");
                        overlayOptions = string.Empty;
                        break;
                    }
                case GeneratorClip generator:
                    {
                        TransformFilterBuilder.LayerChain chain = TransformFilterBuilder.BuildGenerator(generator, context);
                        graph.Add($"{GeneratorSource(generator, target, durationSec)},{chain.Chain}[{label}]");
                        overlayOptions = string.Empty;
                        break;
                    }
                case Transition transition when layer.Transition is { } neighbours:
                    {
                        double spanSec = (transition.RecordOut - transition.RecordIn) / fps;
                        double skipSec = (region.StartFrame - transition.RecordIn) / fps;
                        string kind = EditTimelineValidator.TransitionTypes.Contains(transition.TransitionType ?? string.Empty) ? transition.TransitionType! : "fade";
                        string legA = ToneMap(neighbours.From) + Profile(neighbours.From) + LegChain(neighbours.From, transition.RecordIn, transition.RecordOut, target, padToEnd: true, sourceProbe: SourceProbe(assets, neighbours.From));
                        string legB = ToneMap(neighbours.To) + Profile(neighbours.To) + LegChain(neighbours.To, transition.RecordIn, transition.RecordOut, target, padToEnd: true, sourceProbe: SourceProbe(assets, neighbours.To));

                        // The outgoing clip keeps its own fade-in and the incoming its fade-out, each only
                        // when it reaches into the span; the side the transition blends drops its fade
                        // (as the audio crossfade does).
                        MediaClip from = neighbours.From, to = neighbours.To;
                        long fromFadeIn = from.FadeInFrames > 0 && from.RecordIn + from.FadeInFrames > transition.RecordIn ? from.FadeInFrames : 0;
                        long toFadeOut = to.FadeOutFrames > 0 && to.RecordOut - to.FadeOutFrames < transition.RecordOut ? to.FadeOutFrames : 0;
                        bool plainLegs =
                            from.Transform is null && from.Crop is null && TransformFilterBuilder.SourceRotationFilter(from).Length == 0 && fromFadeIn == 0 && !HasPictureDepth(from, neighbours.FromGroupGrade) &&
                            to.Transform is null && to.Crop is null && TransformFilterBuilder.SourceRotationFilter(to).Length == 0 && toFadeOut == 0 && !HasPictureDepth(to, neighbours.ToGroupGrade);

                        if (plainLegs)
                        {
                            // The P5 bytes, untouched: two opaque fitted legs.
                            string fit = $"scale={target.Width}:{target.Height}:force_original_aspect_ratio=decrease,pad={target.Width}:{target.Height}:(ow-iw)/2:(oh-ih)/2,setsar=1,format=yuv420p";
                            graph.Add($"[{inputA}:v]{legA},{fit}[x{layerNumber}a]");
                            graph.Add($"[{inputB}:v]{legB},{fit}[x{layerNumber}b]");
                            graph.Add(
                                $"[x{layerNumber}a][x{layerNumber}b]xfade=transition={kind}:duration={Num(spanSec)}:offset=0," +
                                $"trim=start={Num(skipSec)}:duration={Num(durationSec)},setpts=PTS-STARTPTS,format=yuv420p[{label}]");
                            overlayOptions = string.Empty;
                            break;
                        }

                        // RD-6: each leg renders through its clip's own chain (transform, crop, fades,
                        // grade, mask, keyer, effects, group grade) in transition-local time, is placed on
                        // a transparent canvas, and the two canvases are blended — so nothing pops to
                        // plain for the span, and what is around a moved/scaled picture stays see-through.
                        TransformFilterBuilder.LayerContext legContext = new(target, transition.RecordIn, transition.RecordOut);
                        foreach ((MediaClip clip, GradeStack? group, int input, string leg, char side, long fadeIn, long fadeOut, bool pullBack) in new[]
                        {
                            (from, neighbours.FromGroupGrade, inputA, legA, 'a', fromFadeIn, 0L, false),
                            (to, neighbours.ToGroupGrade, inputB, legB, 'b', 0L, toFadeOut, true),
                        })
                        {
                            string legLabel = $"x{layerNumber}{side}";
                            TransformFilterBuilder.LayerChain chain = TransformFilterBuilder.Build(clip, legContext, fadeIn, fadeOut);
                            string legSource = $"[{input}:v]";
                            string legPicture = leg;
                            if (effectMaskInputs.TryGetValue($"{pictureOrdinal}{side}", out List<List<int>>? legEffects))
                            {
                                legSource = RegionEffectStages(graph, clip, assets, legEffects, legSource, legLabel, leg,
                                    LegChain(clip, transition.RecordIn, transition.RecordOut, target, padToEnd: true, sourceProbe: SourceProbe(assets, clip), allowOpticalFlow: false), target, spanSec, transition.RecordIn, ref effectSlot);
                                legPicture = "null";
                            }

                            if (maskInputs.TryGetValue($"{pictureOrdinal}{side}", out List<int>? legMasks))
                            {
                                legSource = SegmentationMatte(graph, clip, legSource, legMasks, legLabel, legPicture,
                                    LegChain(clip, transition.RecordIn, transition.RecordOut, target, padToEnd: true, sourceProbe: SourceProbe(assets, clip), allowOpticalFlow: false));
                                legPicture = "null";
                            }

                            string body = ClipLayer(
                                clip, group, chain, legPicture, legLabel, target, transition.RecordIn,
                                lutFilePathFor, lutRequests, ref lutIndex, luts, stabilizePathFor, prePasses,
                                () => InputArgs(clip, assets, transition.RecordIn, transition.RecordOut, fps, continuePastEnd: !pullBack, pullBack: pullBack), threads,
                                BorderStage(clip, target), out string legOverlay);
                            graph.Add($"{legSource}{body}[{legLabel}l]");
                            graph.Add($"color=c=black@0:s={target.Width}x{target.Height}:r={target.RateArg}:d={Num(spanSec)},format=rgba[{legLabel}c]");
                            string place = legOverlay.Length == 0 ? "overlay=eof_action=pass" : $"overlay={legOverlay}:eof_action=pass";
                            graph.Add($"[{legLabel}c][{legLabel}l]{place},format=rgba[{legLabel}]");
                        }

                        graph.Add(
                            $"[x{layerNumber}a][x{layerNumber}b]xfade=transition={kind}:duration={Num(spanSec)}:offset=0," +
                            $"trim=start={Num(skipSec)}:duration={Num(durationSec)},setpts=PTS-STARTPTS,format=rgba[{label}]");
                        overlayOptions = string.Empty;
                        break;
                    }
                default:
                    continue;
            }

            if (layer.Item is MediaClip { } blended && BlendModes.FfmpegOption(blended.BlendMode) is { } blendOption)
            {
                // L5: blend in RGB (never YUV), gamma-encoded. The layer is first placed on a transparent canvas-size
                // frame with the SAME overlay geometry the plain path uses, so its alpha (opacity x fades x mask x
                // bars) rides along; blend() then runs backdrop (first input) x layer (second), and the result is
                // mixed back by the layer's alpha so transparent areas keep the backdrop.
                string n = $"b{layerNumber}";
                string place = overlayOptions.Length == 0 ? "overlay=format=rgb:eof_action=pass" : $"overlay={WithoutOverlayFormat(overlayOptions)}:format=rgb:eof_action=pass";
                graph.Add($"color=c=black@0:s={target.Width}x{target.Height}:r={target.RateArg}:d={Num(durationSec)},format=rgba[{n}c]");
                graph.Add($"[{n}c][{label}]{place},format=rgba,split=2[{n}f][{n}a]");
                graph.Add($"[{n}f]format=gbrp[{n}rgb]");
                graph.Add($"[{n}a]alphaextract[{n}al]");
                graph.Add($"{current}split=2[{n}k][{n}u]");
                graph.Add($"[{n}k]format=gbrp[{n}bk]");
                graph.Add($"[{n}bk][{n}rgb]blend={blendOption}[{n}m]");
                graph.Add($"[{n}m][{n}al]alphamerge,format=rgba[{n}x]");
                graph.Add($"[{n}u][{n}x]overlay=eof_action=pass[v{layerNumber}]");
                current = $"[v{layerNumber}]";
                layerNumber++;
                continue;
            }

            string layerRef = $"[{label}]";
            if (layer.Item is InsertClip { Matte: not null } mattedInsert)
            {
                // the plate matte keys the base under the warp (not the insert's own media), with spill bounded to the footprint.
                (List<string> matteGraph, string matteBase, string matteLayer) = InsertLayerBuilder.MatteStatements(mattedInsert, current, layerRef, $"imt{layerNumber}");
                graph.AddRange(matteGraph);
                current = matteBase;
                layerRef = matteLayer;
            }

            if (layer.Item is InsertClip { Reflections: { } insertReflections })
            {
                // the base's reflections carried onto the insert, inside the insert's alpha.
                graph.AddRange(InsertLayerBuilder.ReflectionStatements(insertReflections, current, layerRef, $"v{layerNumber}", $"ir{layerNumber}", target));
                current = $"[v{layerNumber}]";
                layerNumber++;
                continue;
            }

            string overlay = overlayOptions.Length == 0 ? "overlay=eof_action=pass" : $"overlay={overlayOptions}:eof_action=pass";
            graph.Add($"{current}{layerRef}{overlay}[v{layerNumber}]");
            current = $"[v{layerNumber}]";
            layerNumber++;
        }


        graph.Add($"{current}format=yuv420p[vout]");

        string graphText = string.Join(';', graph);
        TextFile? graphFile = null;
        if (graphText.Length > MaxInlineGraphChars)
        {
            graphFile = new TextFile(textFilePathFor(-1), graphText);
            args.AddRange(["-filter_complex_script", graphFile.Path]);
        }
        else
        {
            args.AddRange(["-filter_complex", graphText]);
        }

        args.AddRange(["-map", "[vout]", "-an"]);
        args.AddRange(TimelineRenderPresets.MezzanineVideoArgs);
        args.AddRange(["-r", target.RateArg, "-frames:v", Num(region.DurationFrames), "-movflags", "+faststart", outputPath]);

        return new RegionArgv(
            args, textFiles, graphFile,
            lutRequests.Count == 0 ? null : lutRequests,
            prePasses.Count == 0 ? null : prePasses,
            cameraProfileRequests.Count == 0 ? null : cameraProfileRequests,
            approximations.Count == 0 ? null : approximations);
    }

    /// <summary>
    /// The filter chain of one media clip's picture, from its leg (<c>trim … fps</c>) to the layer the
    /// overlay places: the P4/P5 chain unchanged when the clip has no P7 depth, else stabilise, reframe,
    /// keyer, the fitted picture, group grade, clip grade, effects, mask and corner pin. Used for an
    /// ordinary layer and for each leg of a transition (RD-6), with <paramref name="origin"/> the time
    /// origin of its stream (region start, or transition start for a leg).
    /// </summary>
    private static string ClipLayer(
        MediaClip clip,
        GradeStack? groupGrade,
        TransformFilterBuilder.LayerChain chain,
        string leg,
        string label,
        ResolvedRenderTarget target,
        long origin,
        Func<int, string> lutFilePathFor,
        List<GradeFilterBuilder.LutRequest> lutRequests,
        ref int lutIndex,
        IReadOnlyDictionary<AssetRef, CubeLut>? luts,
        Func<int, string> stabilizePathFor,
        List<PrePass> prePasses,
        Func<IEnumerable<string>> prePassInput,
        int threads,
        string borderStage,
        out string overlayOptions)
    {
        double fps = target.Fps;
        if (!HasPictureDepth(clip, groupGrade))
        {
            // The P4/P5 bytes, untouched.
            overlayOptions = chain.OverlayOptions;
            string plainRotation = TransformFilterBuilder.SourceRotationFilter(clip);
            string plainChain = StillOverlay(clip) ? WithoutClosingYuv(chain.Chain) : chain.Chain;
            string plainWhip = WhipFilters(clip, origin, fps);
            if (plainWhip.Length > 0) plainChain = $"{plainChain},{plainWhip}";
            return plainRotation.Length == 0 ? $"{leg},{plainChain}" : $"{leg},{plainRotation},{plainChain}";
        }

        List<string> parts = [leg];
        if (clip.Stabilize)
        {
            string trf = stabilizePathFor(prePasses.Count);
            List<string> pass = ["-y", "-nostdin", "-hide_banner", "-loglevel", "error", "-threads", Num(threads)];
            pass.AddRange(prePassInput());
            pass.AddRange(["-vf", $"{leg},{StabilizeFilter.Detect(trf)}", "-f", "null", "-"]);
            prePasses.Add(new PrePass(pass, trf));
            parts.Add(StabilizeFilter.Transform(trf));
        }

        Add(parts, TransformFilterBuilder.SourceRotationFilter(clip));
        Add(parts, GradeFilterBuilder.Reframe(clip.Reframe, target.Width, target.Height));
        Add(parts, GradeFilterBuilder.Keyer(clip.Keyer));
        // Alpha from a keyer, a mask or a corner pin must survive to the overlay: drop the
        // chain's closing yuv420p and end in rgba instead.
        bool alpha = clip.Keyer is not null || clip.Mask is not null || clip.CornerPin is not null || HasRoundedBorder(clip.Border);
        string picture = alpha || StillOverlay(clip) ? WithoutClosingYuv(chain.Chain) : chain.Chain;
        // RD-4: the P4 fit pads with opaque black; with alpha the bars must be transparent
        // (still padded to the canvas, so mask fractions stay canvas fractions).
        if (alpha && chain.UsesP4Fit) picture = TransparentFit(target);
        // with a border, the picture is split after the fit: grade, effects and mask come next, then the border (so its colour is
        // never graded, as the compile's inset border is not), then the rest of the transform (scale, rotate, opacity) so the border moves with the clip.
        string afterBorder = string.Empty;
        if (borderStage.Length > 0 && !chain.UsesP4Fit)
        {
            string fit = $"scale={target.Width}:{target.Height}:force_original_aspect_ratio=decrease";
            int cut = picture.IndexOf(fit, StringComparison.Ordinal);
            if (cut >= 0)
            {
                afterBorder = picture[(cut + fit.Length)..].TrimStart(',');
                picture = picture[..(cut + fit.Length)];
            }
        }

        string depthScale = string.Empty;
        bool animatedScale = clip.Transform?.Scale?.Keys is { Count: > 0 };
        bool graded = GradeFilterBuilder.IsActive(clip.Grade) || GradeFilterBuilder.IsActive(groupGrade);
        if (animatedScale && graded && borderStage.Length == 0 && !alpha && clip.Mask is null && clip.CornerPin is null)
        {
            const string depthScaleMarker = "scale=w='trunc(";
            int cut = picture.IndexOf(depthScaleMarker, StringComparison.Ordinal);
            if (cut >= 0)
            {
                depthScale = picture[cut..];
                picture = picture[..cut].TrimEnd(',');
            }
        }

        Add(parts, picture);
        Add(parts, WhipFilters(clip, origin, fps));
        Add(parts, GradeFilterBuilder.Build(groupGrade, lutFilePathFor, lutRequests, ref lutIndex, $"{label}g", origin, fps, luts));
        Add(parts, GradeFilterBuilder.Build(clip.Grade, lutFilePathFor, lutRequests, ref lutIndex, $"{label}c", origin, fps, luts));
        Add(parts, GradeFilterBuilder.Effects(clip.Effects));
        Add(parts, GradeFilterBuilder.Mask(clip.Mask));
        Add(parts, borderStage);
        Add(parts, depthScale);
        Add(parts, afterBorder);
        if (clip.CornerPin is not null)
        {
            // The pin wants the whole canvas as its source: pad the fitted picture first.
            Add(parts, $"pad={target.Width}:{target.Height}:(ow-iw)/2:(oh-ih)/2:color=0x00000000");
            Add(parts, GradeFilterBuilder.CornerPin(clip.CornerPin, target.Width, target.Height));
        }

        if (alpha) parts.Add("format=rgba");
        overlayOptions = clip.CornerPin is not null ? string.Empty : chain.OverlayOptions;
        return string.Join(',', parts);
    }

    /// <summary>The mask tracks a segmentation mask names, in the order the document lists them; a missing one is a programming error (the step executor verifies them first).</summary>
    private static IEnumerable<LocalSegmentationMask> ResolveMasks(ShapeMask mask, IReadOnlyDictionary<SegmentationMaskRef, LocalSegmentationMask>? resolved)
    {
        foreach (string trackId in mask.TrackIds ?? [])
        {
            if (mask.AnalysisStepResultId is not { } analysis || resolved is null || !resolved.TryGetValue(new SegmentationMaskRef(analysis, trackId), out LocalSegmentationMask? local))
                throw new InvalidOperationException("A segmentation mask track was not verified and staged before rendering.");
            yield return local;
        }
    }

    /// <summary>
    /// the segmentation matte as graph stages. Each named track's FFV1 gray mask is read on the clip's
    /// own source clock (same seek, trim, reverse and rate as its picture), the tracks are unioned
    /// (<c>blend=lighten</c>), inverted and feathered (<see cref="RegionEffectFilterBuilder.BuildMaskHelperChain"/>:
    /// invert, then <c>gblur</c> on the MASK), and <c>alphamerge</c>d onto the picture at SOURCE geometry — before
    /// the clip's own crop/transform, so the matte follows the picture it was cut from. Returns the label the
    /// remaining chain reads.
    /// </summary>
    private static string SegmentationMatte(
        List<string> graph, MediaClip clip, string pictureSource, IReadOnlyList<int> maskInputs, string label, string pictureLeg, string maskLeg)
    {
        if (clip.Stabilize)
            throw new InvalidOperationException("A segmentation mask cannot be combined with stabilisation.");
        ShapeMask mask = clip.Mask!;
        for (int k = 0; k < maskInputs.Count; k++)
            graph.Add($"[{maskInputs[k]}:v]{maskLeg},format=gray[{label}mk{k}]");

        string union = $"[{label}mk0]";
        for (int k = 1; k < maskInputs.Count; k++)
        {
            string next = $"[{label}mu{k}]";
            graph.Add($"{union}[{label}mk{k}]blend=all_mode=lighten{next}");
            union = next;
        }

        graph.Add(RegionEffectFilterBuilder.BuildMaskHelperChain(union, $"[{label}mh]", mask.Invert, mask.FeatherPx, 1.0));
        graph.Add($"{pictureSource}{pictureLeg},format=rgba[{label}pic]");
        graph.Add($"[{label}pic][{label}mh]alphamerge[{label}sm]");
        return $"[{label}sm]";
    }

    /// <summary>
    /// Magic blur: each enabled <c>regionEffects</c> entry, in order, as graph stages. The picture leg is decoded
    /// (trim/rate/fps) and the effect is applied through the entry's segmentation matte AT SOURCE GEOMETRY — before
    /// the clip's own crop/transform/grade/effects (exactly where the segmentation matte is cut), so the effect
    /// follows the object through every later transform. The mask streams are read on the clip's source clock
    /// like <see cref="SegmentationMatte"/>'s (union of the entry's tracks, invert + feather via
    /// <see cref="RegionEffectFilterBuilder.BuildMaskHelperChain"/>). Known limits: the effect chain composites in
    /// yuv420p, so a source's own alpha is dropped; a render-only feature (the preview cannot show it).
    /// Returns the label the remaining chain reads (it has already consumed <paramref name="pictureLeg"/>).
    /// </summary>
    private static string RegionEffectStages(
        List<string> graph, MediaClip clip, IReadOnlyDictionary<AssetRef, LocalAsset> assets, IReadOnlyList<List<int>> entryInputs,
        string pictureSource, string label, string pictureLeg, string maskLeg, ResolvedRenderTarget target, double legDurationSec, long originFrame, ref int effectSlot)
    {
        if (clip.Stabilize)
            throw new InvalidOperationException("A region effect cannot be combined with stabilisation.");
        MediaProbeResult probe = assets[clip.AssetRef].Probe;
        IReadOnlyList<RegionClipEffect> effects = EnabledRegionEffects(clip);
        string current = $"[{label}rp]";
        graph.Add($"{pictureSource}{pictureLeg}{current}");
        for (int e = 0; e < effects.Count; e++)
        {
            RegionClipEffect effect = effects[e];
            int slot = effectSlot++;
            string prefix = $"{label}re{e}";
            IReadOnlyList<int> inputs = entryInputs[e];
            for (int k = 0; k < inputs.Count; k++)
                graph.Add($"[{inputs[k]}:v]{maskLeg},format=gray[{prefix}mk{k}]");
            string union = $"[{prefix}mk0]";
            for (int k = 1; k < inputs.Count; k++)
            {
                string next = $"[{prefix}mu{k}]";
                graph.Add($"{union}[{prefix}mk{k}]blend=all_mode=lighten{next}");
                union = next;
            }

            graph.Add(RegionEffectFilterBuilder.BuildMaskHelperChain(union, $"[{prefix}mh]", effect.Mask.Invert, effect.Mask.FeatherPx, effect.Opacity));
            string output = $"[{prefix}o]";
            string maskLabel = $"[{prefix}mh]";
            RegionEffect word = ToRegionEffect(effect.Effect);
            string Chain(string i, string o) => RegionEffectFilterBuilder.BuildEffectChain(
                i, maskLabel, o, slot, word, probe.Width, probe.Height, effect.Strength, target.RateArg, legDurationSec);
            // a window (fromId/toId resolved to timeline frames by RegionEffectWindowResolver) gates the effect exactly as the compile's RegionEffectWindows does.
            RegionEffectWindow? window = RegionEffectWindowResolver.ToWindow(effect, originFrame, target.Fps);
            graph.Add(window is null ? Chain(current, output) : window.Wrap(current, output, slot, Chain));
            current = output;
        }

        return current;
    }

    /// <summary>The overlay options without their <c>format=</c> option: the blend overlay sets its own (<c>format=rgb</c>), and a second one is a duplicate option.</summary>
    private static string WithoutOverlayFormat(string options) =>
        string.Join(':', options.Split(':').Where(o => !o.StartsWith("format=", StringComparison.Ordinal)));

    /// <summary>The P4 fit (aspect kept, centred on the canvas) with transparent bars instead of black ones.</summary>
    private static string TransparentFit(ResolvedRenderTarget target) =>
        $"scale={target.Width}:{target.Height}:force_original_aspect_ratio=decrease,format=rgba,pad={target.Width}:{target.Height}:(ow-iw)/2:(oh-ih)/2:color=0x00000000,setsar=1";

    /// <summary>
    /// the duration-neutral whip at a clip's edges as the compile's own <c>scroll</c> and sideways <c>gblur</c>, gated to the whip's
    /// frames on the region's own clock. The slide is <see cref="ClipWhip.FromOffset"/> to <see cref="ClipWhip.ToOffset"/> over
    /// <see cref="ClipWhip.Frames"/> frames (a straight line, the compile's <c>linear</c> easing), each a fraction of the canvas width;
    /// the blur has <see cref="ClipWhip.BlurSigma"/> pixels sideways. Empty when the clip carries no whip or the region holds none of its frames.
    /// </summary>
    public static string WhipFilters(MediaClip clip, long regionStart, double fps)
    {
        if (clip.Whips is not { Count: > 0 } whips || fps <= 0) return string.Empty;
        List<string> parts = [];
        foreach (ClipWhip whip in whips)
        {
            if (whip is null || whip.Frames <= 0) continue;
            long windowStart = whip.Side == ClipWhip.SideOut ? clip.RecordOut - whip.Frames : clip.RecordIn;
            long windowEnd = windowStart + whip.Frames;
            long from = Math.Max(windowStart, regionStart);
            long to = windowEnd;
            if (to <= from) continue;
            double step = whip.Frames <= 1 ? 0 : (whip.ToOffset - whip.FromOffset) / (whip.Frames - 1);
            double first = whip.FromOffset + step * (from - windowStart);
            string gate = $"enable='gte(n,{from - regionStart})*lt(n,{to - regionStart})'";
            parts.Add(
                $"scroll=horizontal={Num(Math.Round(step, 5))}:hpos={Num(Math.Round(Wrap(first), 5))}:{gate}," +
                $"gblur=sigma={Num(whip.BlurSigma)}:sigmaV=0:steps=2:{gate}");
        }

        return string.Join(',', parts);
    }

    private static double Wrap(double position) => ((position % 1.0) + 1.0) % 1.0;

    private static void Add(List<string> parts, string filter)
    {
        if (!string.IsNullOrEmpty(filter)) parts.Add(filter);
    }

    /// <summary>
    /// The <c>-ss/-t/-i</c> for one leg of a clip over timeline <c>[start, stop)</c>: a coarse seek before
    /// the input (fast), with an exact trim inside the graph (accurate). The extra 0.5 s read keeps the
    /// decoder from starving at the trim's end on long-GOP sources. A reversed clip reads its span from
    /// the lowest source frame; a held clip reads one frame at <c>sourceIn</c>.
    /// </summary>
    private static IEnumerable<string> InputArgs(
        MediaClip clip, IReadOnlyDictionary<AssetRef, LocalAsset> assets, long start, long stop, double fps,
        bool continuePastEnd = false, bool pullBack = false)
    {
        LocalAsset asset = assets[clip.AssetRef];
        if (StillImageClip.IsImagePath(asset.LocalPath) || StillImageClip.IsImageProbe(asset.Probe))
            return [.. UserMediaInputFormats.InputOptions(), "-loop", "1", "-framerate", Num(fps), "-i", asset.LocalPath];

        return InputArgsAt(asset.LocalPath, clip, start, stop, fps, continuePastEnd, pullBack, asset.Probe.DurationSec, CarriesVp9Alpha(asset.Probe));
    }

    private static bool CarriesVp9Alpha(MediaProbeResult probe) =>
        string.Equals(probe.VideoCodec, "vp9", StringComparison.OrdinalIgnoreCase) && AlphaPixelFormats.HasAlpha(probe.PixFmt, probe.AlphaModeTag);

    /// <summary>
    /// <see cref="InputArgs"/> for an arbitrary local file read on the clip's SOURCE clock: a segmentation
    /// mask video is source-time aligned, so it takes exactly the seek its clip's picture takes.
    /// </summary>
    private static IEnumerable<string> InputArgsAt(
        string localPath, MediaClip clip, long start, long stop, double fps, bool continuePastEnd, bool pullBack, double sourceDurationSec = 0, bool vp9Alpha = false)
    {
        double rate = Rate(clip);
        double spanSec = (stop - start) * rate / fps;

        if (clip.Hold)
        {
            return [.. UserMediaInputFormats.InputOptions(), "-ss", Num(clip.SourceIn / fps), "-t", Num(Math.Max(0.5, 2.0 / fps)), "-i", localPath];
        }

        double sourceStartFrames;
        if (clip.Reverse)
        {
            // Lowest source frame of the span: counted back from the clip's end (pullBack/continue
            // simply extend the span the planner already expressed through start/stop).
            sourceStartFrames = clip.SourceIn + (clip.RecordOut - stop) * rate;
        }
        else if (pullBack)
        {
            // The incoming leg of a transition: `start` lies BEFORE the clip's recordIn.
            sourceStartFrames = clip.SourceIn - (clip.RecordIn - start) * rate;
        }
        else
        {
            // Ordinary leg, or the outgoing leg of a transition continuing past its recordOut.
            sourceStartFrames = clip.SourceIn + (start - clip.RecordIn) * rate;
        }

        _ = continuePastEnd;
        double sourceStartSec = Math.Max(0, sourceStartFrames) / fps;
        IEnumerable<string> loop = clip.Overlay is not null && !clip.Hold && sourceDurationSec > 0 && spanSec > sourceDurationSec ? ["-stream_loop", "-1"] : [];
        IEnumerable<string> decoder = vp9Alpha ? ["-c:v", "libvpx-vp9"] : [];
        return [.. UserMediaInputFormats.InputOptions(), .. loop, .. decoder, "-ss", Num(sourceStartSec), "-t", Num(spanSec + 0.5), "-i", localPath];
    }

    /// <summary>
    /// The per-leg chain that turns an input into a region-length stream at the target rate:
    /// <c>trim,setpts[,reverse][,setpts=PTS/rate],fps</c> — or, held, one frame looped. With
    /// <paramref name="padToEnd"/> the leg is padded with its last frame to the span (a transition
    /// leg whose source runs out must not shorten the <c>xfade</c>).
    /// </summary>
    private static string LegChain(MediaClip clip, long start, long stop, ResolvedRenderTarget target, bool padToEnd = false, bool allowOpticalFlow = true, MediaProbeResult? sourceProbe = null)
    {
        double fps = target.Fps;
        double spanSec = (stop - start) / fps;
        double rate = Rate(clip);

        if (clip.Hold)
        {
            return $"trim=end_frame=1,setpts=PTS-STARTPTS,loop=loop=-1:size=1:start=0,setpts=N/({target.RateArg})/TB,trim=end_frame={stop - start},fps={target.RateArg}";
        }

        string reframe = ReframeZoompanStage(clip, sourceProbe, start, stop, target);
        string reframePrefix = reframe.Length == 0 ? string.Empty : reframe + ",";

        // P7: a slowed clip asking for optical flow interpolates the new frames instead of repeating them.
        string retime = rate == 1.0
            ? string.Empty
            : allowOpticalFlow && clip.RetimeQuality == "opticalFlow" && rate < 1.0
                ? $"setpts=PTS/{Num(rate)},minterpolate=fps={target.RateArg}:mi_mode=mci:mc_mode=aobmc:vsbmc=1,"
                : $"setpts=PTS/{Num(rate)},";
        string reverse = clip.Reverse ? "reverse,setpts=PTS-STARTPTS," : string.Empty;
        string pad = padToEnd ? $"tpad=stop=-1:stop_mode=clone,trim=duration={Num(spanSec)}," : string.Empty;
        return $"trim=duration={Num(spanSec * rate)},setpts=PTS-STARTPTS,{reframePrefix}{reverse}{retime}fps={target.RateArg}{(pad.Length == 0 ? string.Empty : "," + pad.TrimEnd(','))}";
    }

    private static MediaProbeResult? SourceProbe(IReadOnlyDictionary<AssetRef, LocalAsset> assets, MediaClip clip) =>
        assets.TryGetValue(clip.AssetRef, out LocalAsset? asset) ? asset.Probe : null;

    /// <summary>
    /// The compile's own <c>fps,zoompan</c> crop for a carried reframe (its exact key times, zoom and centre on the clip's source clock),
    /// run on the source window before the fit so the picture is sampled and eased exactly as the compile samples it. Empty unless the
    /// clip carries a reframe track and its source size is known.
    /// </summary>
    private static string ReframeZoompanStage(MediaClip clip, MediaProbeResult? probe, long start, long stop, ResolvedRenderTarget target)
    {
        ReframeZoompanTrack? track = clip.ReframeZoompan;
        if (track is null || probe is null || probe.Width <= 0 || probe.Height <= 0) return string.Empty;
        if (clip.Crop is not null || clip.Border is not null || (clip.SourceRotation is { } rotation && rotation != 0))
            return string.Empty;

        double fps = target.Fps, rate = Rate(clip);
        double spanSec = (stop - start) / fps * rate;
        double legOffset = (start - clip.RecordIn) / fps * rate;
        double windowStart = track.StartSec - legOffset;
        double from = Math.Max(0, windowStart);
        double to = track.EndSec - legOffset;
        List<ReframeKeyframe> frames = [];
        foreach (ReframeZoompanKey key in track.Keys)
        {
            double at = windowStart + key.AtSec;
            if (at < -1e-9 || at > spanSec + 1e-9) continue;
            ReframeEasing easing = Enum.TryParse(key.Easing, ignoreCase: true, out ReframeEasing parsed) && Enum.IsDefined(parsed) ? parsed : ReframeEasing.Linear;
            frames.Add(new ReframeKeyframe(Math.Max(0, at) - from, key.Zoom, key.CenterX, key.CenterY, easing));
        }

        if (frames.Count < 2 || to <= from) return string.Empty;
        double? reframeTo = to >= spanSec - 1e-9 ? null : to;
        VideoReframe reframe = new(0, from, reframeTo, frames);
        return ReframeFilterBuilder.ZoompanStage([reframe], 0, spanSec, probe.Width, probe.Height, target.Rate.Num, target.Rate.Den)
            ?? string.Empty;
    }

    private static string GeneratorColour(GeneratorClip generator)
    {
        if (generator.GeneratorConfig is { } config && config.TryGetValue("color", out object? value))
        {
            string? text = value switch
            {
                string s => s,
                System.Text.Json.JsonElement { ValueKind: System.Text.Json.JsonValueKind.String } el => el.GetString(),
                _ => null
            };
            if (text is not null && HexColor.IsMatch(text)) return text;
        }

        return "#000000";
    }

    private static string FlashFrameSource(GeneratorClip flash, long regionStartFrame, ResolvedRenderTarget target, double durationSec)
    {
        string colour = GeneratorColour(flash).ToUpperInvariant() switch
        {
            "#FFFFFF" => "white",
            "#000000" => "black",
            var hex => hex
        };
        long frame = Math.Max(0, flash.RecordIn - regionStartFrame);
        return $"color=c=black@0:s={target.Width}x{target.Height}:r={target.RateArg}:d={Num(durationSec)},format=rgba," +
               $"drawbox=x=0:y=0:w=iw:h=ih:color={colour}:t=fill:enable='eq(n,{frame})':replace=1,setsar=1";
    }

    /// <summary>A generator as a filter source of the region's length at the canvas size and rate.</summary>
    private static string GeneratorSource(GeneratorClip generator, ResolvedRenderTarget target, double durationSec)
    {
        string size = $"s={target.Width}x{target.Height}:r={target.RateArg}:d={Num(durationSec)}";
        switch (generator.GeneratorType)
        {
            case "bars":
                return $"smptehdbars={size}";
            case "testsrc":
                return $"testsrc2={size}";
            default:
                return $"color=c={GeneratorColour(generator)}:{size}";
        }
    }

    private static double Fraction(double value) => double.IsFinite(value) ? Math.Clamp(value, 0, 1) : 0;

    private static bool HasLineBreak(string? text) => text is not null && text.AsSpan().IndexOfAny('\n', '\r') >= 0;

    private static double Rate(MediaClip clip) => SegmentPlanner.EffectiveRate(clip);

    /// <summary>The look S12 gives a title: its size, the template decoration, and (when the box can be computed) the accent rectangle and where the text sits in it.</summary>
    private sealed record TitleLook(int FontSize, string Decoration, string? AccentBox, string? PositionOverride, bool Approximate);

    /// <summary>
    /// the compile's title box, size policy and legibility floor, from the document's validated fields.
    /// A box is the compile's own accent pair (<c>DrawtextFilterBuilder</c>): a filled drawbox of its fixed rectangle
    /// (<c>ComputeAccentBoxPixels</c>, 82 % of the width by 16 % of the height, anchored top, centre or bottom) with the text
    /// centred in it. That needs numbers, so it is used where the title's placement is a centred preset (a centred 3x3 position, or
    /// no position with a plain/boxed/outline template). Where the position is a text-size expression (a left or right
    /// column, lowerThird) the box stays drawtext's <c>box=1</c> and the title is reported as approximate. <c>fitWidth</c> sizes the
    /// longest line to the frame width (less the box padding), <c>autoShrink</c> only ever shrinks to fit; the floor is a cap height
    /// (a fraction of the canvas height) through <c>OverlayTextSizing</c>, as <c>MinOverlayCapHeightPct</c> is. Every number is clamped.
    /// </summary>
    private static TitleLook TitleParity(TitleClip title, string text, int fontSize, string decoration, ResolvedRenderTarget target)
    {
        int padPx = 0;
        string? accent = null, positionOverride = null;
        bool approximate = false;
        if (title.Box is { } box)
        {
            double padding = double.IsFinite(box.Padding) ? Math.Clamp(box.Padding, 0, 0.2) : 0.02;
            double opacity = double.IsFinite(box.Opacity) ? Math.Clamp(box.Opacity, 0, 1) : 0.6;
            string boxColor = HexColor.IsMatch(box.Color ?? string.Empty) ? box.Color! : "#000000";
            padPx = (int)Math.Round(padding * target.Height);

            string? anchor = CenteredAnchor(title);
            if (anchor is not null)
            {
                (int bx, int by, int bw, int bh) = DrawtextFilterBuilder.ComputeAccentBoxPixels(new VideoAnalysisRect(0, 0, 1, 1), "CenterBand", target.Width, target.Height, anchor: anchor);
                accent = $"drawbox=x={bx}:y={by}:w={bw}:h={bh}:color={boxColor}@{Num(opacity)}:t=fill";
                positionOverride = $"x={bx}+({bw}-text_w)/2:y={by}+({bh}-text_h)/2";
                decoration = decoration.StartsWith("box=1", StringComparison.Ordinal) ? "borderw=0" : decoration;
            }
            else
            {
                decoration = $"box=1:boxcolor={boxColor}@{Num(opacity)}:boxborderw={padPx}";
                approximate = true;
            }
        }

        if (title.SizePolicy is "fitWidth" or "autoShrink")
        {
            int longest = Math.Max(1, text.Split('\n').Max(l => l.Length));
            double available = Math.Max(8, target.Width * 0.9 - 2 * padPx);
            int fit = ClampFontSize(available / (longest * 0.6), target.Height);
            fontSize = title.SizePolicy == "fitWidth" ? fit : Math.Min(fontSize, fit);
        }

        if (title.LegibilityFloor is { } floor && double.IsFinite(floor) && floor > 0)
        {
            // The floor is a cap height (percent of the canvas height), as the compile's MinOverlayCapHeightPct is: the font size whose
            // capitals reach it, through the same OverlayTextSizing the compile uses.
            fontSize = Math.Max(fontSize, OverlayTextSizing.FontPxForCap(target.Height, OverlayTextSizing.ClampMinCap(floor * 100)));
        }

        return new TitleLook(fontSize, decoration, accent, positionOverride, approximate);
    }

    /// <summary>The compile's anchor word ("Top"/"Center"/"Bottom") when the title is horizontally centred, else null (its x is a text-size expression of a column or a template).</summary>
    private static string? CenteredAnchor(TitleClip title)
    {
        if (title.Position is not null && title.Template is not ("lowerThird" or "card") && EditTimelineValidator.TextPositions.Contains(title.Position))
        {
            if (title.Position.EndsWith("Left", StringComparison.Ordinal) || title.Position.EndsWith("Right", StringComparison.Ordinal)) return null;
            return title.Position.StartsWith("top", StringComparison.Ordinal) ? "Top" : title.Position.StartsWith("bottom", StringComparison.Ordinal) ? "Bottom" : "Center";
        }

        return title.Template is "lowerThird" ? null : "Center";
    }

    private static bool HasRoundedBorder(ClipBorder? border) =>
        border is not null && double.IsFinite(border.Width) && border.Width > 0 && double.IsFinite(border.Radius) && border.Radius > 0;

    /// <summary>
    /// a media overlay's border, as the compile draws an inset's (<c>MediaOverlayFilterBuilder</c>): padded AROUND the fitted picture,
    /// after grade, effects and mask (the border is never graded) and before the transform's scale, rotate and opacity (it moves with the clip).
    /// The picture is already at output size here, so the document's width is output pixels, clamped to the validator's 0..0.1 of the canvas
    /// width (at least one pixel) and divided by the clip's STATIC transform scale (clamped to 0.05..4), so it lands at that width after the
    /// scale; an animated scale is not compensated. A radius (the validator's 0..0.5 of the canvas width, divided the same way and held, in
    /// the filter, to half the padded picture's short side) rounds the outer corners: the outside goes transparent and the ring is painted
    /// (geq on rgba). Empty when there is no border.
    /// </summary>
    private static string BorderStage(MediaClip clip, ResolvedRenderTarget target)
    {
        ClipBorder? border = clip.Border;
        if (border is null || !double.IsFinite(border.Width) || border.Width <= 0) return string.Empty;

        double scale = clip.Transform?.Scale is { Keys: null or { Count: 0 } } fixedScale && fixedScale.Value is { } v && double.IsFinite(v) && v > 0 ? Math.Clamp(v, 0.05, 4) : 1;
        double outputPx = Math.Max(1, Math.Round(Math.Clamp(border.Width, 0, 0.1) * target.Width));
        int px = Math.Max(1, (int)Math.Round(outputPx / scale));
        string color = HexColor.IsMatch(border.Color ?? string.Empty) ? border.Color! : "#FFFFFF";
        if (!HasRoundedBorder(border)) return $"pad=iw+{px * 2}:ih+{px * 2}:{px}:{px}:color=0x{color[1..]}";

        int radius = Math.Max(1, (int)Math.Round(Math.Clamp(border.Radius, 0, 0.5) * target.Width / scale));
        string red = Convert.ToInt32(color.Substring(1, 2), 16).ToString(CultureInfo.InvariantCulture);
        string green = Convert.ToInt32(color.Substring(3, 2), 16).ToString(CultureInfo.InvariantCulture);
        string blue = Convert.ToInt32(color.Substring(5, 2), 16).ToString(CultureInfo.InvariantCulture);
        // e = distance inside the rounded edge: past the corner arc it is radius minus the distance to the arc's centre, elsewhere the
        // distance to the nearest straight edge.
        string r = $"min({radius},min(W,H)/2)";
        string cx = "min(X,W-1-X)", cy = "min(Y,H-1-Y)";
        string d = $"hypot(max({r}-{cx},0),max({r}-{cy},0))";
        string e = $"if(gt({d},0),{r}-{d},min({cx},{cy}))";
        string ring = $"clip({px}-{e},0,1)";
        return $"format=rgba,pad=iw+{px * 2}:ih+{px * 2}:{px}:{px}:color=0x00000000," +
            $"geq=r='r(X,Y)*(1-{ring})+{red}*{ring}':g='g(X,Y)*(1-{ring})+{green}*{ring}':b='b(X,Y)*(1-{ring})+{blue}*{ring}':a='max(alpha(X,Y),{ring}*255)*clip({e}+0.5,0,1)'";
    }

    private static int ClampFontSize(double requested, int canvasHeight)
    {
        if (!double.IsFinite(requested) || requested <= 0) requested = canvasHeight * 0.06;
        return (int)Math.Round(Math.Clamp(requested, 8, Math.Max(8, canvasHeight * 0.5)));
    }

    /// <summary>
    /// Escapes a path for use inside a single-quoted filter option. Paths are the renderer's own
    /// scratch paths, so this is belt-and-braces, not the boundary.
    /// </summary>
    private static string EscapeFilterPath(string path) =>
        WindowsFilterPath.Matches(path) ? WindowsFilterPath.Escape(path) : path.Replace("\\", "\\\\").Replace("'", "\\'").Replace(":", "\\:");

    /// <summary>The bundled file of a caption font the compile kept, from the closed catalogue; null keeps the render's own font.</summary>
    internal static string? CaptionFontFile(string? font, string? fontsDir)
    {
        if (string.IsNullOrWhiteSpace(font) || string.IsNullOrWhiteSpace(fontsDir)
            || !Enum.TryParse(font, ignoreCase: true, out CaptionFont wanted)) return null;
        string? fileName = CaptionFontCatalog.Get(wanted).FileName;
        return fileName is not null && File.Exists(Path.Combine(fontsDir, fileName)) ? Path.Combine(fontsDir, fileName) : null;
    }

    private static bool StillOverlay(MediaClip clip) => clip.Overlay is not null && clip.Hold;

    private static string WithoutClosingYuv(string chain) =>
        chain.EndsWith(",format=yuv420p", StringComparison.Ordinal) ? chain[..^",format=yuv420p".Length] : chain;

    /// <summary>
    /// a media overlay's chain and overlay options, built the way the compile builds an inset: the content (the source's own
    /// aspect inside the contain-fitted layer) is scaled into a box that is a fraction of the safe width (capped by the safe
    /// height), pinned at its pad anchor inside the safe rectangle, and faded by its opacity. A card fills the frame at 0:0.
    /// </summary>
    internal static (string Chain, string Options) MediaOverlayGeometry(
        MediaOverlay overlay, MediaProbeResult probe, ResolvedRenderTarget target, ClipBorder? border = null)
    {
        double opacity = Math.Clamp(overlay.Opacity, 0, 1);
        string fade = opacity < 1 ? $",colorchannelmixer=aa={Num(opacity)}" : string.Empty;
        if (overlay.Form == "card") return ($"format=rgba{fade}", "x=0:y=0");

        int canvasW = target.Width, canvasH = target.Height;
        double srcW = probe.Width > 0 ? probe.Width : canvasW, srcH = probe.Height > 0 ? probe.Height : canvasH;
        // The contain-fitted content rectangle inside the canvas-shaped layer.
        double fit = Math.Min(canvasW / srcW, canvasH / srcH);
        int contentW = Math.Clamp(Even(srcW * fit), 2, canvasW), contentH = Math.Clamp(Even(srcH * fit), 2, canvasH);

        if (overlay.Box is { } box)
        {
            int boxW = Math.Max(2, (int)Math.Round(box.Width * canvasW)), boxH = Math.Max(2, (int)Math.Round(box.Height * canvasH));
            int boxX = Math.Clamp((int)Math.Round(box.X * canvasW), 0, Math.Max(0, canvasW - boxW)), boxY = Math.Clamp((int)Math.Round(box.Y * canvasH), 0, Math.Max(0, canvasH - boxH));
            return ($"scale={boxW}:{boxH}:flags=bilinear,format=rgba{fade}", $"x={boxX}:y={boxY}");
        }

        if (overlay.SafeMargin is { } margin) return CompileInset(overlay, margin, border, (int)srcW, (int)srcH, target, fade);
        (int safeW, int safeH) = ReframeFilterBuilder.SafeBox(canvasW, canvasH, 0.04);
        int safeX = Math.Max(0, (canvasW - safeW) / 2 / 2 * 2), safeY = Math.Max(0, (canvasH - safeH) / 2 / 2 * 2);
        double targetW = safeW * Math.Clamp(overlay.Size, 0.001, 1);
        double targetH = targetW * contentH / contentW;
        if (targetH > safeH)
        {
            targetH = safeH;
            targetW = targetH * contentW / contentH;
        }

        int w = Math.Min(safeW, Even(targetW)), h = Math.Min(safeH, Even(targetH));
        string anchor = overlay.Anchor ?? "bottomRight";
        int x = anchor.EndsWith("Left", StringComparison.Ordinal) ? safeX
            : anchor.EndsWith("Right", StringComparison.Ordinal) ? safeX + safeW - w
            : safeX + ((safeW - w) / 2);
        int y = anchor.StartsWith("top", StringComparison.Ordinal) ? safeY
            : anchor.StartsWith("bottom", StringComparison.Ordinal) ? safeY + safeH - h
            : safeY + ((safeH - h) / 2);
        string crop = contentW == canvasW && contentH == canvasH ? string.Empty : $"crop={contentW}:{contentH}:{(canvasW - contentW) / 2}:{(canvasH - contentH) / 2},";
        return ($"{crop}scale={w}:{h},format=rgba{fade}", $"x={x}:y={y}");
    }

    /// <summary>
    /// An inset placed as the compile places one (<c>MediaOverlayFilterBuilder.ComputeInsetBox</c> and its chain): the safe rectangle of the
    /// overlay's margin, the box at the size word's fraction of its width and the content's aspect, the picture fitted into the box and padded
    /// to it at its top-left corner (black), then the clip border (a fraction of the canvas width, whole pixels) padded around the box in its
    /// own colour, then the fade; the padded layer is placed so the picture sits at the box.
    /// </summary>
    private static (string Chain, string Options) CompileInset(
        MediaOverlay overlay, double margin, ClipBorder? border, int srcW, int srcH, ResolvedRenderTarget target, string fade)
    {
        int canvasW = target.Width, canvasH = target.Height;
        double m = Math.Clamp(double.IsFinite(margin) ? margin : 0.15, 0, 0.15);
        (int safeW, int safeH) = ReframeFilterBuilder.SafeBox(canvasW, canvasH, m);
        int safeX = Math.Max(2, Math.Max(0, (canvasW - safeW) / 2) & ~1), safeY = Math.Max(2, Math.Max(0, (canvasH - safeH) / 2) & ~1);
        // The box follows the picture's own aspect (as the compile's does), not the canvas-shaped layer's.
        double targetW = safeW * Math.Clamp(overlay.Size, 0.001, 1);
        double targetH = targetW * srcH / srcW;
        if (targetH > safeH)
        {
            targetH = safeH;
            targetW = targetH * srcW / srcH;
        }

        int w = Math.Min(safeW, Even(targetW)), h = Math.Min(safeH, Even(targetH));
        string anchor = overlay.Anchor ?? "bottomRight";
        int x = anchor.EndsWith("Left", StringComparison.Ordinal) ? safeX
            : anchor.EndsWith("Right", StringComparison.Ordinal) ? safeX + safeW - w
            : safeX + ((safeW - w) / 2);
        int y = anchor.StartsWith("top", StringComparison.Ordinal) ? safeY
            : anchor.StartsWith("bottom", StringComparison.Ordinal) ? safeY + safeH - h
            : safeY + ((safeH - h) / 2);
        // The picture's rectangle inside the canvas-shaped layer: the layer's own fit (scale to fit, rounded to the nearest pixel, padded
        // to the middle), so the crop takes exactly the picture and none of the padding.
        int fitW, fitH;
        if ((double)canvasH / srcH <= (double)canvasW / srcW)
        {
            fitH = canvasH;
            fitW = Math.Clamp((int)Math.Round(canvasH * (double)srcW / srcH, MidpointRounding.AwayFromZero), 1, canvasW);
        }
        else
        {
            fitW = canvasW;
            fitH = Math.Clamp((int)Math.Round(canvasW * (double)srcH / srcW, MidpointRounding.AwayFromZero), 1, canvasH);
        }

        // The layer is 4:2:0, and its pad puts the picture at an even offset (rounded down); the crop starts there and ends on an even
        // edge, so it keeps whole chroma pairs and none of the padding.
        int cropX = (((canvasW - fitW) / 2) & ~1), cropY = (((canvasH - fitH) / 2) & ~1);
        int cropW = Math.Max(2, ((cropX + fitW) & ~1) - cropX), cropH = Math.Max(2, ((cropY + fitH) & ~1) - cropY);
        // The compile fits the picture into the box (scale ... decrease) and pads it at the box's corner: the same sizes, rounded the same way.
        int scaledW = Math.Max(1, Math.Min(w, (int)Math.Round(h * (double)srcW / srcH, MidpointRounding.AwayFromZero)));
        int scaledH = Math.Max(1, Math.Min(h, (int)Math.Round(w * (double)srcH / srcW, MidpointRounding.AwayFromZero)));
        string crop = cropW == canvasW && cropH == canvasH ? string.Empty : $"crop={cropW}:{cropH}:{cropX}:{cropY},";
        int px = border is not null && double.IsFinite(border.Width) && border.Width > 0
            ? Math.Max(1, (int)Math.Round(Math.Clamp(border.Width, 0, 0.1) * canvasW)) : 0;
        string color = px > 0 && HexColor.IsMatch(border!.Color ?? string.Empty) ? "0x" + border.Color![1..] : "black";
        string pad = $"pad={w + (2 * px)}:{h + (2 * px)}:{px}:{px}:{color}";
        return ($"{crop}scale={scaledW}:{scaledH},{pad},format=rgba{fade}", $"x={x - px}:y={y - px}");
    }

    private static int Even(double value)
    {
        int rounded = Math.Max(2, (int)Math.Round(value, MidpointRounding.AwayFromZero));
        return rounded + (rounded & 1);
    }

    private static string Num(double value) => value.ToString("R", CultureInfo.InvariantCulture);

    private static string Num(long value) => value.ToString(CultureInfo.InvariantCulture);
}
