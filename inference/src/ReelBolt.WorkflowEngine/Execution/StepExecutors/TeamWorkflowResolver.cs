using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.Apps;
using ReelBolt.Shared.Workflows.Team;
using ReelBolt.WorkflowEngine.Execution.Snapshots;

namespace ReelBolt.WorkflowEngine.Execution.StepExecutors;

/// <summary>
/// Derives the roster and the stations of a whole-workflow team from the saved graph and the run's app inputs. A Conditional on
/// input.* is a roster filter (sound effects off: no sound designer); any other Conditional cannot be known before the run, so both
/// of its branches stay in play.
/// </summary>
public static class TeamWorkflowResolver
{
    /// <summary>The answer a Conditional on app inputs gives for this run, or null when it depends on anything else.</summary>
    public static Func<int, bool?> Decider(IReadOnlyList<WorkflowStep> steps, ILogger? logger = null) => order =>
    {
        WorkflowStep? step = steps.FirstOrDefault(s => s.StepOrder == order);
        if (step is null || step.StepType != StepType.Conditional || AppInputsAmbient.Current is not { } inputs)
            return null;
        string expression = step.ConditionExpression ?? "";
        if (!expression.Contains(AppInputPlaceholders.ExpressionPrefix, StringComparison.Ordinal) || IsDecisionMode(step.ConditionalConfigJson))
            return null;
        try
        {
            return ExpressionEvaluator.EvaluateCore(expression, "", inputs.ExpressionParameters, logger, AppInputPlaceholders.ExpressionPrefix);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            logger?.LogDebug(ex, "Roster filter on step {Step} could not be evaluated; both branches stay in play", order);
            return null;
        }
    };

    public static TeamWorkflowPlan Plan(TeamStepConfig cfg, WorkflowStep team, IReadOnlyList<WorkflowStep> steps, ILogger? logger = null) =>
        TeamWorkflow.Plan(
            cfg, team.StepOrder,
            [.. steps.Select(s => new TeamNode(s.StepOrder, s.StepType, s.TrueBranchStepOrder, s.FalseBranchStepOrder))],
            Decider(steps, logger));

    private static bool IsDecisionMode(string? json) =>
        !string.IsNullOrWhiteSpace(json) && json.Contains("\"Decision\"", StringComparison.OrdinalIgnoreCase);
}
