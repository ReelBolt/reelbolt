using System.Text.Json;
using ReelBolt.Shared.Data.OutputSchemas;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Video.Events;

namespace ReelBolt.WorkflowEngine.Services.Video.Timeline;

/// <summary>
/// A motion-plan move becomes a reframe on the compile's source clip, which the run timeline lays as the clip's own
/// scale and position. A canvas fit is also laid there, so the two cannot share a clip: the resolver refuses the
/// combination by name when the plan reframes a source the run's format would fit, and lets an identity fit through.
/// The plan is read with the compile's own reader, so a near-miss plan the compile still applies cannot slip past.
/// </summary>
public static class MotionPlanReframeFit
{
    /// <summary>The plan's reframed sources, or the refusal that the plan could not be read at all.</summary>
    public sealed record Scan(IReadOnlyList<int> Sources, string? Error);

    /// <summary>
    /// The analysis sources the motion plan's accepted cues reframe (its event moves and follows). The plan is read
    /// exactly as the compile reads it; a text that is neither plain nor quote-normalized JSON is refused, never
    /// treated as a plan with no moves.
    /// </summary>
    public static Scan Read(VideoAnalysisArtifact artifact, VideoCompileStepConfig config, string? planJson)
    {
        if (!config.EnableMotion || string.IsNullOrWhiteSpace(planJson))
            return new Scan([], null);

        MotionPlanOutput? plan;
        try
        {
            plan = VideoCompileStepExecutor.DeserializeWithQuoteFallback<MotionPlanOutput>(planJson, VideoCompileStepExecutor.DecisionJsonOptions);
        }
        catch (JsonException)
        {
            plan = null;
        }

        if (plan is null)
        {
            return new Scan([], "The motion plan could not be read. The run timeline cannot tell whether it moves the camera on a clip that this run's "
                + $"{VideoCompileParityInventory.LabelOf(nameof(VideoCompileStepConfig.OutputFit))} would also refit. Check the motion plan, or run without it.");
        }

        MotionTranslation translation = MotionPlanTranslator.Translate(plan, artifact.OfferedEventIds ?? [], config, config.EnableGraphics,
            new MotionReasonContext(
                artifact.OfferedEventIds ?? [],
                [.. (artifact.InsertRegions ?? []).Select(t => t.Id), .. (artifact.SegmentationTracks ?? []).Select(t => t.Id)],
                [.. (artifact.CursorTracks ?? []).Select(t => t.Id)],
                [.. artifact.Words.Select(w => w.Id)],
                MotionReasonContext.JustifyingFrom(artifact.Events)));

        HashSet<int> sources = [];
        foreach (EventMoveRequest move in translation.Moves)
        {
            if (VideoEventOffers.Find(artifact, move.EventId) is { } ev)
            {
                sources.Add(ev.SourceIndex ?? 0);
                continue;
            }

            if (move.WordId is { Length: > 0 } wordId
                && artifact.Words.FirstOrDefault(w => w.Id == wordId) is { } word)
            {
                sources.Add(word.SourceIndex);
            }
        }

        foreach (FollowSubjectRequest follow in translation.Follows ?? [])
        {
            if (FollowSubjectExpander.TryResolve(artifact, follow.TrackId, out int sourceIndex, out _, out _, out _))
                sources.Add(sourceIndex);
        }

        return new Scan([.. sources], null);
    }

    /// <summary>The plain refusal when one of <paramref name="sources"/> would take a canvas fit on a plan-reframed clip, or null.</summary>
    public static string? Refusal(AnchorCanvasFit fit, IReadOnlyList<int> sources)
    {
        foreach (int source in sources)
        {
            AnchorSourceFit? sourceFit = fit.SourceFit(source);
            bool nonIdentity = sourceFit is { Cover: true } || (sourceFit is { Pad: true } && fit.Fill == "Blur");
            if (nonIdentity)
            {
                return $"The motion plan moves the camera on source {source + 1}, and this run's {VideoCompileParityInventory.LabelOf(nameof(VideoCompileStepConfig.OutputFit))} would also refit that clip. "
                    + $"The run timeline cannot lay a plan move and a canvas fit on the same clip. Choose the original format, or remove the move on source {source + 1}.";
            }
        }

        return null;
    }
}
