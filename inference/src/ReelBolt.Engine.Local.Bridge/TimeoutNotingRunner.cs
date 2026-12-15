using ReelBolt.WorkflowEngine.Services.Video;

namespace ReelBolt.Engine.Local.Bridge;

/// <summary>Passes every tool run through and remembers whether any of them hit its time limit, so a timeout is a typed fact and not a word in an error message.</summary>
public sealed class TimeoutNotingRunner(IVideoToolRunner inner) : IVideoToolRunner
{
    private int _timedOut;

    public bool TimedOut => Volatile.Read(ref _timedOut) == 1;

    public void Reset() => Volatile.Write(ref _timedOut, 0);

    public Task<VideoToolResult> RunFfmpegAsync(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct) =>
        Note(inner.RunFfmpegAsync(args, timeout, ct));

    public Task<VideoToolResult> RunFfmpegAsync(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct, Action<string> onStdOutLine) =>
        Note(inner.RunFfmpegAsync(args, timeout, ct, onStdOutLine));

    public Task<VideoToolResult> RunFfprobeAsync(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct) =>
        Note(inner.RunFfprobeAsync(args, timeout, ct));

    public Task<VideoToolResult> RunFfmpegAsync(IMediaWorkspace workspace, IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct) =>
        Note(inner.RunFfmpegAsync(workspace, args, timeout, ct));

    public Task<VideoToolResult> RunFfmpegAsync(IMediaWorkspace workspace, IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct, Action<string> onStdOutLine) =>
        Note(inner.RunFfmpegAsync(workspace, args, timeout, ct, onStdOutLine));

    public Task<VideoToolResult> RunFfmpegAsync(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct, VideoToolPriority priority) =>
        Note(inner.RunFfmpegAsync(args, timeout, ct, priority));

    public Task<VideoToolResult> RunFfmpegAsync(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct, Action<string> onStdOutLine, VideoToolPriority priority) =>
        Note(inner.RunFfmpegAsync(args, timeout, ct, onStdOutLine, priority));

    public Task<VideoToolResult> RunFfprobeAsync(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct, VideoToolPriority priority) =>
        Note(inner.RunFfprobeAsync(args, timeout, ct, priority));

    private async Task<VideoToolResult> Note(Task<VideoToolResult> run)
    {
        var result = await run.ConfigureAwait(false);
        if (result.TimedOut)
        {
            Volatile.Write(ref _timedOut, 1);
        }

        return result;
    }
}
