using ReelBolt.Shared.Workflows;

namespace ReelBolt.WorkflowEngine.Execution.StepExecutors;

/// <summary>
/// One entry of the combined, priority-ordered offered list (shots, then silence gaps, then
/// transcript segments — see <see cref="BuildOfferedItems"/>). <c>internal</c> rather than
/// <c>private</c> only so <see cref="IndexOfNextDrop"/> can be <c>internal static</c> and
/// asserted directly (T-205 §"Tests", the cheaper second layer beside the end-to-end ones):
/// its own signature is otherwise forced to stay at least as restrictive as its parameter type.
/// </summary>
internal sealed record OfferedItem(
    string Kind, string Id, VideoAnalysisShot? Shot, VideoAnalysisSilenceSpan? Silence, VideoAnalysisSegment? Segment);
