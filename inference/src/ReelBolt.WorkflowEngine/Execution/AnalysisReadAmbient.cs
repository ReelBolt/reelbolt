using Microsoft.Extensions.AI;
using ReelBolt.Shared.Agents;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows.VideoEvents;
using ReelBolt.WorkflowEngine.Agents.Tools;
using ReelBolt.WorkflowEngine.Services.Styles;

namespace ReelBolt.WorkflowEngine.Execution;

/// <summary>What the running execution knows about its analysis for the agents it runs.</summary>
/// <param name="NewestAnalysisIsReceipt">True while the run's newest VideoAnalyze result is in Receipt view mode.</param>
/// <param name="Tools">The provider that builds the extra read tools of a receipt run.</param>
public sealed record AnalysisReadRunState(Func<bool> NewestAnalysisIsReceipt, IAgentToolProvider? Tools);

/// <summary>
/// Carries the running execution's <see cref="AnalysisReadRunState"/> to the agents it runs, like <c>RunStyleAmbient</c>: agents are
/// singletons shared by every concurrent execution and bind their tools once, so the conditional grant of the analysis read tools
/// (<see cref="ToolGroup.AnalysisRead"/>, with EventsRead and FootageRead) and the one prompt block are applied per run, here.
/// For a run whose newest analysis is not a receipt, or that entered nothing, both calls return their input unchanged (the same
/// instance), so tools and system prompt are byte-identical to a run without this feature.
/// </summary>
public static class AnalysisReadAmbient
{
    private static readonly AsyncLocal<AnalysisReadRunState?> CurrentState = new();

    /// <summary>Makes <paramref name="state"/> current until the returned scope is disposed.</summary>
    public static IDisposable Enter(AnalysisReadRunState? state)
    {
        AnalysisReadRunState? previous = CurrentState.Value;
        CurrentState.Value = state;
        return new Restore(previous);
    }

    /// <summary>The tool provider of the running execution, or null outside one.</summary>
    public static IAgentToolProvider? Tools => CurrentState.Value?.Tools;

    /// <summary>True when the running execution's newest analysis is a receipt.</summary>
    public static bool IsReceiptRun => CurrentState.Value?.NewestAnalysisIsReceipt() == true;

    /// <summary><paramref name="systemPrompt"/> plus the receipt block for a receipt run and an agent type that reads the view.</summary>
    public static string Decorate(string systemPrompt, AgentType agentType) =>
        IsReceiptRun && ToolGroupCatalog.ReceiptReadAgents.Contains(agentType)
            ? StyleNudgeService.Append(systemPrompt, AnalysisReadGuidance.Block)
            : systemPrompt;

    /// <summary><paramref name="tools"/> plus the receipt run's read tools; the same instance when there is nothing to add.</summary>
    public static IReadOnlyList<AIFunction> Augment(IReadOnlyList<AIFunction> tools, AgentType agentType)
    {
        if (CurrentState.Value is not { Tools: { } provider } || !IsReceiptRun)
            return tools;
        IReadOnlyList<AIFunction> extra = provider.GetReceiptTools(agentType);
        if (extra.Count == 0)
            return tools;
        HashSet<string> held = [.. tools.Select(t => t.Name)];
        return [.. tools, .. extra.Where(t => !held.Contains(t.Name))];
    }

    /// <summary>True when the newest VideoAnalyze output in <paramref name="history"/> comes from a step in Receipt view mode.</summary>
    public static bool NewestAnalysisIsReceipt(IReadOnlyList<StepOutputHistoryEntry> history, IReadOnlyList<WorkflowStep> steps)
    {
        for (int i = history.Count - 1; i >= 0; i--)
        {
            int order = history[i].StepOrder;
            WorkflowStep? step = steps.FirstOrDefault(s => s.StepOrder == order);
            if (step?.StepType == StepType.VideoAnalyze)
                return VideoViewModes.IsReceipt(step.VideoAnalyzeConfigJson);
        }

        return false;
    }

    private sealed class Restore(AnalysisReadRunState? previous) : IDisposable
    {
        public void Dispose() => CurrentState.Value = previous;
    }
}
