using Microsoft.Extensions.Logging;
using ReelBolt.Shared.Workflows.RunTimeline;

namespace ReelBolt.WorkflowEngine.Services.Video.Timeline.Anchors;

/// <summary>Resolves the anchors of a run: the ids its fold may name, backed by what the run analysed.</summary>
public interface ITimelineAnchorsResolver
{
    /// <summary>The anchors of the run, or <see cref="NoTimelineAnchors"/> when nothing backs them. Never null, never throws.</summary>
    Task<ITimelineAnchors> ForExecutionAsync(Guid executionId, Guid projectId, CancellationToken ct);
}

/// <summary>
/// One source of anchors (the footage artifact, a promo's script). Parts are asked in registration order and the first
/// that answers wins, so a slice adds a source by registering one more part.
/// </summary>
public interface ITimelineAnchorsPart
{
    /// <summary>The anchors this part knows for the run, or null when the run is not one it answers for.</summary>
    Task<ITimelineAnchors?> TryResolveAsync(Guid executionId, Guid projectId, CancellationToken ct);
}

/// <summary>The ordered composite: the first part that answers wins; none answering is <see cref="NoTimelineAnchors"/>.</summary>
public sealed class TimelineAnchorsResolver(IEnumerable<ITimelineAnchorsPart> parts, Microsoft.Extensions.Logging.ILogger<TimelineAnchorsResolver>? logger = null) : ITimelineAnchorsResolver
{
    private readonly ITimelineAnchorsPart[] _parts = [.. parts];

    public async Task<ITimelineAnchors> ForExecutionAsync(Guid executionId, Guid projectId, CancellationToken ct)
    {
        foreach (ITimelineAnchorsPart part in _parts)
        {
            try
            {
                if (await part.TryResolveAsync(executionId, projectId, ct) is { } anchors) return anchors;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // A part that fails answers nothing; the next part, or no anchors, takes over.
                logger?.LogWarning(ex, "A timeline anchors part ({Part}) failed for execution {ExecutionId}", part.GetType().Name, executionId);
            }
        }

        return new NoTimelineAnchors();
    }
}
