namespace ReelBolt.Shared.Workflows.RunTimeline;

/// <summary>
/// A dry run of a commit: fold and validate the request's actions exactly as <see cref="IRunTimelineWriter.CommitAsync"/> would,
/// store nothing, take no lease lock and ignore the base revision. The write tools use it so a validator refusal comes back on the
/// call that caused it, while the agent can still fix it.
/// </summary>
public interface IRunTimelinePreview
{
    Task<TimelineCommitResult> PreviewAsync(TimelineCommitRequest request, CancellationToken ct);
}
