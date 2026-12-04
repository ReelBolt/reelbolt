using ReelBolt.Shared.Data.OutputSchemas;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;

namespace ReelBolt.WorkflowEngine.Services.Video.Timeline.Translators;

/// <summary>
/// The cut family: the keep spans of the edit decision (<c>KeepSpans</c>) and the speed ramps (<c>AddRamp</c>, cut-class
/// because it changes program time). When the compile resolved its spans, the decision's dynamics are already laid in those
/// spans (the speeds, strobes and whips) and need no action of their own; without resolved spans they have no parity and are dropped.
/// </summary>
public static class CutTranslator
{
    public static TranslationResult Translate(
        TranslatorAuthor author, VideoEditDecisionOutput? decision, IReadOnlyList<SpeedRampRequest>? ramps,
        IReadOnlyList<AnchorResolvedSpan>? resolvedSpans = null)
    {
        List<TimelineAction> actions = [];
        List<TimelineActionDrop> dropped = [];

        if (resolvedSpans is { Count: > 0 })
        {
            VideoEditKeepSpan[] keeps = [.. (decision?.Keep ?? []).Where(k => !string.IsNullOrWhiteSpace(k.FromId) && !string.IsNullOrWhiteSpace(k.ToId))];
            foreach (AnchorResolvedSpan resolved in resolvedSpans)
            {
                if (resolved.Kind != AnchorResolvedSpanKinds.Footage)
                {
                    continue;
                }

                VideoEditKeepSpan? origin = resolved.OriginIds.Select(id => keeps.FirstOrDefault(k => k.FromId == id)).FirstOrDefault(k => k is not null);
                actions.Add(TranslatorSupport.Make(
                    author, TimelineActionKind.KeepSpans, [resolved.Id, resolved.Id],
                    TranslatorSupport.WordsOf(("transition", origin?.Transition), ("speed", origin?.TransitionSpeed)),
                    reason: origin?.Reason));
            }
        }
        else
        {
            foreach (VideoEditKeepSpan span in decision?.Keep ?? [])
            {
                if (string.IsNullOrWhiteSpace(span.FromId) || string.IsNullOrWhiteSpace(span.ToId)) continue;
                actions.Add(TranslatorSupport.Make(
                    author, TimelineActionKind.KeepSpans, [span.FromId, span.ToId],
                    TranslatorSupport.WordsOf(("transition", span.Transition), ("speed", span.TransitionSpeed)),
                    reason: span.Reason));
            }

            int ordinal = 0;
            foreach (DynamicsEntryOutput entry in decision?.Dynamics ?? [])
            {
                string[] ids = new[] { entry.AnchorId, entry.OtherId }.Where(i => !string.IsNullOrWhiteSpace(i)).ToArray();
                dropped.Add(TranslatorSupport.NoParity(author, TimelineActionKind.AddRamp, [entry.Effect, .. ids], ordinal++));
            }
        }

        foreach (SpeedRampRequest ramp in ramps ?? [])
        {
            actions.Add(TranslatorSupport.Make(
                author, TimelineActionKind.AddRamp, [ramp.EventId],
                TranslatorSupport.WordsOf(
                    ("ramp", TranslatorSupport.Word(ramp.Ramp)),
                    ("strength", TranslatorSupport.Word(ramp.Strength)),
                    ("span", TranslatorSupport.Word(ramp.Span)))));
        }

        return new TranslationResult(actions, dropped);
    }
}
