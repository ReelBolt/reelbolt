namespace ReelBolt.Shared.Workflows.RunTimeline.Tools;

/// <summary>
/// The first-party paragraphs a step that writes the run timeline directly adds to an agent's system prompt, after the agent's own
/// prompt and the run blocks (the same shape as <c>AnalysisReadGuidance</c>). A step that declares no write lane gets nothing, so its
/// prompt is byte-identical. The agent prompts themselves are not edited.
/// </summary>
public static class TimelineWriteGuidance
{
    /// <summary>The first line of every block, so a test and a log can find it.</summary>
    public const string Marker = "[TIMELINE WRITES]";

    /// <summary>The closing line of every block.</summary>
    public const string EndMarker = "[END TIMELINE WRITES]";

    /// <summary>For a step that writes the <c>grade</c> lane.</summary>
    public const string Grade =
        Marker + "\n" +
        "You write your colour decision straight onto the run's timeline: call SetLook once, with the look word, a start anchor id " +
        "from the view, and the strength and tone words you chose. Words and ids only, never a number. Then answer with one short " +
        "sentence saying what you set; the receipt of your call is your output. If the footage needs no grade, call SetLook with the " +
        "look None. Use ReadTimeline to see what the timeline holds, and use only ids the tools return.\n" +
        EndMarker;

    /// <summary>The block for a step whose writable lanes are <paramref name="lanes"/>, or null when none applies.</summary>
    public static string? For(IReadOnlySet<TimelineLane>? lanes)
    {
        if (lanes is null)
            return null;
        List<string> blocks = [];
        if (lanes.Contains(TimelineLane.Grade))
            blocks.Add(Grade);
        return blocks.Count == 0 ? null : string.Join("\n", blocks);
    }
}
