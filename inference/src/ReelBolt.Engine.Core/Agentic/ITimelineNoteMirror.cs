namespace ReelBolt.Shared.Workflows.RunTimeline.Tools;

/// <summary>The team board behind a timeline note: a host that runs inside a team session mirrors the note there; none means a plain note.</summary>
public interface ITimelineNoteMirror
{
    /// <summary>Null on success (with <paramref name="draft"/> set), else the refusal answer as JSON text.</summary>
    string? Prepare(string? to, string? kind, string? severity, out object? draft);

    void Mirror(object draft, string? anchor, string? text);
}

/// <summary>Where the tools find the running team session's note mirror; nothing entered means no team.</summary>
public static class TimelineNoteMirrorAmbient
{
    private static readonly AsyncLocal<ITimelineNoteMirror?> Held = new();

    public static ITimelineNoteMirror? Current => Held.Value;

    public static IDisposable Enter(ITimelineNoteMirror? mirror)
    {
        ITimelineNoteMirror? previous = Held.Value;
        Held.Value = mirror;
        return new Restore(previous);
    }

    private sealed class Restore(ITimelineNoteMirror? previous) : IDisposable
    {
        public void Dispose() => Held.Value = previous;
    }
}
