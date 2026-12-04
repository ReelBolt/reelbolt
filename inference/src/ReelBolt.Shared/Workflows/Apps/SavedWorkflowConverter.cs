using ReelBolt.Shared.Data.Models;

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

    /// <summary>The new engine cannot make this film yet: each film step is named with a code.</summary>
    Blocked = 3,
}

/// <summary>One step the new engine cannot take: its order, type, a stable code and a plain sentence.</summary>
public sealed record StepConversionFinding(int StepOrder, StepType StepType, string Code, string Message);

/// <summary>The verdict for one workflow: the status and, when blocked, one finding per film step.</summary>
public sealed record SavedWorkflowConversionReport(SavedWorkflowConversionStatus Status, IReadOnlyList<StepConversionFinding> Findings);

/// <summary>
/// Rewrites a saved workflow's steps for the new engine (<see cref="NewEngine"/>), or says why it cannot. It uses
/// <see cref="NewEngine.Assess"/> and <see cref="NewEngine.Apply"/>, so it cannot disagree with a run's snapshot. Pure: it never reads the switch.
/// </summary>
public static class SavedWorkflowConverter
{
    /// <summary>The code of a film step the new engine does not make yet.</summary>
    public const string NotSupportedCode = NewEngine.RefusalCode;

    /// <summary>The code of a film step in a recipe that was edited away from the one the new engine covers.</summary>
    public const string RecipeEditedCode = "RECIPE_EDITED";

    /// <summary>Judges the steps without changing them. <paramref name="agentTypes"/> is the agent type of each step's agent, when the caller knows them; a covered promo that lost its scriptwriter or author is then blocked.</summary>
    public static SavedWorkflowConversionReport Analyze(string? templateKey, IReadOnlyCollection<WorkflowStep> steps, IReadOnlyDictionary<Guid, AgentType>? agentTypes = null)
    {
        if (NewEngine.IsConverted(steps))
            return new(SavedWorkflowConversionStatus.AlreadyConverted, []);
        NewEngine.Assessment assessment = NewEngine.Assess(templateKey, steps, agentTypes);
        if (!assessment.Supported)
        {
            bool edited = templateKey is not null && NewEngine.CoveredKeys.Contains(templateKey, StringComparer.OrdinalIgnoreCase);
            string code = edited ? RecipeEditedCode : NotSupportedCode;
            List<StepConversionFinding> findings = [.. steps
                .Where(s => IsFilmStep(s.StepType))
                .OrderBy(s => s.StepOrder)
                .Select(s => new StepConversionFinding(s.StepOrder, s.StepType, code, NewEngine.RefusalMessage(s.StepType)))];
            if (findings.Count == 0 && assessment.UncoveredStep is { } missing)
                findings.Add(new StepConversionFinding(0, missing, code, NewEngine.RefusalMessage(missing)));
            return new(SavedWorkflowConversionStatus.Blocked, findings);
        }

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

    private static bool IsFilmStep(StepType type) =>
        type is StepType.VideoCompile or StepType.EditRoom or StepType.GraphicsRoom or StepType.ColorGradeRoom or StepType.DailiesRoom or StepType.VideoEnhance;
}
