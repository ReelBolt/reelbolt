using System.Collections.Concurrent;
using ReelBolt.Shared.Workflows.RunTimeline;

namespace ReelBolt.WorkflowEngine.Services.Video.Timeline.Anchors;

/// <summary>
/// The anchors of a compile in flight, by execution. The VideoCompile hook builds them from the artifact the step itself
/// resolved plus the caption and voice spans it placed, registers them for the length of its shadow commit, and removes them
/// after, so the stored fold sees the same anchors as the advisory check (captions and voice lines included).
/// </summary>
public sealed class ShadowAnchorsRegistry
{
    private readonly ConcurrentDictionary<Guid, ITimelineAnchors> _byExecution = new();

    public void Set(Guid executionId, ITimelineAnchors anchors) => _byExecution[executionId] = anchors;

    public void Remove(Guid executionId) => _byExecution.TryRemove(executionId, out _);

    public ITimelineAnchors? Get(Guid executionId) => _byExecution.GetValueOrDefault(executionId);
}

/// <summary>Answers first for a run whose compile registered anchors; every other run falls through to the next part.</summary>
public sealed class RegisteredAnchorsPart(ShadowAnchorsRegistry registry) : ITimelineAnchorsPart
{
    public Task<ITimelineAnchors?> TryResolveAsync(Guid executionId, Guid projectId, CancellationToken ct) =>
        Task.FromResult(registry.Get(executionId));
}
