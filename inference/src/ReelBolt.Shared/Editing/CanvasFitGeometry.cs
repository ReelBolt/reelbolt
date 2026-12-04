namespace ReelBolt.Shared.Editing;

/// <summary>Where a source picture lands in a canvas, in canvas pixels (negative offsets = cropped away).</summary>
public readonly record struct CanvasFitRect(double OffsetX, double OffsetY, double Width, double Height);

/// <summary>
/// The compile's source-to-canvas fit arithmetic, shared so the editor's lineage seeder and the engine
/// (<c>SourceCanvasFit.For</c>, which delegates here) use ONE implementation.
/// Mirrors ffmpeg's <c>force_original_aspect_ratio=decrease</c> + centred <c>pad</c>, or with <c>cover</c>
/// <c>increase</c> + <c>crop</c> (optionally placed on a focus point).
/// </summary>
public static class CanvasFitGeometry
{
    /// <param name="focusX">Cover crop centre as a fraction of the source (null or 0.5/0.5 = centred).</param>
    /// <param name="focusPad">The subject focus says the clip must be shown whole: cover is ignored.</param>
    public static CanvasFitRect For(
        int sourceWidth, int sourceHeight, int canvasWidth, int canvasHeight, bool cover,
        double? focusX = null, double? focusY = null, bool focusPad = false)
    {
        int cw = Math.Max(2, canvasWidth);
        int ch = Math.Max(2, canvasHeight);
        if (sourceWidth <= 0 || sourceHeight <= 0)
            return new CanvasFitRect(0, 0, cw, ch);

        if (focusPad)
            cover = false;

        double scale = cover
            ? Math.Max(cw / (double)sourceWidth, ch / (double)sourceHeight)
            : Math.Min(cw / (double)sourceWidth, ch / (double)sourceHeight);
        double innerW = sourceWidth * scale;
        double innerH = sourceHeight * scale;
        bool centre = focusX is null || focusY is null || (Math.Abs(focusX.Value - 0.5) < 1e-9 && Math.Abs(focusY.Value - 0.5) < 1e-9);
        if (cover && !centre)
        {
            // Mirrors CoverCropFilter's expression: x = clamp(fx*iw - ow/2, 0, iw - ow).
            double x = Math.Clamp(focusX!.Value * innerW - cw / 2.0, 0, Math.Max(0, innerW - cw));
            double y = Math.Clamp(focusY!.Value * innerH - ch / 2.0, 0, Math.Max(0, innerH - ch));
            return new CanvasFitRect(-x, -y, innerW, innerH);
        }

        return new CanvasFitRect((cw - innerW) / 2.0, (ch - innerH) / 2.0, innerW, innerH);
    }

    /// <summary>An identity transform, which takes the render's no-pad path and leaves the picture where the fit puts it.</summary>
    public static ClipTransform Identity() => new(Scale: new Keyframed<double>(1.0));

    /// <summary>
    /// The visible window of a cover fit as a static crop of the source, or null when the source already has the
    /// canvas's shape. The cropped picture is then scaled once into the canvas by the render's own fit.
    /// </summary>
    public static ClipCrop? Crop(
        int sourceWidth, int sourceHeight, int canvasWidth, int canvasHeight,
        double? focusX = null, double? focusY = null, bool focusPad = false)
    {
        if (sourceWidth <= 0 || sourceHeight <= 0 || canvasWidth <= 0 || canvasHeight <= 0)
            return null;

        CanvasFitRect fit = For(sourceWidth, sourceHeight, canvasWidth, canvasHeight, cover: true, focusX, focusY, focusPad);
        double imgW = fit.Width, imgH = fit.Height;
        if (imgW <= canvasWidth + 1e-9 && imgH <= canvasHeight + 1e-9)
            return null;

        double left = Math.Max(0, -fit.OffsetX) / imgW;
        double right = Math.Max(0, fit.OffsetX + imgW - canvasWidth) / imgW;
        double top = Math.Max(0, -fit.OffsetY) / imgH;
        double bottom = Math.Max(0, fit.OffsetY + imgH - canvasHeight) / imgH;
        return new ClipCrop(Round(left), Round(top), Round(right), Round(bottom));
    }

    /// <summary>
    /// The fit as a transform on the render's no-pad path: the scale and offset that place the uncropped picture
    /// so its visible window fills the canvas. A picture already in the canvas's shape gets no transform (the
    /// render's own fit fills it exactly).
    /// </summary>
    public static ClipTransform? Transform(
        int sourceWidth, int sourceHeight, int canvasWidth, int canvasHeight, bool cover,
        double? focusX = null, double? focusY = null, bool focusPad = false)
    {
        if (sourceWidth <= 0 || sourceHeight <= 0 || canvasWidth <= 0 || canvasHeight <= 0)
            return null;

        CanvasFitRect fit = For(sourceWidth, sourceHeight, canvasWidth, canvasHeight, cover, focusX, focusY, focusPad);
        double imgW = fit.Width, imgH = fit.Height;
        if (Math.Abs(imgW - canvasWidth) < 1e-9 && Math.Abs(imgH - canvasHeight) < 1e-9 && Math.Abs(fit.OffsetX) < 1e-9 && Math.Abs(fit.OffsetY) < 1e-9)
            return null;

        double contain = Math.Min(canvasWidth / (double)sourceWidth, canvasHeight / (double)sourceHeight);
        double scale = imgW / sourceWidth / contain;
        double cropX = Math.Max(0, -fit.OffsetX), cropY = Math.Max(0, -fit.OffsetY);
        double px = (imgW - canvasWidth - 2 * cropX) / (2.0 * canvasWidth);
        double py = (imgH - canvasHeight - 2 * cropY) / (2.0 * canvasHeight);
        return new ClipTransform(
            PositionX: new Keyframed<double>(Round(px)),
            PositionY: new Keyframed<double>(Round(py)),
            Scale: new Keyframed<double>(Round(scale)));
    }

    private static double Round(double value) => Math.Round(value, 6);
}
