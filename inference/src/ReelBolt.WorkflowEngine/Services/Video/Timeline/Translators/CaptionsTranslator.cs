using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.Shared.Workflows.RunTimeline;

namespace ReelBolt.WorkflowEngine.Services.Video.Timeline.Translators;

/// <summary>
/// The captions family: one <c>AddTitle</c> per cue, marked with the word <c>role=caption</c>, over the cue's own program window.
/// A karaoke cue carries the count of words already spoken, so the highlight the compile draws is laid.
/// </summary>
public static class CaptionsTranslator
{
    /// <summary>The anchor id of one karaoke word cue of a line; the compile registers a program span under it.</summary>
    public static string CueAnchorId(ResolvedCaptionCue cue) => $"{cue.LineId}-w{cue.CueIndex}";

    public static TranslationResult Translate(TranslatorAuthor author, IReadOnlyList<ResolvedCaptionCue>? cues, CaptionStyle? style = null)
    {
        List<TimelineAction> actions = [];
        foreach (ResolvedCaptionCue cue in (cues ?? []).OrderBy(c => c.LineId, StringComparer.Ordinal).ThenBy(c => c.CueIndex))
        {
            Dictionary<string, string> words = new() { ["role"] = "caption" };
            if (style == CaptionStyle.Karaoke && !string.IsNullOrEmpty(cue.HighlightPrefix))
                words["highlightWords"] = CaptionCueBuilder.Tokenize(cue.HighlightPrefix).Length.ToString(System.Globalization.CultureInfo.InvariantCulture);
            actions.Add(TranslatorSupport.Make(author, TimelineActionKind.AddTitle, [CueAnchorId(cue)], words, cue.Text));
        }

        return new TranslationResult(actions, []);
    }
}
