namespace ReelBolt.WorkflowEngine.Services.Video;

public static class MuteExpressions
{
    /// <summary>
    /// The card-audio Mute expression (design §5.4): 1 outside every card span, a 50 ms linear ramp
    /// down at each start, 0 across the card, and a 50 ms ramp up at each end. Multiple cards
    /// multiply, so any card silences the program for its own span. Pure and culture-invariant.
    /// </summary>
    public static string BuildMediaOverlayCardMuteExpression(
        IReadOnlyList<(double StartSec, double EndSec)> spans)
    {
        const double RampSec = 0.05;
        var factors = new List<string>(spans.Count);
        foreach ((double startSec, double endSec) in spans)
        {
            double start = Math.Max(0, Math.Min(startSec, endSec));
            double end = Math.Max(start, Math.Max(startSec, endSec));
            double duration = end - start;
            if (duration <= 0)
                continue;

            double ramp = Math.Min(RampSec, duration / 2);
            string s = FfmpegArgvFormat.Number(start);
            string e = FfmpegArgvFormat.Number(end);
            string r = FfmpegArgvFormat.Number(ramp);
            string down = FfmpegArgvFormat.Number(start + ramp);
            string up = FfmpegArgvFormat.Number(end - ramp);
            factors.Add(
                $"if(lt(t,{s}),1," +
                $"if(lt(t,{down}),({down}-t)/{r}," +
                $"if(lte(t,{up}),0," +
                $"if(lt(t,{e}),(t-{up})/{r},1))))");
        }

        return factors.Count == 0 ? "1" : string.Join("*", factors);
    }

    /// <summary>
    /// The silence-trim Mute expression over output-timeline spans: 1 outside every muted range and a
    /// short linear ramp at each edge, so the picture stays untouched and the sound never clicks.
    /// </summary>
    public static string BuildSilenceTrimMuteExpression(
        IReadOnlyList<(double StartSec, double EndSec)> spans) =>
        BuildMediaOverlayCardMuteExpression(spans);
}
