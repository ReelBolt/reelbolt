namespace ReelBolt.Shared.Workflows.Follow;

/// <summary>
/// Turns the analyzer's gray frame grid into per-frame small-motion centroids for <see cref="CursorTrackDeriver"/>. Pure.
/// A frame pair counts only when a few neighbouring cells changed (a pointer), never a whole-picture change (camera motion,
/// a scene or window change). A source where most frames change widely is not screen content and yields no samples.
/// </summary>
public static class CursorMotionSampler
{
    private const int CellDelta = 24;
    // A pointer is tiny: at most about 1.5% of the cells change (the old and the new spot), in a box of a few cells.
    // A face or hands moving change far more cells and spread wider, so footage of people yields no samples.
    private const double MaxChangedShare = 0.015;
    private const double WideChangeShare = 0.30;
    private const double MaxWideFrameShare = 0.10;

    public static IReadOnlyList<CursorFrameSample> Sample(byte[] pixels, int frameCount, int width, int height, double fps)
    {
        if (pixels is null || frameCount < 2 || width < 4 || height < 4 || !double.IsFinite(fps) || fps <= 0
            || pixels.LongLength < (long)frameCount * width * height)
            return [];
        int cells = width * height;
        int maxChanged = Math.Max(3, (int)(cells * MaxChangedShare));
        var samples = new List<CursorFrameSample>();
        int wide = 0;
        for (int f = 1; f < frameCount; f++)
        {
            int a = (f - 1) * cells, b = f * cells;
            int changed = 0;
            double sw = 0, sx = 0, sy = 0;
            int minX = width, maxX = -1, minY = height, maxY = -1;
            for (int i = 0; i < cells; i++)
            {
                int d = Math.Abs(pixels[b + i] - pixels[a + i]);
                if (d < CellDelta)
                    continue;
                changed++;
                int x = i % width, y = i / width;
                sw += d; sx += d * (x + 0.5); sy += d * (y + 0.5);
                minX = Math.Min(minX, x); maxX = Math.Max(maxX, x); minY = Math.Min(minY, y); maxY = Math.Max(maxY, y);
            }

            double t = f / fps;
            if (changed > cells * WideChangeShare)
                wide++;
            if (changed == 0 || changed > maxChanged || (maxX - minX) > width / 8 || (maxY - minY) > height / 6)
                samples.Add(new CursorFrameSample(t, null, null));
            else
                samples.Add(new CursorFrameSample(t, sx / sw / width, sy / sw / height));
        }

        return (double)wide / samples.Count > MaxWideFrameShare ? [] : samples;
    }
}
