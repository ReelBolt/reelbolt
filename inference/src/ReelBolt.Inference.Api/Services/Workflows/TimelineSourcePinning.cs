using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Shared.Briefs;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.Apps;

namespace ReelBolt.Inference.Api.Services.Workflows;

/// <summary>A timeline-source refusal: the answer to send and its stable code.</summary>
public sealed record TimelineSourceRefusal(ActionResult Result, string Code, string Message);

/// <summary>
/// Run-start pinning of <see cref="VideoSourceKind.TimelineRange"/> sources (docs/design/apps-on-timeline.md, "Run start").
/// An Execute checks each source against its project's timeline, refuses a stale explicit revision, validates the range and
/// returns the pins for the run's stored brief; the saved workflow is never written. A Retry or Resume judges the run's own
/// steps with its stored pins laid on: it never pins again and only needs the pinned revision to still be readable.
/// </summary>
public sealed class TimelineSourcePinning(InferenceApiDbContext db)
{
    /// <summary>What a run start learns about its timeline sources: a refusal, or the pins to store and the steps to price.</summary>
    public sealed record Start(TimelineSourceRefusal? Refusal, IReadOnlyList<TimelinePin>? Pins, IReadOnlyList<WorkflowStep>? PricedSteps = null)
    {
        public static Start None { get; } = new(null, null);
    }

    /// <summary>
    /// The one run-start answer for timeline sources, shared by the REST gate and the assistant and MCP execute path. While
    /// <paramref name="enabled"/> is false any timeline source is refused; otherwise an Execute is judged and pinned, and a Retry or
    /// Resume (<paramref name="run"/>) judges its stored pins. Pins are laid onto steps in memory for pricing; the original config
    /// text of each is recorded in <paramref name="laidOn"/> so the caller can put it back.
    /// </summary>
    public async Task<Start> StartAsync(
        Guid projectId, Guid workflowId, RunStartPricing pricing, RunStartRun? run, bool enabled,
        List<(WorkflowStep Step, string? ConfigJson)> laidOn, CancellationToken ct)
    {
        bool existingRun = run is not null;
        IReadOnlyList<WorkflowStep>? judged = pricing.Steps;
        if (judged is not null && !HasTimelineSource(judged) && !judged.Any(TimelineSourceConfig.MayReadTimelineRange) && run?.TimelinePins is not { Count: > 0 })
            return Start.None;
        judged ??= await db.WorkflowSteps.AsNoTracking()
            .Where(s => s.WorkflowDefinitionId == workflowId && s.WorkflowDefinition.ProjectId == projectId && s.StepType == StepType.VideoAnalyze)
            .ToListAsync(ct);

        bool unreadable = enabled && judged.Any(TimelineSourceConfig.IsUnreadable);
        if (!unreadable && !HasTimelineSource(judged) && !judged.Any(TimelineSourceConfig.MayReadTimelineRange))
            return Start.None;
        if (!enabled)
        {
            return new Start(new TimelineSourceRefusal(
                new ObjectResult(new { code = AppsOnTimeline.SourceDisabledCode, message = "Running an app on a timeline is switched off." })
                { StatusCode = StatusCodes.Status400BadRequest },
                AppsOnTimeline.SourceDisabledCode,
                "A timeline source is not available."), null);
        }

        if (unreadable)
            return new Start(Unreadable(), null);

        if (existingRun)
            LayOn(judged, run!.TimelinePins, laidOn);

        Verdict verdict = await JudgeAsync(projectId, judged, pin: !existingRun, ct);
        if (verdict.Refusal is not null || existingRun)
            return new Start(verdict.Refusal, null);

        LayOn(judged, verdict.Pins, laidOn);
        IReadOnlyList<WorkflowStep>? priced = null;
        if (pricing.Steps is null && verdict.Pins.Count > 0)
        {
            List<WorkflowStep> workflowSteps = await db.WorkflowSteps.AsNoTracking()
                .Where(s => s.WorkflowDefinitionId == workflowId && s.WorkflowDefinition.ProjectId == projectId)
                .OrderBy(s => s.StepOrder)
                .ToListAsync(ct);
            TimelineSourceConfig.ApplyPins(workflowSteps, verdict.Pins);
            priced = workflowSteps;
        }

        return new Start(null, verdict.Pins, priced);
    }

    private static void LayOn(IReadOnlyList<WorkflowStep> steps, IReadOnlyList<TimelinePin>? pins, List<(WorkflowStep Step, string? ConfigJson)> laidOn)
    {
        if (pins is not { Count: > 0 })
            return;
        foreach (WorkflowStep step in steps)
            laidOn.Add((step, step.VideoAnalyzeConfigJson));
        TimelineSourceConfig.ApplyPins(steps, pins);
    }

    /// <summary>The verdict of judging a run's timeline sources: a refusal, or the pins an Execute stores.</summary>
    public sealed record Verdict(TimelineSourceRefusal? Refusal, IReadOnlyList<TimelinePin> Pins);

    /// <summary>Whether any VideoAnalyze step of <paramref name="steps"/> reads a timeline range.</summary>
    public static IDisposable Restoring(List<(WorkflowStep Step, string? ConfigJson)> laidOn) => new ConfigRestore(laidOn);

    private sealed class ConfigRestore(List<(WorkflowStep Step, string? ConfigJson)> laidOn) : IDisposable
    {
        public void Dispose()
        {
            foreach ((WorkflowStep step, string? configJson) in laidOn)
                step.VideoAnalyzeConfigJson = configJson;
        }
    }

    public static bool HasTimelineSource(IEnumerable<WorkflowStep> steps) => steps.Any(step => TimelineSourceConfig.SlotsOf(step).Count > 0);

    /// <summary>
    /// Judges the timeline sources of <paramref name="steps"/>. When <paramref name="pin"/> is true (an Execute) a null revision
    /// is pinned to the current one and a whole-timeline range gets its frames; the pins are returned and, so the run can be
    /// priced, also laid onto <paramref name="steps"/> (the caller restores them). Returns the refusal, or the pins.
    /// </summary>
    public async Task<Verdict> JudgeAsync(Guid projectId, IReadOnlyList<WorkflowStep> steps, bool pin, CancellationToken ct)
    {
        List<TimelinePin> pins = [];
        foreach (WorkflowStep step in steps.OrderBy(s => s.StepOrder))
        {
            foreach (TimelineSourceSlot slot in TimelineSourceConfig.SlotsOf(step))
            {
                if (await JudgeSlotAsync(projectId, slot, pin, pins, ct) is { } refusal)
                {
                    return new Verdict(refusal, []);
                }
            }
        }

        return new Verdict(null, pins);
    }

    private async Task<TimelineSourceRefusal?> JudgeSlotAsync(
        Guid projectId, TimelineSourceSlot slot, bool pin, List<TimelinePin> pins, CancellationToken ct)
    {
        VideoSourceRef source = slot.Source;
        if (source.TimelineId is not { } timelineId || timelineId == Guid.Empty)
        {
            return NotFound();
        }

        var timeline = await db.EditTimelines.AsNoTracking()
            .Where(t => t.Id == timelineId && t.ProjectId == projectId)
            .Select(t => new { t.Revision, t.DocumentJson })
            .FirstOrDefaultAsync(ct);
        if (timeline is null)
        {
            return NotFound();
        }

        if (!pin)
        {
            return await JudgePinnedAsync(timelineId, source, timeline.Revision, ct);
        }

        if (source.TimelineRevision is { } explicitRevision && explicitRevision != timeline.Revision)
        {
            return Changed(timeline.Revision, "The timeline changed after this run was set up. Choose the range again.");
        }

        if (source.Validate() is { } invalid)
        {
            return RangeInvalid(invalid);
        }

        long length = DocumentLength(timeline.DocumentJson);
        long inFrame = source.TimelineInFrame ?? 0;
        long outFrame = source.TimelineOutFrame ?? length;
        if (inFrame < 0 || outFrame <= inFrame || outFrame > length)
        {
            return RangeInvalid($"The range {inFrame}-{outFrame} is empty, backwards or past the end of the timeline ({length} frames).");
        }

        pins.Add(new TimelinePin(slot.Step.StepOrder, slot.Index, timelineId, timeline.Revision, inFrame, outFrame));
        return null;
    }

    private async Task<TimelineSourceRefusal?> JudgePinnedAsync(Guid timelineId, VideoSourceRef source, int currentRevision, CancellationToken ct)
    {
        if (source.TimelineRevision is not { } pinned)
        {
            return Changed(currentRevision, "This run has no pinned timeline revision. Start it again from the timeline.");
        }

        if (pinned == currentRevision)
        {
            return null;
        }

        bool snapshotKept = await db.EditTimelineSnapshots.AsNoTracking()
            .AnyAsync(s => s.TimelineId == timelineId && s.Revision == pinned, ct);
        return snapshotKept
            ? null
            : Changed(currentRevision, "The timeline version this run was started on is no longer available.");
    }

    private static long DocumentLength(string documentJson)
    {
        try
        {
            EditTimeline? document = JsonSerializer.Deserialize<EditTimeline>(documentJson, EditTimelineJson.Options);
            return document is null ? 0 : document.Tracks.SelectMany(t => t.Items).Select(i => i.RecordOut).DefaultIfEmpty(0).Max();
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or ArgumentException or InvalidOperationException)
        {
            return 0;
        }
    }

    /// <summary>The refusal of a step config that names a timeline source but cannot be read the way the engine reads it.</summary>
    public static TimelineSourceRefusal Unreadable() =>
        Refusal(StatusCodes.Status400BadRequest, AppsOnTimeline.SourceUnreadableCode, "The timeline source in this workflow could not be read.", null);

    private static TimelineSourceRefusal NotFound() =>
        Refusal(StatusCodes.Status404NotFound, AppsOnTimeline.TimelineNotFoundCode, "That timeline was not found in this project.", null);

    private static TimelineSourceRefusal Changed(int currentRevision, string message) =>
        Refusal(StatusCodes.Status409Conflict, AppsOnTimeline.TimelineChangedCode, message, currentRevision);

    private static TimelineSourceRefusal RangeInvalid(string message) =>
        Refusal(StatusCodes.Status400BadRequest, AppsOnTimeline.RangeInvalidCode, message, null);

    private static TimelineSourceRefusal Refusal(int status, string code, string message, int? currentRevision)
    {
        object body = currentRevision is { } revision
            ? new { code, message, currentRevision = revision }
            : new { code, message };
        return new TimelineSourceRefusal(new ObjectResult(body) { StatusCode = status }, code, message);
    }
}
