using ReelBolt.Shared.Briefs;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Styles;

namespace ReelBolt.Shared.Workflows.Apps;

/// <summary>
/// What a run's own choices (its editing style, its brief, its output format) are, as the start check reads them next to the recipe's
/// compile steps. <see cref="ForcesReencode"/> is true when the run's output format or resolution turns a stream copy into a re-encode.
/// </summary>
public sealed record RunSettingContext(StyleConfig? Style, StoredRunBrief? Brief, bool ForcesReencode = false, RunOutputFormat? Format = null)
{
    /// <summary>
    /// The step orders the run can reach with its chosen app input values, when they are known; null judges every step. A compile on a branch
    /// the run's inputs rule out is not judged.
    /// </summary>
    public IReadOnlySet<int>? ReachableStepOrders { get; init; }
}
