using System.Globalization;
using System.Text.RegularExpressions;
using ReelBolt.Shared.Data.OutputSchemas;
using ReelBolt.Shared.Workflows;

namespace ReelBolt.WorkflowEngine.Services.Video;

public static class ScreenInsertGeometry
{
    public const double InsertDipMinSec = 0.08;

    public static readonly Regex BlackDetectPattern = new(
        @"black_start:\s*(?<start>[0-9.]+)\s+black_end:\s*(?<end>[0-9.]+)",
        RegexOptions.Compiled);

    public static List<(double Start, double End)> ParseBlackDetect(string? stderr)
    {
        var intervals = new List<(double Start, double End)>();
        foreach (Match m in BlackDetectPattern.Matches(stderr ?? string.Empty))
        {
            if (double.TryParse(m.Groups["start"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double s) &&
                double.TryParse(m.Groups["end"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double e) &&
                e > s)
            {
                intervals.Add((s, e));
            }
        }

        return intervals;
    }

    public static VideoInsertQuadKeyframe QuadAt(VideoInsertRegionTrack track, double sourceSec)
    {
        IReadOnlyList<VideoInsertQuadKeyframe> keys = track.Keyframes;
        if (sourceSec <= keys[0].TimeSec)
            return keys[0] with { TimeSec = sourceSec };
        if (sourceSec >= keys[^1].TimeSec)
            return keys[^1] with { TimeSec = sourceSec };

        for (int i = 0; i < keys.Count - 1; i++)
        {
            VideoInsertQuadKeyframe a = keys[i], b = keys[i + 1];
            if (sourceSec < a.TimeSec || sourceSec > b.TimeSec)
                continue;

            double span = b.TimeSec - a.TimeSec;
            double u = span <= 0 ? 0 : (sourceSec - a.TimeSec) / span;
            return new VideoInsertQuadKeyframe(
                sourceSec,
                Lerp(a.X0, b.X0, u), Lerp(a.Y0, b.Y0, u),
                Lerp(a.X1, b.X1, u), Lerp(a.Y1, b.Y1, u),
                Lerp(a.X2, b.X2, u), Lerp(a.Y2, b.Y2, u),
                Lerp(a.X3, b.X3, u), Lerp(a.Y3, b.Y3, u),
                a.Bows is { } ab && b.Bows is { } bb
                    ? new VideoInsertEdgeBows(
                        Lerp(ab.TopBow, bb.TopBow, u), Lerp(ab.TopSkew, bb.TopSkew, u),
                        Lerp(ab.RightBow, bb.RightBow, u), Lerp(ab.RightSkew, bb.RightSkew, u),
                        Lerp(ab.BottomBow, bb.BottomBow, u), Lerp(ab.BottomSkew, bb.BottomSkew, u),
                        Lerp(ab.LeftBow, bb.LeftBow, u), Lerp(ab.LeftSkew, bb.LeftSkew, u))
                    : null,
                a.SurfaceCorners is { } aq && b.SurfaceCorners is { } bq
                    ? new VideoInsertSurfaceQuad(
                        Lerp(aq.X0, bq.X0, u), Lerp(aq.Y0, bq.Y0, u),
                        Lerp(aq.X1, bq.X1, u), Lerp(aq.Y1, bq.Y1, u),
                        Lerp(aq.X2, bq.X2, u), Lerp(aq.Y2, bq.Y2, u),
                        Lerp(aq.X3, bq.X3, u), Lerp(aq.Y3, bq.Y3, u))
                    : null);
        }

        return keys[^1] with { TimeSec = sourceSec };
    }

    public static double Lerp(double a, double b, double u) => a + (b - a) * u;

    public static string BuildInsertDipFilter(
        IReadOnlyList<(double Start, double End)> dips, InsertContentDipMode mode, int fpsNum, int fpsDen, double durationSec)
    {
        string terms = string.Join("+", dips.Select(d =>
            $"between(t,{FfmpegArgvFormat.Number(Math.Round(d.Start, 3))},{FfmpegArgvFormat.Number(Math.Round(d.End, 3))})"));
        string select = $"select='not({terms})'";
        if (mode == InsertContentDipMode.Cut)
            return (durationSec > 0 && VfrNormalize.Rate(fpsNum, fpsDen) is { } cutRate ? VfrNormalize.Head(cutRate, durationSec) : "")
                + $"{select},setpts=N/FRAME_RATE/TB";

        string filter = $"{select},fps=fps={fpsNum}/{fpsDen}:start_time=0";
        (double lastStart, double lastEnd) = dips.MaxBy(d => d.End);
        if (durationSec > 0 && lastEnd >= durationSec - 0.05)
            filter += $",tpad=stop_mode=clone:stop_duration={FfmpegArgvFormat.Number(Math.Round(durationSec - lastStart, 3))}";
        return filter;
    }
}
