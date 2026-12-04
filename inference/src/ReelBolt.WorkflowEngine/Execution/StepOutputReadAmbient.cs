using Microsoft.Extensions.AI;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows.StepOutputs;
using ReelBolt.WorkflowEngine.Agents.Tools;
using ReelBolt.WorkflowEngine.Services.Styles;

namespace ReelBolt.WorkflowEngine.Execution;

/// <summary>
/// Carries "the step now running is in <c>SelectedPriorStepsReceipts</c> mode" to the agent it runs, like
/// <see cref="AnalysisReadAmbient"/>: agents are singletons shared by every concurrent execution and bind their tools once, so the
/// conditional grant of <see cref="ToolGroup.StepOutputRead"/> and the one prompt block are applied per step, here. For a step in
/// any other mode nothing is entered and both calls return their input unchanged (the same instance), so tools and system prompt
/// are byte-identical to a run without this feature.
/// </summary>
public static class StepOutputReadAmbient
{
    private static readonly AsyncLocal<bool> CurrentState = new();

    /// <summary>
    /// Makes the state of <paramref name="step"/> current until the returned scope is disposed: active only when the step's own
    /// effective context mode is <c>SelectedPriorStepsReceipts</c>.
    /// </summary>
    public static IDisposable Enter(WorkflowStep step)
    {
        bool previous = CurrentState.Value;
        CurrentState.Value = AgentInputContextResolver.ResolveEffectiveMode(step) == AgentInputContextMode.SelectedPriorStepsReceipts;
        return new Restore(previous);
    }

    /// <summary>True while the running step is in receipts mode.</summary>
    public static bool IsActive => CurrentState.Value;

    /// <summary><paramref name="systemPrompt"/> plus the read block for a step in receipts mode.</summary>
    public static string Decorate(string systemPrompt) =>
        IsActive ? StyleNudgeService.Append(systemPrompt, StepOutputReadGuidance.Block) : systemPrompt;

    /// <summary><paramref name="tools"/> plus the read tool for a step in receipts mode; the same instance when there is nothing to add.</summary>
    public static IReadOnlyList<AIFunction> Augment(IReadOnlyList<AIFunction> tools)
    {
        if (!CurrentState.Value || AnalysisReadAmbient.Tools is not { } provider)
            return tools;
        IReadOnlyList<AIFunction> extra = provider.GetStepOutputReadTools();
        if (extra.Count == 0)
            return tools;
        HashSet<string> held = [.. tools.Select(t => t.Name)];
        return [.. tools, .. extra.Where(t => !held.Contains(t.Name))];
    }

    private sealed class Restore(bool previous) : IDisposable
    {
        public void Dispose() => CurrentState.Value = previous;
    }
}
