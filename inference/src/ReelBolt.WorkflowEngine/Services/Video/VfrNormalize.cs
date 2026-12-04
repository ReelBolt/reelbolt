using System.Globalization;

namespace ReelBolt.WorkflowEngine.Services.Video;

/// <summary>
/// Variable-frame-rate sources: the constant rate a source is normalized to before the cut, and
/// the head filter that holds its last frame so every span keeps its frames.
/// </summary>
internal static class VfrNormalize
{
    internal const int MaxNormalizeFps = 240;

    internal static string? Rate(int fpsNum, int fpsDen) =>
        fpsNum > 0 && fpsDen > 0 && (long)fpsNum <= (long)MaxNormalizeFps * fpsDen
            ? $"{fpsNum}/{fpsDen}"
            : null;

    internal static string Head(string rate, double lastEndSec)
    {
        string[] parts = rate.Split('/');
        double slop = 2.0 * double.Parse(parts[1], CultureInfo.InvariantCulture) / double.Parse(parts[0], CultureInfo.InvariantCulture);
        return $"fps={rate}:start_time=0,tpad=stop=-1:stop_mode=clone,trim=end={FfmpegArgvFormat.Number(Math.Round(lastEndSec + slop, 6))},";
    }
}
