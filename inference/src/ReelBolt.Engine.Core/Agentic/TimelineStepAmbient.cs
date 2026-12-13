namespace ReelBolt.Shared.Workflows.RunTimeline.Tools;

/// <summary>
/// Carries "the step now running declares lanes, and writes to this host" to the agent it runs, like
/// the engine's step-output ambient: nothing entered means no tool is added and the tool list is the same
/// instance, so a step without lanes is byte-identical to before.
/// </summary>
public static class TimelineStepAmbient
{
    private static readonly AsyncLocal<ITimelineHost?> CurrentHost = new();

    /// <summary>The host of the running step, or null.</summary>
    public static ITimelineHost? Host => CurrentHost.Value;

    /// <summary>Makes <paramref name="host"/> current until the returned scope is disposed.</summary>
    public static IDisposable Enter(ITimelineHost host)
    {
        ITimelineHost? previous = CurrentHost.Value;
        CurrentHost.Value = host;
        return new Restore(previous);
    }

    /// <summary>
    /// Hides the running step's host until the returned scope is disposed: code run inside it (a room's seats, a solo fallback) has
    /// no timeline tools, whatever the step declares. The caller keeps the host and enters it again for the one run that may write.
    /// </summary>
    public static IDisposable Suspend()
    {
        ITimelineHost? previous = CurrentHost.Value;
        CurrentHost.Value = null;
        return new Restore(previous);
    }

    private sealed class Restore(ITimelineHost? previous) : IDisposable
    {
        public void Dispose() => CurrentHost.Value = previous;
    }
}
