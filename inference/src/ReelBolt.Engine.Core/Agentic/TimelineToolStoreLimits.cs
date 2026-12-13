namespace ReelBolt.Engine.Agentic;

/// <summary>The bounds every <see cref="ITimelineToolStore"/> implementation enforces, hosted and local alike.</summary>
public static class TimelineToolStoreLimits
{
    /// <summary>The most write calls one user may make in one project per minute.</summary>
    public const int WritesPerMinute = 60;
}
