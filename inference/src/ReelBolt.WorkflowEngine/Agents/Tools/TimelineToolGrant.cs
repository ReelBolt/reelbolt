using Microsoft.Extensions.AI;
using ReelBolt.Shared.Workflows.RunTimeline.Tools;

namespace ReelBolt.WorkflowEngine.Agents.Tools;

/// <summary>The engine side of the timeline tools: grants them to a step that entered a <see cref="TimelineStepAmbient"/> host.</summary>
public static class TimelineToolGrant
{
    /// <summary><paramref name="tools"/> plus the timeline tools for a step that declares lanes; the same instance otherwise.</summary>
    public static IReadOnlyList<AIFunction> Augment(IReadOnlyList<AIFunction> tools, IAgentToolProvider? provider)
    {
        if (TimelineStepAmbient.Host is null || provider is null)
            return tools;
        IReadOnlyList<AIFunction> extra = provider.GetTimelineTools();
        if (extra.Count == 0)
            return tools;
        HashSet<string> held = [.. tools.Select(t => t.Name)];
        return [.. tools, .. extra.Where(t => !held.Contains(t.Name))];
    }

    /// <summary>
    /// <paramref name="tools"/> plus the reviewer's timeline tools (the readers and <c>AddNote</c> only) for a reviewer that entered a
    /// <see cref="TimelineStepAmbient"/> host on a timeline edition; the same instance otherwise.
    /// </summary>
    public static IReadOnlyList<AIFunction> AugmentForReviewer(IReadOnlyList<AIFunction> tools, IAgentToolProvider? provider)
    {
        if (TimelineStepAmbient.Host is null || provider is null)
            return tools;
        IReadOnlyList<AIFunction> extra = provider.GetTimelineReviewTools();
        if (extra.Count == 0)
            return tools;
        HashSet<string> held = [.. tools.Select(t => t.Name)];
        return [.. tools, .. extra.Where(t => !held.Contains(t.Name))];
    }

    /// <summary>
    /// The tool list of a reviewer of a timeline edition: <paramref name="tools"/> WITHOUT the timeline write tools another grant added (a step
    /// inside a host is granted the whole timeline set), then exactly the reviewer's readers and <c>AddNote</c>. The same instance outside a host.
    /// </summary>
    public static IReadOnlyList<AIFunction> ForReviewer(IReadOnlyList<AIFunction> tools, IAgentToolProvider? provider)
    {
        if (TimelineStepAmbient.Host is null || provider is null)
            return tools;
        HashSet<string> reviewer = [.. provider.GetTimelineReviewTools().Select(t => t.Name)];
        HashSet<string> writes = [.. provider.GetTimelineTools().Select(t => t.Name).Where(n => !reviewer.Contains(n))];
        return AugmentForReviewer([.. tools.Where(t => !writes.Contains(t.Name))], provider);
    }
}
