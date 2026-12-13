namespace ReelBolt.WorkflowEngine.Services.Video.TimelineRender;

/// <summary>S14: the first-party table behind the seam length words and the render plan step snap helpers (the only place a word becomes a number).</summary>
public static class SeamWords
{
    /// <summary>Seam length in seconds for a length word; <c>null</c> for an unknown word.</summary>
    public static double? LengthSeconds(string? word) => word switch
    {
        "short" => 0.2,
        "medium" => 0.5,
        "long" => 1.0,
        _ => null
    };

    /// <summary>Nearest length word for a duration in milliseconds.</summary>
    public static string LengthWord(double ms) => Nearest(ms, [("short", 200), ("medium", 500), ("long", 1000)]);

    /// <summary>Nearest duck depth word for a dB value.</summary>
    public static string DepthWord(double db) => Nearest(db, [("light", DuckWords.DepthDb("light")), ("medium", DuckWords.DepthDb("medium")), ("deep", DuckWords.DepthDb("deep"))]);

    /// <summary>Nearest duck ramp word for a duration in milliseconds.</summary>
    public static string RampWord(double ms) => Nearest(ms, [("fast", DuckWords.RampMs("fast")), ("medium", DuckWords.RampMs("medium")), ("slow", DuckWords.RampMs("slow"))]);

    private static string Nearest(double value, (string Word, double Value)[] options) =>
        options.OrderBy(o => Math.Abs(o.Value - value)).First().Word;
}
