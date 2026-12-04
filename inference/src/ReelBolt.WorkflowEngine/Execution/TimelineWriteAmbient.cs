using Microsoft.Extensions.AI;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.Shared.Workflows.RunTimeline.Tools;
using ReelBolt.WorkflowEngine.Agents.Tools;
using ReelBolt.WorkflowEngine.Services.Styles;

namespace ReelBolt.WorkflowEngine.Execution;

/// <summary>
/// Applies, per run, what a step that writes the run timeline directly adds to the agent it runs: the timeline tools whose lane the
/// step may write (plus the read tools) and one first-party prompt block. Agents are singletons bound once, so this reads the
/// <see cref="TimelineStepAmbient"/> the executor entered. With nothing entered both calls return their input unchanged (the same
/// instance), so tools and system prompt are byte-identical to a step without lanes.
/// </summary>
public static class TimelineWriteAmbient
{
    /// <summary>
    /// The agents that write the run timeline directly: the Colorist, and the grade room's director. Every other agent, whatever its
    /// step declares, is read-only here (a graphics room stays on its own plan until its overlays and the compile's plan are reconciled).
    /// </summary>
    public static readonly IReadOnlySet<AgentType> Writers = new HashSet<AgentType> { AgentType.Colorist, AgentType.ColorGradeDirector };

    /// <summary><paramref name="systemPrompt"/> plus the write block for the lanes the running step may write.</summary>
    public static string Decorate(string systemPrompt, AgentType agentType)
    {
        if (!Writers.Contains(agentType))
            return systemPrompt;
        string? block = TimelineWriteGuidance.For(TimelineStepAmbient.Host?.WritableLanes);
        return block is null ? systemPrompt : StyleNudgeService.Append(systemPrompt, block);
    }

    /// <summary><paramref name="tools"/> plus the timeline tools the running step may use; the same instance when there is nothing to add.</summary>
    public static IReadOnlyList<AIFunction> Augment(IReadOnlyList<AIFunction> tools, AgentType agentType)
    {
        if (!Writers.Contains(agentType))
            return tools;
        if (TimelineStepAmbient.Host is not { WritableLanes: { } lanes })
            return tools;
        IReadOnlyList<AIFunction> granted = TimelineToolGrant.Augment(tools, AnalysisReadAmbient.Tools);
        if (ReferenceEquals(granted, tools))
            return tools;
        return [.. granted.Where(t => Allowed(t.Name, lanes))];
    }

    /// <summary>A write tool is kept when its kind writes a lane in <paramref name="lanes"/> (revise and remove name an item, so they stay); any other tool is kept.</summary>
    public static bool Allowed(string toolName, IReadOnlySet<TimelineLane> lanes)
    {
        if (!Enum.TryParse(toolName, out TimelineActionKind kind) || !Enum.IsDefined(kind))
            return true;
        return TimelineActionKinds.DefaultLane(kind) is not { } lane ? true : lanes.Contains(lane);
    }
}
