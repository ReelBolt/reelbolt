using Microsoft.Extensions.AI;
using ReelBolt.WorkflowEngine.Execution;

namespace ReelBolt.WorkflowEngine.Agents.Tools;

/// <summary>
/// The per-run grants an agent's static tool list gets while a step runs: the timeline tools for a step that declares lanes (a host is
/// ambient) and the team tools inside a team session (a session is ambient). The provider is the running execution's. With neither
/// ambient the SAME list instance comes back, so a step outside both is byte-identical to before.
/// </summary>
public static class MemberToolGrants
{
    /// <summary>The read-only groups an asked teammate keeps. No write tool, no ask tool, no metered look at pixels.</summary>
    private static readonly HashSet<string> AskReaders = new(
        [.. new[]
        {
            ReelBolt.Shared.Agents.ToolGroup.ProjectRead, ReelBolt.Shared.Agents.ToolGroup.AnalysisRead, ReelBolt.Shared.Agents.ToolGroup.StepOutputRead,
            ReelBolt.Shared.Agents.ToolGroup.TimelineRead
        }.SelectMany(ReelBolt.Shared.Agents.ToolGroupCatalog.FunctionNamesFor)],
        StringComparer.Ordinal);

    public static IReadOnlyList<AIFunction> Augment(IReadOnlyList<AIFunction> tools)
    {
        // An asked teammate answers with readers only: its static grant (which can hold metered tools such as pixel looks) is cut down.
        if (ReelBolt.Shared.Workflows.Team.TeamSessionAmbient.Asking)
            return [.. tools.Where(t => AskReaders.Contains(t.Name))];
        IAgentToolProvider? provider = AnalysisReadAmbient.Tools;
        return TeamToolAugment.Augment(TimelineToolGrant.Augment(tools, provider), provider);
    }
}
