using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Services.Video.TimelineRender;

namespace ReelBolt.WorkflowEngine.Services.Video.Timeline.Translators;

/// <summary>
/// S14 post-pass: the loudness target (<c>SetProgramLoudness</c>; a music bed with no target normalises to Web, as the compile
/// does) and the voice-over mix (<c>SetVoiceoverMix</c>). Approximate: the dB and millisecond numbers snap to the nearest duck word.
/// </summary>
public static class AudioParityTranslator
{
    public static TranslationResult Translate(TranslatorAuthor author, VideoCompileStepConfig config, ResolvedMusic? music, ITimelineAnchors? anchors = null)
    {
        List<TimelineAction> actions = [];

        ProgramLoudness target = config.LoudnessTarget == ProgramLoudness.Off && music is not null ? ProgramLoudness.Web : config.LoudnessTarget;
        string? loudness = target switch
        {
            ProgramLoudness.Social => "social",
            ProgramLoudness.Web => "streaming",
            ProgramLoudness.Broadcast => "broadcast",
            _ => null
        };
        if (loudness is not null)
            actions.Add(TranslatorSupport.Make(author, TimelineActionKind.SetProgramLoudness, [], TranslatorSupport.WordsOf(("word", loudness))));

        if (config.ShadowOnly)
            actions.Add(TranslatorSupport.Make(author, TimelineActionKind.SetProgramAudioLayout, []));

        // Spoken lines state the mix whatever the mode: a pick-up mutes the film's own sound under it, and a line that runs past the cut holds the last picture (the fold lays the compile's own windows and hold).
        if (config.VoiceoverMode != VoiceoverMode.OverMusic || config.EnablePickups || config.EnableVoiceover)
        {
            string mode = config.VoiceoverMode switch { VoiceoverMode.DuckDialogue => "duckDialogue", VoiceoverMode.ReplaceDialogue => "replaceDialogue", _ => "overMusic" };
            actions.Add(TranslatorSupport.Make(
                author, TimelineActionKind.SetVoiceoverMix, [],
                new Dictionary<string, string>
                {
                    ["mode"] = mode,
                    ["depth"] = SeamWords.DepthWord(config.VoiceoverDuckDb),
                    ["ramp"] = SeamWords.RampWord(config.VoiceoverDuckRampMs)
                }));
        }

        if (anchors?.SilenceMuteWindows is { Count: > 0 })
            actions.Add(TranslatorSupport.Make(author, TimelineActionKind.SetDialogueMutes, []));

        return new TranslationResult(actions, []);
    }
}
