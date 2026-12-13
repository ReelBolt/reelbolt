using Microsoft.EntityFrameworkCore;
using ReelBolt.Inference.Api.Controllers.Dto;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.Apps;

namespace ReelBolt.Inference.Api.Services.Workflows;

/// <summary>
/// Save-time check of a <see cref="VideoSourceKind.TimelineRange"/> source, beside the StepResult one
/// (<see cref="StepConfigSaveValidator.ValidateStepResultSourcesAsync(IEnumerable{CreateWorkflowStepRequest}, Func{Guid, CancellationToken, Task{bool}}, CancellationToken)"/>):
/// the source must be well formed and name a live timeline of the workflow's own project. A missing, deleted and foreign
/// timeline get one message, so a foreign id reveals nothing.
/// </summary>
public static class TimelineSourceSaveValidator
{
    /// <summary>The errors for <paramref name="steps"/> saved into <paramref name="projectId"/>; empty when every timeline source is usable.</summary>
    public static async Task<IReadOnlyList<string>> ValidateAsync(
        InferenceApiDbContext db, Guid projectId, IEnumerable<CreateWorkflowStepRequest> steps, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        List<string> errors = [];
        Dictionary<Guid, bool> known = [];
        foreach ((CreateWorkflowStepRequest step, VideoSourceRef? maybeSource) in TimelineSourcesOf(steps))
        {
            if (maybeSource is not { } source)
            {
                errors.Add(Unreadable(step));
                continue;
            }

            if (Shape(step, source) is { } malformed)
            {
                errors.Add(malformed);
                continue;
            }

            Guid id = source.TimelineId!.Value;
            if (!known.TryGetValue(id, out bool inProject))
            {
                inProject = await db.EditTimelines.AsNoTracking().AnyAsync(t => t.Id == id && t.ProjectId == projectId, ct);
                known[id] = inProject;
            }

            if (!inProject)
                errors.Add(NotFound(step));
        }

        return errors;
    }

    /// <summary>The synchronous twin of <see cref="ValidateAsync"/>, same rules and wording.</summary>
    public static IReadOnlyList<string> Validate(InferenceApiDbContext db, Guid projectId, IEnumerable<CreateWorkflowStepRequest> steps)
    {
        ArgumentNullException.ThrowIfNull(db);
        List<string> errors = [];
        Dictionary<Guid, bool> known = [];
        foreach ((CreateWorkflowStepRequest step, VideoSourceRef? maybeSource) in TimelineSourcesOf(steps))
        {
            if (maybeSource is not { } source)
            {
                errors.Add(Unreadable(step));
                continue;
            }

            if (Shape(step, source) is { } malformed)
            {
                errors.Add(malformed);
                continue;
            }

            Guid id = source.TimelineId!.Value;
            if (!known.TryGetValue(id, out bool inProject))
            {
                inProject = db.EditTimelines.AsNoTracking().Any(t => t.Id == id && t.ProjectId == projectId);
                known[id] = inProject;
            }

            if (!inProject)
                errors.Add(NotFound(step));
        }

        return errors;
    }

    private static string? Shape(CreateWorkflowStepRequest step, VideoSourceRef source) =>
        source.Validate() is { } error ? $"Step {step.StepOrder} (VideoAnalyze): {error}" : null;

    private static string Unreadable(CreateWorkflowStepRequest step) =>
        $"Step {step.StepOrder} (VideoAnalyze): {AppsOnTimeline.SourceUnreadableCode}: the timeline source could not be read; check the config for repeated or malformed properties.";

    private static string NotFound(CreateWorkflowStepRequest step) =>
        $"Step {step.StepOrder} (VideoAnalyze): the timeline source names a timeline that is not in this project.";

    private static IEnumerable<(CreateWorkflowStepRequest Step, VideoSourceRef? Source)> TimelineSourcesOf(IEnumerable<CreateWorkflowStepRequest> steps)
    {
        foreach (CreateWorkflowStepRequest step in steps)
        {
            if (!StepConfigSaveValidator.TryParseStepType(step.StepType, out StepType type)
                || type != StepType.VideoAnalyze
                || string.IsNullOrWhiteSpace(step.VideoAnalyzeConfigJson))
            {
                continue;
            }

            WorkflowStep probe = new() { StepType = StepType.VideoAnalyze, StepOrder = step.StepOrder, VideoAnalyzeConfigJson = step.VideoAnalyzeConfigJson };
            if (TimelineSourceConfig.IsUnreadable(probe))
            {
                if (TimelineSourceConfig.NamesTimelineRange(probe))
                    yield return (step, null);
                continue;
            }

            foreach (TimelineSourceSlot slot in TimelineSourceConfig.SlotsOf(probe))
                yield return (step, slot.Source);
        }
    }
}
