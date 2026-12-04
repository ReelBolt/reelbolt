using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows;

namespace ReelBolt.Inference.Api.Services.Editing;

/// <summary>
/// The editor entry for a run's film seeds a NEW timeline from the film. A film made from an editor timeline
/// (<see cref="StepType.TimelineRender"/>) already HAS that timeline; opening it is what the entry should do, and the
/// film-seed route cannot carry masks or region effects. This resolves the timeline the render step drew from, so the
/// editor entry can open it instead of seeding.
/// </summary>
public static class SourceTimelineResolver
{
    private static readonly JsonSerializerOptions ConfigJson = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    /// <summary>
    /// The source timeline, when one can be opened, or null with the step order that produced the censored film (so the
    /// caller can name that step and offer the one before it). When the censoring step is known,
    /// <see cref="PreviousStepResultId"/> is the result of the nearest earlier step the same run executed, so the caller
    /// can link to it. Both timeline fields are null for a film that is not an editor render.
    /// </summary>
    public sealed record Resolution(Guid? SourceTimelineId, int? CensoringStepOrder, Guid? PreviousStepResultId);

    /// <summary>
    /// Resolves the timeline a step result's film came from: the producing step as the run used it (its snapshot step,
    /// else the live step), and — when that step is a <see cref="StepType.TimelineRender"/> naming an
    /// <c>EditTimelineId</c> that still exists in this project — that timeline's id. A render whose timeline is gone,
    /// deleted or unreadable returns null plus the step's order.
    /// </summary>
    public static async Task<Resolution> ResolveAsync(InferenceApiDbContext db, Guid projectId, WorkflowStepResult stepResult, CancellationToken ct)
    {
        WorkflowStep? producing = await ProducingStepAsync(db, stepResult, ct);
        if (producing is not { StepType: StepType.TimelineRender })
        {
            return new(null, null, null);
        }

        Guid? timelineId = null;
        try
        {
            TimelineRenderStepConfig? config = string.IsNullOrWhiteSpace(producing.TimelineRenderConfigJson)
                ? null
                : JsonSerializer.Deserialize<TimelineRenderStepConfig>(producing.TimelineRenderConfigJson, ConfigJson);
            timelineId = config?.EditTimelineId;
        }
        catch (JsonException)
        {
            return await CensoredAsync(db, stepResult, producing.StepOrder, ct);
        }

        if (timelineId is not { } id || id == Guid.Empty)
        {
            return await CensoredAsync(db, stepResult, producing.StepOrder, ct);
        }

        bool readable = await db.EditTimelines.AsNoTracking()
            .AnyAsync(t => t.Id == id && t.ProjectId == projectId, ct);
        return readable
            ? new(id, null, null)
            : await CensoredAsync(db, stepResult, producing.StepOrder, ct);
    }

    private static async Task<Resolution> CensoredAsync(InferenceApiDbContext db, WorkflowStepResult stepResult, int censoringStepOrder, CancellationToken ct) =>
        new(null, censoringStepOrder, await PreviousResultAsync(db, stepResult, censoringStepOrder, ct));

    /// <summary>
    /// The result of the nearest earlier step this run executed before <paramref name="censoringStepOrder"/>, or null
    /// when the run has none. Superseded results are audit only, so they are never offered as the step before.
    /// </summary>
    private static async Task<Guid?> PreviousResultAsync(InferenceApiDbContext db, WorkflowStepResult stepResult, int censoringStepOrder, CancellationToken ct) =>
        await (from r in db.WorkflowStepResults.AsNoTracking()
               join s in db.WorkflowSteps.AsNoTracking() on r.WorkflowStepId equals s.Id
               where r.WorkflowExecutionId == stepResult.WorkflowExecutionId
                   && r.Id != stepResult.Id
                   && r.SupersededAt == null
                   && s.StepOrder < censoringStepOrder
               orderby s.StepOrder descending, r.ExecutedAt descending
               select (Guid?)r.Id)
            .FirstOrDefaultAsync(ct);

    private static async Task<WorkflowStep?> ProducingStepAsync(InferenceApiDbContext db, WorkflowStepResult stepResult, CancellationToken ct)
    {
        WorkflowStep? live = await db.WorkflowSteps.AsNoTracking()
            .FirstOrDefaultAsync(s => s.Id == stepResult.WorkflowStepId, ct);
        if (live is null)
        {
            return null;
        }

        Guid? snapshotId = await db.WorkflowExecutions.AsNoTracking()
            .Where(e => e.Id == stepResult.WorkflowExecutionId)
            .Select(e => e.SnapshotDefinitionId)
            .FirstOrDefaultAsync(ct);
        if (snapshotId is { } id && live.WorkflowDefinitionId != id)
        {
            WorkflowStep? frozen = await db.WorkflowSteps.AsNoTracking()
                .FirstOrDefaultAsync(s => s.WorkflowDefinitionId == id && s.StepOrder == live.StepOrder, ct);
            if (frozen is not null)
            {
                return frozen;
            }
        }

        return live;
    }
}
