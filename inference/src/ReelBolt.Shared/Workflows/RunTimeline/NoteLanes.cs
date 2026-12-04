namespace ReelBolt.Shared.Workflows.RunTimeline;

/// <summary>
/// The review loop on a timeline edition (docs/design/shared-project-engine.md, "Review loops"): the reviewer's notes sit beside the
/// document, each anchored to an id; the loop re-runs only the steps whose write lanes carry an open note, instead of everything
/// from the earliest changed step. Pure: batches and step declarations in, lanes and step orders out.
/// </summary>
public static class NoteLanes
{
    /// <summary>
    /// The lanes the open notes of <paramref name="liveBatches"/> address. A note's lane is the lane of the first non-note action
    /// whose ids carry the note's anchor; a note with no anchor, or an anchor no action names, addresses no lane in particular and
    /// is reported through <paramref name="unanchored"/> (the caller then re-runs every step, which is today's behaviour).
    /// </summary>
    public static IReadOnlySet<TimelineLane> OpenNoteLanes(IReadOnlyList<TimelineBatch> liveBatches, out int unanchored)
    {
        List<TimelineAction> all = [.. liveBatches.OrderBy(b => b.Sequence).SelectMany(b => b.Actions)];
        HashSet<TimelineLane> lanes = [];
        unanchored = 0;
        foreach (TimelineAction note in all.Where(a => a.Kind == TimelineActionKind.AddNote))
        {
            string? anchor = note.Ids.FirstOrDefault(id => !string.IsNullOrWhiteSpace(id));
            TimelineAction? target = anchor is null
                ? null
                : all.FirstOrDefault(a => a.Kind != TimelineActionKind.AddNote && a.Ids.Contains(anchor, StringComparer.Ordinal));
            if (target is null)
                unanchored++;
            else
                lanes.Add(target.Lane);
        }

        return lanes;
    }

    /// <summary>
    /// The orders of the steps to run again: those that write at least one of <paramref name="lanes"/>. An undeclared step writes every
    /// lane, so it always runs again (every existing workflow keeps its behaviour); <paramref name="unanchored"/> above zero runs
    /// every step.
    /// </summary>
    public static IReadOnlyList<int> StepsToRerun(
        IReadOnlyList<(int StepOrder, StepLaneDeclaration Lanes)> steps, IReadOnlySet<TimelineLane> lanes, int unanchored = 0) =>
        [.. steps.Where(s => unanchored > 0 || s.Lanes.Writes.Overlaps(lanes)).Select(s => s.StepOrder)];
}
