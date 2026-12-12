namespace ReelBolt.WorkflowEngine.Services.Video.TimelineRender;

/// <summary>
/// S14: the first-party table behind the program's duck words (<c>duckDepth</c>, <c>duckRamp</c>): the only place a word
/// becomes a number. The defaults are the render plan's own (VoiceoverDuckDb -12, VoiceoverDuckRampMs 120, MusicDuckRampMs 400).
/// The solver that writes <c>Track.Duck</c> keys reads these; the render stage only consumes the keys.
/// </summary>
public static class DuckWords
{
    /// <summary>How far, in dB, a duck attenuates. <c>null</c> or an unknown word is the medium default.</summary>
    public static double DepthDb(string? word) => word switch
    {
        "light" => -6.0,
        "deep" => -20.0,
        _ => -12.0
    };

    /// <summary>
    /// How long, in milliseconds, a duck ramps in and out. <c>null</c> or an unknown word is the render plan's own voice-over default
    /// (VoiceoverDuckRampMs, 120 ms); "medium" is its music-duck ramp (MusicDuckRampMs, 400 ms).
    /// </summary>
    public static int RampMs(string? word) => word switch
    {
        "medium" => 400,
        "slow" => 800,
        _ => 120
    };
}
