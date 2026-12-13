using System.Globalization;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;

namespace ReelBolt.WorkflowEngine.Services.Video.TimelineRender;

/// <summary>
/// Renders an <see cref="InsertClip"/> in a timeline region: its media is STRETCHED to the canvas-shaped layer,
/// then pinned into the (keyframed) quad with <c>perspective</c> in destination sense, on a transparent canvas,
/// and overlaid in track order. The viewer (<c>live-geometry.ts insertQuadAt</c> + the compositor) uses the same
/// rules, so preview and export agree.
/// </summary>
/// <remarks>
/// <para><b>Geometry convention.</b> A quad whose corners (the base value and every keyframe) are ALL inside
/// 0..1 is canvas fractions; anything else is document-canvas pixels. Every coordinate is then clamped to
/// -1..2 canvas fractions (<c>GradeFilterBuilder.CornerPin</c>'s clamp) before it becomes a pixel position.
/// Corner order is topLeft, topRight, bottomRight, bottomLeft; ffmpeg's x0/y0 = topLeft, x1/y1 = topRight,
/// x2/y2 = bottomLeft, x3/y3 = bottomRight. The media plays from its own first frame at the timeline rate
/// from the insert's record-in (no source offset, speed, crop, fades or opacity). A still image holds its frame.
/// The insert's chroma <c>Matte</c> keys the BASE plate under the warp, as the render plan does (<see cref="MatteStatements"/>):
/// the layer's footprint is multiplied by the plate matte so an occluder in front of the plate stays in front of the insert.</para>
/// <para>A keyed quad is one <c>perspective</c> with <c>eval=frame</c> and a piecewise expression per
/// coordinate over <c>perspective</c>'s <c>in</c> variable, which is 1-based (frame 1 is the first frame).</para>
/// </remarks>
internal static class InsertLayerBuilder
{
    private const double ClampMin = -1;
    private const double ClampMax = 2;

    /// <summary>Whether the insert has what a render needs (media or a solid fill, and a quad).</summary>
    public static bool IsRenderable(InsertClip insert) => (insert.AssetRef is not null || IsFill(insert)) && insert.Quad is not null;

    /// <summary>Whether the insert shows a solid <c>#RRGGBB</c> colour instead of a file.</summary>
    public static bool IsFill(InsertClip insert) =>
        insert.AssetRef is null && insert.ContentFill is { Length: 7 } fill && fill[0] == '#' && fill.Skip(1).All(Uri.IsHexDigit);

    /// <summary>
    /// The <c>-f lavfi -i color</c> input of a solid-fill insert over the region: the compile's own plate-guard source (a 16x16 colour at the
    /// program rate), bounded to the region so the input ends with it.
    /// </summary>
    public static IEnumerable<string> FillInputArgs(InsertClip insert, RenderRegion region, ResolvedRenderTarget target)
    {
        double spanSec = (region.EndFrame - region.StartFrame) / target.Fps;
        return ["-f", "lavfi", "-i", $"color=c=0x{insert.ContentFill![1..]}:s=16x16:r={target.RateArg}:d={Num(spanSec + 0.5)}"];
    }

    /// <summary>the extra plates that can render (own media and quad), each as a flat insert sharing the main insert's span (the matte applies to the whole composited layer).</summary>
    public static IReadOnlyList<InsertClip> PlateInserts(InsertClip insert) =>
        insert.Plates is null
            ? []
            : [.. insert.Plates
                .Where(p => p is { AssetRef: not null, Quad: not null })
                .Take(EditTimelineValidator.MaxInsertPlates)
                .Select(p => new InsertClip(insert.Id, insert.Name, insert.RecordIn, insert.RecordOut, p.AssetRef, p.Quad, true, null, null, ContentDips: insert.ContentDips))];

    /// <summary>The <c>-ss/-t/-i</c> for the insert over the region.</summary>
    public static IEnumerable<string> InputArgs(InsertClip insert, LocalAsset asset, RenderRegion region, double fps)
    {
        double spanSec = (region.EndFrame - region.StartFrame) / fps;
        double offsetSec = Math.Max(0, region.StartFrame - insert.RecordIn) / fps;
        // A still image has no length to seek into: seeking past its single frame would read nothing.
        List<string> args = [];
        if (offsetSec > 0 && asset.Probe.DurationSec > 0.5)
        {
            args.AddRange(["-ss", Num(offsetSec)]);
        }

        args.AddRange([.. UserMediaInputFormats.InputOptions(), "-t", Num(spanSec + 0.5), "-i", asset.LocalPath]);
        return args;
    }

    /// <summary>The chain from the decoded input to the warped, transparent canvas-size layer.</summary>
    public static string Chain(InsertClip insert, RenderRegion region, ResolvedRenderTarget target)
    {
        // Padded by cloning the last frame (a short or single-frame media holds), never time-shifted.
        string prefix = Prefix(region, target, insert.ContentFit);
        // The matte keys the base plate at composite time (MatteStatements), not the insert's own media.
        return prefix + Warp(insert.Quad!, region.StartFrame, target, region.EndFrame);
    }

    /// <summary>
    /// whether the insert is pinned to a MESH surface the renderer can tile (a validated, finite
    /// columns x rows grid with more than one cell). A flat or absent surface keeps the single-quad layer.
    /// </summary>
    public static bool IsMesh(InsertClip insert) =>
        insert.Surface is { Kind: "mesh", Points: { } points } surface
        && surface.Columns >= 2 && surface.Rows >= 2
        && points.Count == surface.Columns * surface.Rows
        && points.All(p => p is not null && double.IsFinite(p.X) && double.IsFinite(p.Y));

    /// <summary>
    /// whether every cell of the surface is warpable in canvas fractions: finite points, a non-zero area, no
    /// collapsed edge and one winding across every frame. Target-size independent, so a surface that passes here is
    /// never degraded to the flat quad because the render target is smaller.
    /// </summary>
    public static bool IsViableMesh(InsertSurface surface)
    {
        if (surface.Columns < 2 || surface.Rows < 2) return false;
        int cols = surface.Columns - 1;
        int rows = surface.Rows - 1;
        IEnumerable<IReadOnlyList<QuadPoint>?> grids = surface.Frames is { Count: > 0 } frames
            ? frames.Select(f => (IReadOnlyList<QuadPoint>?)f.Points)
            : [surface.Points];
        double? sign = null;
        foreach (IReadOnlyList<QuadPoint>? points in grids)
        {
            if (points is null || points.Count != surface.Columns * surface.Rows) return false;
            for (int r = 0; r < rows; r++)
            {
                for (int c = 0; c < cols; c++)
                {
                    QuadPoint[] ring =
                    [
                        points[(r * surface.Columns) + c],
                        points[(r * surface.Columns) + c + 1],
                        points[((r + 1) * surface.Columns) + c + 1],
                        points[((r + 1) * surface.Columns) + c],
                    ];
                    if (ring.Any(p => p is null || !double.IsFinite(p.X) || !double.IsFinite(p.Y))) return false;
                    double area = 0.5 * (((ring[0].X * ring[1].Y) - (ring[1].X * ring[0].Y))
                        + ((ring[1].X * ring[2].Y) - (ring[2].X * ring[1].Y))
                        + ((ring[2].X * ring[3].Y) - (ring[3].X * ring[2].Y))
                        + ((ring[3].X * ring[0].Y) - (ring[0].X * ring[3].Y)));
                    if (!double.IsFinite(area) || Math.Abs(area) < 1e-9) return false;
                    for (int e = 0; e < 4; e++)
                    {
                        QuadPoint from = ring[e], to = ring[(e + 1) % 4];
                        if (Math.Sqrt(Math.Pow(to.X - from.X, 2) + Math.Pow(to.Y - from.Y, 2)) < 1e-9) return false;
                    }

                    sign ??= Math.Sign(area);
                    if (Math.Sign(area) != sign) return false;
                }
            }
        }

        return true;
    }

    /// <summary>
    /// the statements that build a mesh insert's transparent canvas-size layer into <paramref name="outLabel"/>
    /// (port of <c>ScreenInsertMeshFilterBuilder.AppendInsert</c>, static mesh). The media is stretched to the canvas,
    /// tiled into (columns-1) x (rows-1) cells, each warped by its own <c>perspective</c> with a matching warped mask,
    /// and the cells are overlaid on a transparent canvas. Returns <c>null</c> when the surface's own grid is not
    /// warpable (the caller then renders the flat quad; the fold refuses such an insert by name before it is laid).
    /// </summary>
    public static List<string>? MeshStatements(InsertClip insert, string inLabel, string outLabel, string tag, RenderRegion region, ResolvedRenderTarget target)
    {
        InsertSurface surface = insert.Surface!;
        if (!IsViableMesh(surface)) return null;
        int cols = surface.Columns - 1;
        int rows = surface.Rows - 1;
        int cellCount = rows * cols;
        double spanSec = (region.EndFrame - region.StartFrame) / target.Fps;

        (double X, double Y)[][]? Grid(IReadOnlyList<QuadPoint>? points)
        {
            if (points is null || points.Count != surface.Columns * surface.Rows) return null;
            (double X, double Y)[][] grid = new (double X, double Y)[surface.Rows][];
            for (int r = 0; r < surface.Rows; r++)
            {
                grid[r] = new (double X, double Y)[surface.Columns];
                for (int c = 0; c < surface.Columns; c++)
                {
                    QuadPoint p = points[(r * surface.Columns) + c];
                    grid[r][c] = (
                        Math.Round(Math.Clamp(p.X, ClampMin, ClampMax) * target.Width, 2),
                        Math.Round(Math.Clamp(p.Y, ClampMin, ClampMax) * target.Height, 2));
                }
            }

            return grid;
        }

        long inputStart = Math.Max(0, region.StartFrame - insert.RecordIn);
        List<InsertMeshFrame> keyframes = [];
        if (surface.Frames is { Count: > 0 } frames)
        {
            foreach (InsertSurfaceFrame frame in frames.OrderBy(f => f.Frame))
            {
                if (Grid(frame.Points) is not { } frameGrid) return null;
                keyframes.Add(new InsertMeshFrame(frame.Frame - inputStart, frameGrid));
            }
        }
        else
        {
            if (Grid(surface.Points) is not { } grid) return null;
            keyframes.Add(new InsertMeshFrame(0, grid));
        }

        InsertMeshPlan plan = new(rows, cols, keyframes);
        ScreenInsertMeshFilterBuilder.CellPlacement[] placements = new ScreenInsertMeshFilterBuilder.CellPlacement[cellCount];
        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                placements[(r * cols) + c] = ScreenInsertMeshFilterBuilder.PlaceCell(plan, r, c, rows, cols);
            }
        }

        string split = Num(cellCount);
        string Labels(string kind) => string.Concat(Enumerable.Range(0, cellCount).Select(c => $"[{tag}{kind}{c}]"));
        List<string> graph = [];
        string head = $"[{inLabel}]{Prefix(region, target, insert.ContentFit)}";
        graph.Add($"{head}format=yuv444p,split={split}{Labels("s")}");

        string rate = target.RateArg;
        graph.Add($"color=c=black@0:s={target.Width}x{target.Height}:r={rate}:d={Num(spanSec)},format=rgba[{tag}base]");
        string current = $"[{tag}base]";
        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                int cell = (r * cols) + c;
                ScreenInsertMeshFilterBuilder.CellPlacement pl = placements[cell];
                string cw = Num(pl.CanvasWidth), ch = Num(pl.CanvasHeight), iw = Num(pl.CanvasWidth - 2), ih = Num(pl.CanvasHeight - 2);
                string perspective = ScreenInsertMeshFilterBuilder.BuildCellPerspective(pl);
                string contentPerspective = ScreenInsertMeshFilterBuilder.BuildCellPerspective(pl, cubic: true);
                string crop =
                    $"crop=w='floor(iw*{c + 1}/{cols})-floor(iw*{c}/{cols})':h='floor(ih*{r + 1}/{rows})-floor(ih*{r}/{rows})':" +
                    $"x='floor(iw*{c}/{cols})':y='floor(ih*{r}/{rows})'";

                graph.Add(
                    $"[{tag}s{cell}]{crop},scale={iw}:{ih}:flags=bicubic,format=yuv444p,pad={cw}:{ch}:1:1:black," +
                    $"{ScreenInsertFilterBuilder.SmearBorders(new ScreenInsertFilterBuilder.PrescaleRegion(pl.CanvasWidth - 2, pl.CanvasHeight - 2, 1, 1), pl.CanvasWidth, pl.CanvasHeight)}," +
                    $"{contentPerspective}[{tag}c{cell}]");
                graph.Add(
                    $"color=c=white:size={iw}x{ih}:rate={rate}:duration={Num(spanSec + 0.5)},format=gray,pad={cw}:{ch}:1:1:black,{perspective}[{tag}w{cell}]");
                string mask = $"[{tag}w{cell}]";
                graph.Add($"[{tag}c{cell}]{mask}alphamerge[{tag}p{cell}]");
                string cellOut = cell == cellCount - 1 ? $"[{tag}z]" : $"[{tag}o{cell}]";
                graph.Add($"{current}[{tag}p{cell}]overlay=x={Num(pl.OriginX)}:y={Num(pl.OriginY)}:eof_action=pass:format=auto{cellOut}");
                current = cellOut;
            }
        }

        graph.Add($"[{tag}z]format=rgba[{outLabel}]");
        return graph;
    }

    /// <summary>
    /// the plate matte, as the render plan applies it. The BASE picture below the insert is keyed
    /// (<c>ScreenInsertFilterBuilder.AppendPlateMatte</c>), the insert layer's alpha is multiplied by that matte so anything in
    /// front of the plate stays in front, and the base is always despilled (as the render plan does, whatever the matte's Spill) inside the insert's footprint
    /// only (<c>AppendSpillSuppression</c>). Returns the statements, the (possibly despilled) base label and the matted layer label.
    /// </summary>
    public static (List<string> Statements, string BaseLabel, string LayerLabel) MatteStatements(
        InsertClip insert, string baseLabel, string layerLabel, string tag)
    {
        ChromaKeyer matte = insert.Matte!;
        string colour = System.Text.RegularExpressions.Regex.IsMatch(matte.Color ?? string.Empty, "^#[0-9A-Fa-f]{6}\\z") ? matte.Color! : "#00FF00";
        VideoInsertChromaKey key = new(
            Convert.ToInt32(colour.Substring(1, 2), 16), Convert.ToInt32(colour.Substring(3, 2), 16), Convert.ToInt32(colour.Substring(5, 2), 16),
            Math.Clamp(matte.Similarity, 0.01, 1), Math.Clamp(matte.Blend, 0, 1), 0, matte.PlateDominance);
        List<string> g = [];
        g.Add($"{baseLabel}format=rgb24,split=3[{tag}ba][{tag}bk][{tag}bd]");
        string plate = ScreenInsertFilterBuilder.AppendPlateMatte(g, $"[{tag}bk]", key, $"{tag}mt");
        g.Add($"{plate}split=2[{tag}md][{tag}ma]");
        g.Add($"{layerLabel}split=2[{tag}lc][{tag}lp]");
        g.Add($"[{tag}lp]alphaextract,split=2[{tag}fp][{tag}fa]");
        g.Add($"[{tag}fa][{tag}ma]blend=all_mode=multiply[{tag}mm]");
        g.Add($"[{tag}lc][{tag}mm]alphamerge[{tag}lm]");
        string outBase = ScreenInsertFilterBuilder.AppendSpillSuppression(g, $"[{tag}ba]", $"[{tag}bd]", $"[{tag}md]", $"[{tag}fp]", $"{tag}ds");
        return (g, outBase, $"[{tag}lm]");
    }

    /// <summary>
    /// the statements that screen-blend the base picture's achromatic reflections over an insert, inside the
    /// insert's own alpha. <paramref name="baseLabel"/> is the composite BELOW the insert, <paramref name="layerLabel"/>
    /// the insert's transparent layer; the result (insert over base, reflections added) ends at <paramref name="outLabel"/>.
    /// Strength scales the reflection layer, blur softens it; both are clamped to 0..1.
    /// </summary>
    public static List<string> ReflectionStatements(InsertReflections reflections, string baseLabel, string layerLabel, string outLabel, string tag, ResolvedRenderTarget target)
    {
        double strength = Math.Clamp(reflections.Strength, 0, 1);
        int radius = (int)Math.Round(Math.Clamp(reflections.Blur, 0, 1) * 0.02 * Math.Min(target.Width, target.Height));
        radius = Math.Min(radius, Math.Max(0, (Math.Min(target.Width, target.Height) / 4) - 1));
        List<string> graph =
        [
            $"{baseLabel}split=2[{tag}ba][{tag}bb]",
            $"{layerLabel}split=2[{tag}la][{tag}lb]",
            $"[{tag}ba][{tag}la]overlay=eof_action=pass[{tag}ov]",
        ];
        string layer = ScreenInsertFilterBuilder.AppendReflectionLayer(graph, $"[{tag}bb]", $"{tag}r");
        string scaled = $"lutrgb=r='val*{Num(strength)}':g='val*{Num(strength)}':b='val*{Num(strength)}'";
        graph.Add($"{layer}{scaled}{(radius > 0 ? $",boxblur={Num(radius)}:1" : string.Empty)}[{tag}rf]");
        graph.Add($"[{tag}lb]alphaextract[{tag}mk]");
        // Screen in RGB (as the render plan does), added only where the insert is opaque.
        graph.Add($"[{tag}ov]format=gbrp,split=2[{tag}fa][{tag}fb]");
        graph.Add($"[{tag}fb][{tag}rf]blend=all_mode=screen[{tag}fs]");
        graph.Add($"[{tag}fs][{tag}mk]alphamerge[{tag}fm]");
        graph.Add($"[{tag}fa][{tag}fm]overlay=x=0:y=0:eof_action=pass:format=rgb[{outLabel}]");
        return graph;
    }

    private static string Prefix(RenderRegion region, ResolvedRenderTarget target, InsertContentFitShape? fit = null)
    {
        double spanSec = (region.EndFrame - region.StartFrame) / target.Fps;
        return
            $"trim=duration={Num(spanSec)},setpts=PTS-STARTPTS,fps={target.RateArg},tpad=stop=-1:stop_mode=clone,trim=duration={Num(spanSec)}," +
            FitFilter(fit) +
            $"scale={target.Width}:{target.Height},setsar=1,";
    }

    /// <summary>
    /// The compile's resolved content shaping, laid with its own pad or crop before the content is scaled to the canvas:
    /// the pad/crop target box, then the matted overscan pad the compile appended when <paramref name="fit"/> carries one.
    /// </summary>
    private static string FitFilter(InsertContentFitShape? fit)
    {
        if (fit is null) return string.Empty;
        bool boxed = fit.TargetWidth >= 2 && fit.TargetHeight >= 2 && fit.TargetWidth <= 32768 && fit.TargetHeight <= 32768;
        string? box = fit.Mode switch
        {
            "cover" when boxed => $"crop={Num(fit.TargetWidth)}:{Num(fit.TargetHeight)}:(iw-ow)/2:(ih-oh)/2",
            "contain" when boxed => $"pad={Num(fit.TargetWidth)}:{Num(fit.TargetHeight)}:(ow-iw)/2:(oh-ih)/2:black",
            _ => null
        };
        List<string> parts = [];
        if (box is not null) parts.Add(box);
        if (fit.Overscan > 0) parts.Add(InsertContentFitFilter.OverscanPad(fit.Overscan));
        return parts.Count == 0 ? string.Empty : string.Join(',', parts) + ",";
    }

    /// <summary>
    /// the keys a region needs: those in [start-1, end+1] plus the nearest key before and after, so the curve inside the
    /// region is unchanged. The builder and the recipe hasher both use this, so a dense track does not bloat either.
    /// </summary>
    internal static IReadOnlyList<Keyframe<QuadCorners>> WindowKeys(IReadOnlyList<Keyframe<QuadCorners>> keys, long startFrame, long endFrame)
    {
        if (keys.Count <= 2) return keys;
        long lo = startFrame - 1, hi = endFrame + 1;
        List<Keyframe<QuadCorners>> ordered = [.. keys.OrderBy(k => k.Frame)];
        int first = ordered.FindIndex(k => k.Frame >= lo);
        int last = ordered.FindLastIndex(k => k.Frame <= hi);
        if (first < 0) return [ordered[^1]];
        if (last < 0) return [ordered[0]];
        first = Math.Max(0, first - 1);
        last = Math.Min(ordered.Count - 1, last + 1);
        return last < first ? [ordered[Math.Clamp(first, 0, ordered.Count - 1)]] : [.. ordered.Skip(first).Take(last - first + 1)];
    }

    /// <summary>The <c>format=rgba,drawbox,perspective</c> tail for a static or keyed quad.</summary>
    internal static string Warp(Keyframed<QuadCorners> quad, long originFrame, ResolvedRenderTarget target, long? endFrame = null)
    {
        bool fractions = UsesFractions(quad);
        double sx = fractions ? target.Width : 1;
        double sy = fractions ? target.Height : 1;

        double X(double v) => Math.Round(Math.Clamp(v * sx / target.Width, ClampMin, ClampMax) * target.Width, 2);
        double Y(double v) => Math.Round(Math.Clamp(v * sy / target.Height, ClampMin, ClampMax) * target.Height, 2);

        string clear = "format=rgba,drawbox=x=0:y=0:w=iw:h=ih:t=1:color=black@0:replace=1,";
        Func<QuadCorners, QuadPoint>[] corners = [q => q.TopLeft, q => q.TopRight, q => q.BottomLeft, q => q.BottomRight];

        if (quad.Keys is not { Count: > 0 } keys)
        {
            QuadCorners q = quad.Value!;
            string[] fixedCoords = new string[8];
            for (int c = 0; c < 4; c++)
            {
                QuadPoint p = corners[c](q);
                fixedCoords[c * 2] = Num(X(p.X));
                fixedCoords[(c * 2) + 1] = Num(Y(p.Y));
            }

            return clear + Perspective(fixedCoords, keyed: false);
        }

        // only the keys that matter for this region are emitted (the neighbours just outside keep the interpolation exact).
        if (endFrame is { } regionEnd) keys = WindowKeys(keys, originFrame, regionEnd);

        string[] exprs = new string[8];
        string time = $"((in-1)/({target.RateArg}))";
        Func<double, double> mapX = X, mapY = Y;
        for (int c = 0; c < 4; c++)
        {
            foreach ((int axis, Func<double, double> map) in new (int, Func<double, double>)[] { (0, mapX), (1, mapY) })
            {
                double Pick(QuadCorners q) => axis == 0 ? corners[c](q).X : corners[c](q).Y;
                if (keys.Count > EditTimelineValidator.MaxKeyframes)
                {
                    // a densely tracked quad (up to MaxDenseKeyframes) is a balanced piecewise-linear tree in perspective's own
                    // 1-based frame counter, exactly as the render plan renders a dense track; the per-parameter ceiling does not apply.
                    exprs[(c * 2) + axis] = ScreenInsertFilterBuilder.BuildBalancedPiecewiseExpr(
                        [.. keys.Select(k => ((long)(k.Frame - originFrame + 1), map(Pick(k.Value))))]);
                    continue;
                }

                Keyframe<double>[] series = [.. keys.Select(k => new Keyframe<double>(k.Frame, map(Pick(k.Value)), k.Interp))];
                exprs[(c * 2) + axis] = KeyframeExpressionBuilder.Build(series, map(Pick(quad.Value ?? keys[0].Value)), originFrame, target.Fps, time);
            }
        }

        // Expressions carry commas: single-quoted, like every other expression option in the graph.
        return clear + Perspective([.. exprs.Select(e => $"'{e}'")], keyed: true);
    }

    private static string Perspective(string[] c, bool keyed) =>
        $"perspective=x0={c[0]}:y0={c[1]}:x1={c[2]}:y1={c[3]}:x2={c[4]}:y2={c[5]}:x3={c[6]}:y3={c[7]}:sense=destination" + (keyed ? ":eval=frame" : string.Empty);

    /// <summary>Units are decided once over the WHOLE quad (every key), so windowing a region never flips them.</summary>
    internal static bool UsesFractions(Keyframed<QuadCorners> quad) =>
        AllPoints(quad).All(p => p.X >= 0 && p.X <= 1 && p.Y >= 0 && p.Y <= 1);

    internal static IEnumerable<QuadPoint> AllPoints(Keyframed<QuadCorners> quad)
    {
        List<QuadCorners> all = [];
        if (quad.Value is { } v) all.Add(v);
        foreach (Keyframe<QuadCorners> key in quad.Keys ?? []) all.Add(key.Value);
        return all.SelectMany(q => new[] { q.TopLeft, q.TopRight, q.BottomRight, q.BottomLeft });
    }

    private static string Num(double value) => value.ToString("R", CultureInfo.InvariantCulture);
}
