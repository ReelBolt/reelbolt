using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;

namespace ReelBolt.WorkflowEngine.Services.Video;

/// <summary>
/// The compile's rules for turning a graphics plan's overlays into the drawn ones, in one place: how many are kept, how long each stays
/// up (the duration words), and how its text is cleaned and capped. The compile resolves through these, and so do the parity tests.
/// </summary>
public static class OverlayResolutionRules
{
    /// <summary>The most overlays a compile keeps (<see cref="VideoCompileStepConfig.MaxOverlays"/>, never negative).</summary>
    public static int MaxOverlays(VideoCompileStepConfig config) => Math.Max(0, config.MaxOverlays);

    /// <summary>How long an overlay of this duration word stays up; an unrecognised word is Medium.</summary>
    public static int DurationMs(string? duration, VideoCompileStepConfig config) => duration switch
    {
        "Short" => config.OverlayShortMs,
        "Medium" => config.OverlayMediumMs,
        "Hold" => config.OverlayHoldMs,
        _ => config.OverlayMediumMs
    };

    /// <summary>An overlay's text as drawn: cleaned and cut to <see cref="VideoCompileStepConfig.MaxOverlayTextChars"/>; empty when nothing renders.</summary>
    public static string Text(string? raw, VideoCompileStepConfig config) => OverlayTextSanitizer.Sanitize(raw, config.MaxOverlayTextChars);

    /// <summary>An overlay's subtext as drawn: cleaned and cut to <see cref="VideoCompileStepConfig.MaxOverlaySubtextChars"/>.</summary>
    public static string Subtext(string? raw, VideoCompileStepConfig config) => OverlayTextSanitizer.Sanitize(raw, config.MaxOverlaySubtextChars);

    /// <summary>The overlay's window on the output clock: from where its kept stretch begins, for the duration, no further than that stretch ends.</summary>
    public static (double Start, double End) Window((double Start, double End) kept, int durationMs) =>
        (kept.Start, Math.Min(kept.Start + durationMs / 1000.0, kept.End));
}
