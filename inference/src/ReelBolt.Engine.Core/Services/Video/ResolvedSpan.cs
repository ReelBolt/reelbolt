namespace ReelBolt.WorkflowEngine.Services.Video;

public sealed record ResolvedSpan(
    double RequestedStart, double RequestedEnd, double SnappedStart, double SnappedEnd, long StartFrame, long EndFrame,
    int SourceIndex = 0,
    IReadOnlyList<string>? OriginKeepFromIds = null,
    double Speed = 1.0,
    IReadOnlyList<(int Frame, string Color)>? Flashes = null,
    int WhipOutFrames = 0,
    int WhipInFrames = 0,
    string? WhipWord = null)
{
    /// <summary>
    /// How long the span plays in the program. A dynamics speed ramp shows the source window at <see cref="Speed"/>
    /// (source seconds per program second), so this is the window length divided by it; 1.0 is exactly the window length.
    /// </summary>
    public double OutputDurationSec => Math.Max(0, SnappedEnd - SnappedStart) / Speed;
}
