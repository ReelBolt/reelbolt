using ReelBolt.Shared.Workflows.RunTimeline;

namespace ReelBolt.WorkflowEngine.Services.Video.Timeline.Translators;

/// <summary>The audio family: the resolved music bed (<c>PlaceMusic</c>) and sound effect cues (<c>PlaceSound</c>), by id and word only.</summary>
public static class AudioTranslator
{
    /// <summary>The anchor id of a voice line (its file and program span are registered under it).</summary>
    public static string VoiceId(string lineId) => "voice:" + lineId;

    public static TranslationResult Translate(
        TranslatorAuthor author, ResolvedMusic? music, IReadOnlyList<ResolvedSfxCue>? sfx,
        IReadOnlyList<ResolvedVoiceoverLine>? voice = null)
    {
        List<TimelineAction> actions = [];

        if (music is not null && !string.IsNullOrWhiteSpace(music.TrackId))
        {
            actions.Add(TranslatorSupport.Make(
                author, TimelineActionKind.PlaceMusic, [music.TrackId],
                TranslatorSupport.WordsOf(("fit", music.LoopInput ? "loop" : "once"))));
        }

        foreach (ResolvedSfxCue cue in sfx ?? [])
        {
            actions.Add(TranslatorSupport.Make(
                author, TimelineActionKind.PlaceSound, [cue.SfxId, cue.AnchorId],
                TranslatorSupport.WordsOf(("timing", cue.Timing))));
        }

        foreach (ResolvedVoiceoverLine line in voice ?? [])
            actions.Add(TranslatorSupport.Make(author, TimelineActionKind.PlaceVoiceLine, [VoiceId(line.LineId)]));

        return new TranslationResult(actions, []);
    }
}
