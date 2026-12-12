using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows.RunTimeline;

namespace ReelBolt.Shared.Workflows.Apps;

/// <summary>What a conversion says about a workflow.</summary>
public enum SavedWorkflowConversionStatus
{
    /// <summary>The workflow makes no film outside the run timeline: nothing to rewrite.</summary>
    NothingToConvert = 0,

    /// <summary>The new engine can make this film: the steps are rewritten the way a run's snapshot rewrites them.</summary>
    Convertible = 1,

    /// <summary>It already holds a render of the run timeline.</summary>
    AlreadyConverted = 2,

    /// <summary>A video edit step's settings cannot be read: each such step is named with its unreadable setting and a code.</summary>
    Blocked = 3,
}

/// <summary>One step the new engine cannot take: its order, type, a stable code and a plain sentence.</summary>
public sealed record StepConversionFinding(int StepOrder, StepType StepType, string Code, string Message);

/// <summary>The verdict for one workflow: the status and, when blocked, one finding per unreadable video edit step.</summary>
public sealed record SavedWorkflowConversionReport(SavedWorkflowConversionStatus Status, IReadOnlyList<StepConversionFinding> Findings);

/// <summary>
/// Rewrites a saved workflow's steps for the new engine (<see cref="NewEngine"/>), or says why it cannot. It uses
/// <see cref="NewEngine.Assess"/> and <see cref="NewEngine.Apply"/>, so it cannot disagree with a run's snapshot. Pure: it never reads the switch.
/// </summary>
public static class SavedWorkflowConverter
{
    /// <summary>Judges the steps without changing them. <paramref name="agentTypes"/> is the agent type of each step's agent, when the caller knows them; a covered promo that lost its scriptwriter or author is then blocked.</summary>
    public static SavedWorkflowConversionReport Analyze(string? templateKey, IReadOnlyCollection<WorkflowStep> steps, IReadOnlyDictionary<Guid, AgentType>? agentTypes = null)
    {
        if (NewEngine.IsConverted(steps))
            return new(SavedWorkflowConversionStatus.AlreadyConverted, []);
        NewEngine.Assessment assessment = NewEngine.Assess(templateKey, steps, agentTypes);
        if (assessment.UnreadableConfig)
        {
            List<StepConversionFinding> findings = [.. steps
                .Where(NewEngine.IsStoredCompile)
                .OrderBy(s => s.StepOrder)
                .Select(s => (Step: s, Setting: ReelBolt.Shared.Editing.StoredCompileConfigReader.UnreadableSetting(s.PlanConfigJson)))
                .Where(x => x.Setting is not null)
                .Select(x => new StepConversionFinding(x.Step.StepOrder, x.Step.StepType, NewEngine.UnreadableCode, NewEngine.UnreadableMessage(x.Setting!)))];
            return new(SavedWorkflowConversionStatus.Blocked, findings);
        }

        if (assessment.MissingPlanStep is { } missing)
            return new(SavedWorkflowConversionStatus.Blocked, [new StepConversionFinding(0, StepType.Agent, NewEngine.PlanMissingCode, NewEngine.PlanMissingMessage(missing))]);

        return new(assessment.EditionKey is null ? SavedWorkflowConversionStatus.NothingToConvert : SavedWorkflowConversionStatus.Convertible, []);
    }

    /// <summary>Analyzes, and for a convertible workflow rewrites <paramref name="steps"/> in place (the same rewrite a snapshot does). Returns the verdict.</summary>
    public static SavedWorkflowConversionReport Convert(string? templateKey, IList<WorkflowStep> steps, Guid renderAgentId, IReadOnlyDictionary<Guid, AgentType>? agentTypes = null)
    {
        SavedWorkflowConversionReport report = Analyze(templateKey, [.. steps], agentTypes);
        if (report.Status == SavedWorkflowConversionStatus.Convertible)
            NewEngine.Apply(NewEngine.Assess(templateKey, steps, agentTypes), steps, renderAgentId);
        return report;
    }
}
