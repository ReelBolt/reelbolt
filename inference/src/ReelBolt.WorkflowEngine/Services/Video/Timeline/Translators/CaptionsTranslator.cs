using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;

namespace ReelBolt.WorkflowEngine.Services.Video.Timeline.Translators;

/// <summary>
/// The captions family: one <c>AddTitle</c> per captioned line (its cues' words joined), marked with the word <c>role=caption</c>.
/// A karaoke line is one <c>AddTitle</c> per word cue, carrying the spoken prefix, so the highlight the compile draws is laid.
/// </summary>
public static class CaptionsTranslator
{
    /// <summary>The anchor id of one karaoke word cue of a line; the compile registers a program span under it.</summary>
    public static string CueAnchorId(ResolvedCaptionCue cue) => $"{cue.LineId}-w{cue.CueIndex}";

    public static TranslationResult Translate(TranslatorAuthor author, IReadOnlyList<ResolvedCaptionCue>? cues, CaptionStyle? style = null)
    {
        List<TimelineAction> actions = [];
        IEnumerable<IGrouping<string, ResolvedCaptionCue>> lines = (cues ?? []).GroupBy(c => c.LineId);
        foreach (IGrouping<string, ResolvedCaptionCue> line in lines)
        {
            if (style == CaptionStyle.Karaoke)
            {
                foreach (ResolvedCaptionCue cue in line.OrderBy(c => c.CueIndex))
                {
                    Dictionary<string, string> words = new() { ["role"] = "caption" };
                    if (!string.IsNullOrEmpty(cue.HighlightPrefix)) words["highlight"] = cue.HighlightPrefix;
                    actions.Add(TranslatorSupport.Make(author, TimelineActionKind.AddTitle, [CueAnchorId(cue)], words, cue.Text));
                }

                continue;
            }

            string text = string.Join(' ', line.OrderBy(c => c.CueIndex).Select(c => c.Text));
            actions.Add(TranslatorSupport.Make(
                author, TimelineActionKind.AddTitle, [line.Key],
                new Dictionary<string, string> { ["role"] = "caption" }, text));
        }

        return new TranslationResult(actions, []);
    }
}
