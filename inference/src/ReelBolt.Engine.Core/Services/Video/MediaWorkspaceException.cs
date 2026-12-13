namespace ReelBolt.WorkflowEngine.Services.Video;

/// <summary>
/// A remote media session could not carry out the operation at all: a refused argv, a session that was
/// gone before the op ran, a publish that landed nowhere. Distinct from the domain failures a caller
/// branches on (a missing file, an ffmpeg exit code) and from the deployment facts of
/// <see cref="ComputeFabricUnavailableException"/>.
/// </summary>
public sealed class MediaWorkspaceException : InvalidOperationException, ICodedException
{
    public MediaWorkspaceException(string code, string message, Exception? inner = null)
        : base(message, inner)
    {
        Code = code;
    }

    /// <summary>A stable, log-friendly token for why.</summary>
    public string Code { get; }
}
