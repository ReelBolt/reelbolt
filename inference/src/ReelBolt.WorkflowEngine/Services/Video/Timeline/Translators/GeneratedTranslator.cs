using ReelBolt.Shared.Workflows.RunTimeline;

namespace ReelBolt.WorkflowEngine.Services.Video.Timeline.Translators;

/// <summary>
/// The generated family: every generated clip the compile resolved is one <see cref="TimelineActionKind.PlaceGeneratedClip"/> naming its
/// resolved span. The order is the fold's: cold opens first (they prepend the body), then seam bridges (they splice into it), then the
/// cutaways painted over it, then the end cards appended after it.
/// </summary>
public static class GeneratedTranslator
{
    public static TranslationResult Translate(TranslatorAuthor author, IReadOnlyList<AnchorResolvedSpan>? resolvedSpans, ITimelineAnchors? anchors)
    {
        IReadOnlyList<AnchorResolvedSpan> spans = resolvedSpans ?? anchors?.ResolvedSpans ?? [];
        List<TimelineAction> actions = [];
        List<TimelineActionDrop> dropped = [];

        IEnumerable<AnchorResolvedSpan> generated = spans
            .Where(s => AnchorResolvedSpanKinds.IsGenerated(s.Kind))
            .OrderBy(s => Rank(s.Kind))
            .ThenBy(s => s.OutputStartSec)
            .ThenBy(s => s.Id, StringComparer.Ordinal);

        int ordinal = 0;
        foreach (AnchorResolvedSpan span in generated)
        {
            if (!AnchorResolvedSpanKinds.IsLaidGenerated(span.Kind) || span.FileId == Guid.Empty)
            {
                dropped.Add(TranslatorSupport.NoParity(author, TimelineActionKind.PlaceGeneratedClip, [span.Id], ordinal++));
                continue;
            }

            actions.Add(TranslatorSupport.Make(
                author, TimelineActionKind.PlaceGeneratedClip, [span.Id],
                reason: span.Purpose));
        }

        return new TranslationResult(actions, dropped);
    }

    private static int Rank(string kind) => kind switch
    {
        AnchorResolvedSpanKinds.ColdOpen => 0,
        AnchorResolvedSpanKinds.SeamBridge => 1,
        AnchorResolvedSpanKinds.Cutaway => 2,
        AnchorResolvedSpanKinds.EndCard => 3,
        _ => 4
    };
}
