using ReelBolt.Shared.Editing;

namespace ReelBolt.Shared.Workflows;

/// <summary>
/// Turns a reframe's keyframes into the document's transform keys: the frame placement (relative seconds onto a clip's frames,
/// strictly rising, clipped to the clip) and the scale/position channels the picture is framed by. The run engine and the MCP
/// host both use this, so one reframe writes the same keys on both paths.
/// </summary>
public static class ReframePlacement
{
    /// <summary>The document's interpolation word for a reframe easing.</summary>
    public static string Interp(ReframeEasing easing) => easing switch
    {
        ReframeEasing.EaseIn => "easeInQuad",
        ReframeEasing.EaseOut => "easeOutQuad",
        ReframeEasing.EaseInOut => "easeInOutQuad",
        ReframeEasing.Hold => "step",
        _ => "linear"
    };

    /// <summary>The keyframes on the clip's frames, times relative to <paramref name="startFrame"/> and clipped to it.</summary>
    public static IReadOnlyList<(long Frame, ReframeKeyframe Key)> Place(
        IReadOnlyList<ReframeKeyframe> keys, long startFrame, double fps, long clipRecordOut)
    {
        List<(long Frame, ReframeKeyframe Key)> placed = [];
        foreach (ReframeKeyframe k in keys)
        {
            long frame = startFrame + (long)Math.Round(k.AtSec * fps, MidpointRounding.AwayFromZero);
            if (placed.Count > 0 && frame <= placed[^1].Frame) frame = placed[^1].Frame + 1;
            if (frame > clipRecordOut - 1) break;
            placed.Add((frame, k));
        }

        return placed;
    }

    /// <summary>
    /// The scale and position channels of a placed reframe: scale is the zoom and the position is the layer offset that puts the
    /// centre on the canvas middle. A position channel the framing never moves is omitted.
    /// </summary>
    public static IReadOnlyList<(string Param, IReadOnlyList<KeyframeSpec> Keys)> Channels(
        IReadOnlyList<(long Frame, ReframeKeyframe Key)> placed, ClipTransform? fit = null)
    {
        (double fitScale, double fitX, double fitY) = FitOf(fit);
        List<(string, IReadOnlyList<KeyframeSpec>)> channels = [];
        foreach ((string param, Func<ReframeKeyframe, double> value) in new (string, Func<ReframeKeyframe, double>)[]
        {
            ("scale", k => fitScale * k.Zoom),
            ("positionX", k => k.Zoom * (fitX + 0.5 - k.CenterX)),
            ("positionY", k => k.Zoom * (fitY + 0.5 - k.CenterY)),
        })
        {
            if (param != "scale" && placed.All(p => Math.Abs(value(p.Key)) < 1e-9)) continue;
            channels.Add((param, [.. placed.Select(p => new KeyframeSpec(p.Frame, Math.Round(value(p.Key), 6), Interp(p.Key.Easing)))]));
        }

        return channels;
    }

    /// <summary>The scale and position a clip's static fit lays, which a reframe is composed with: the reframe zooms the already fitted picture.</summary>
    public static (double Scale, double PositionX, double PositionY) FitOf(ClipTransform? fit) =>
        (fit?.Scale?.Value ?? 1.0, fit?.PositionX?.Value ?? 0.0, fit?.PositionY?.Value ?? 0.0);
}
