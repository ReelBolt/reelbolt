using ReelBolt.Shared.Data.Models;
using System.Text.Json.Nodes;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Services.Video.TimelineRender;

namespace ReelBolt.WorkflowEngine.Services.Video.Timeline;

/// <summary>S14 parity: program loudness, the voice-over mix (duck keys) and seam transitions. Words only in; numbers from first-party tables.</summary>
public sealed partial class TimelineFold
{
    private static readonly HashSet<string> LoudnessWordSet = new(StringComparer.Ordinal) { "social", "streaming", "broadcast" };

    private static EditTimeline WithProgram(EditTimeline d, Func<ProgramIntent, ProgramIntent> change)
    {
        EditTimelineSettings s = d.Settings;
        ProgramIntent program = change(s.Program ?? new ProgramIntent());
        EditTimelineSettings next = new(s.Width, s.Height, s.Rate, s.SampleRate, s.PixelAspect, s.AspectPolicy, s.StartTimecodeFrames, program);
        return d with { Settings = next };
    }

    private static ProgramIntent Copy(ProgramIntent p, string? loudness = null, string? voiceOverMode = null, string? duckDepth = null, string? duckRamp = null) =>
        new(loudness ?? p.Loudness, p.Transition, voiceOverMode ?? p.VoiceOverMode, duckDepth ?? p.DuckDepth, duckRamp ?? p.DuckRamp, p.TransitionFrames, p.SeamAudio, p.Grade, p.Fades, p.AudioLayout);

    /// <summary>
    /// SetProgramFades: the start and end fades of the whole program, as the compile resolved them (the lengths, after its own collapse of a
    /// fade-in and fade-out longer than the program, and the colour, come from its kept plan). Without the plan the action is dropped.
    /// </summary>
    private Step CompileSetProgramFades(EditTimeline document, TimelineAction action, string key)
    {
        if (anchors.ProgramPlan?.Fade is not { } fade) return Step.Fail(TimelineDropReason.FadesNotKept);
        ProgramFades fades = new(fade.VideoInSec * 1000.0, fade.VideoOutSec * 1000.0, fade.AudioInSec * 1000.0, fade.AudioOutSec * 1000.0, fade.Color);
        return Step.Ok(WithProgram(document, p => new ProgramIntent(p.Loudness, p.Transition, p.VoiceOverMode, p.DuckDepth, p.DuckRamp, p.TransitionFrames, p.SeamAudio, p.Grade, fades, p.AudioLayout)));
    }

    /// <summary>
    /// SetProgramAudioLayout: the channel layout the compile delivered the sound in, from its kept plan. Without a kept layout (a stereo
    /// program, or a compile that wrote its plan before the layout was kept) the document is unchanged and the sound is delivered as stereo.
    /// </summary>
    private Step CompileSetProgramAudioLayout(EditTimeline document, TimelineAction action, string key)
    {
        string? layout = anchors.ProgramPlan?.AudioLayout;
        if (layout is null) return Step.Ok(document);
        if (!ProgramAudioLayout.Words.Contains(layout)) return Step.Fail(TimelineDropReason.ValidatorRefused);
        return Step.Ok(WithProgram(document, p => new ProgramIntent(p.Loudness, p.Transition, p.VoiceOverMode, p.DuckDepth, p.DuckRamp, p.TransitionFrames, p.SeamAudio, p.Grade, p.Fades, layout)));
    }

    /// <summary>SetProgramLoudness {word}: the program loudness word in the render settings.</summary>
    private Step CompileSetProgramLoudness(EditTimeline document, TimelineAction action, string key)
    {
        string word = Word(action, "word");
        if (!LoudnessWordSet.Contains(word)) return Step.Fail(TimelineDropReason.ValidatorRefused);
        return Step.Ok(WithProgram(document, p => Copy(p, loudness: word)));
    }

    /// <summary>
    /// SetVoiceoverMix {mode, depth, ramp}: the words go to the program settings; under duckDialogue or replaceDialogue the
    /// cut's dialogue track gets duck keys around every voice line (replaceDialogue ducks to silence).
    /// </summary>
    private Step CompileSetVoiceoverMix(EditTimeline document, TimelineAction action, string key)
    {
        string mode = Word(action, "mode", "overMusic");
        string depth = Word(action, "depth", "medium");
        string ramp = Word(action, "ramp", "medium");
        if (!EditTimelineValidator.VoiceOverModes.Contains(mode) || !EditTimelineValidator.DuckDepths.Contains(depth) || !EditTimelineValidator.DuckRamps.Contains(ramp))
            return Step.Fail(TimelineDropReason.ValidatorRefused);

        EditTimeline next = WithProgram(document, p => Copy(p, voiceOverMode: mode, duckDepth: depth, duckRamp: ramp));
        // The compile kept its own gate (the windows it ducked and silenced, the dip and the ramp): the cut's sound gets exactly those keys
        // (a track that already carries an authored duck keeps it). Without the kept gate the words alone stand and the keys are derived at
        // render time from the then-current voice clips (DuckSolver), so a moved line moves its duck.
        if (anchors.VoiceMix?.Gate is { } gate && Find(next, DialogTrack) is { Items.Count: > 0 } dialogue
            && !(dialogue.Duck is { } existing && (existing.Keys is { Count: > 0 } || existing.Value != 0)))
        {
            if (DialogueGateKeys.Build(gate, Fps(next)) is not { } keys) return Step.Fail(TimelineDropReason.ValidatorRefused);
            next = next with { Tracks = [.. next.Tracks.Select(t => t.Id == dialogue.Id ? t with { Duck = keys } : t)] };
        }

        // A line that ran past the last picture: the compile held the last frame until it finished (plus a short tail). The same hold, as a
        // freeze-frame clip of the last picture that follows it.
        if (anchors.VoiceMix is { HoldSec: > 0 } mix)
        {
            if (Find(next, VideoTrack) is not { } video || video.Items.OfType<MediaClip>().OrderByDescending(c => c.RecordOut).FirstOrDefault() is not { } last)
                return Step.Fail(TimelineDropReason.AnchorCutAway);
            long length = Math.Max(1, Frames(next, mix.HoldSec));
            long lastSource = last.SourceIn + Math.Max(0, (long)Math.Round((last.RecordOut - last.RecordIn) * last.PlaybackRate) - 1);
            MediaClip hold = new(ItemIdOf(key, 2), Truncate("Hold " + last.Name, 40), last.RecordOut, last.RecordOut + length, last.AssetRef, SourceIn: lastSource, Hold: true);
            next = next with { Tracks = [.. next.Tracks.Select(t => t.Id == video.Id ? t with { Items = [.. t.Items, hold] } : t)] };
        }

        return Step.Ok(next);
    }

    /// <summary>
    /// SetSeam [keptSpanFromId] {transition, length, audio?}: the seam before the cut clip that kept span made becomes a Transition
    /// item (the engine's addTransition, so handles and adjacency are checked) and the linked dialogue gets the matching audio seam.
    /// </summary>
    private Step CompileSetSeam(EditTimeline document, TimelineAction action, string key)
    {
        string type = Word(action, "transition");
        if (SeamWords.LengthSeconds(Word(action, "length", "medium")) is not { } seconds || !EditTimelineValidator.TransitionTypes.Contains(type))
            return Step.Fail(TimelineDropReason.ValidatorRefused);
        if (Find(document, VideoTrack) is not { } video || action.Ids.Count == 0) return Step.Fail(TimelineDropReason.AnchorCutAway);

        List<MediaClip> clips = [.. video.Items.OfType<MediaClip>().OrderBy(c => c.RecordIn)];
        int at = clips.FindIndex(c => c.Intent?.AnchorId == action.Ids[0]);
        if (at < 1) return Step.Fail(TimelineDropReason.AnchorCutAway);
        MediaClip outgoing = clips[at - 1];

        long length = Math.Max(1, Frames(document, seconds));
        long before = length / 2;
        long after = length - before;
        string audioWord = Word(action, "audio", document.Settings.Program?.SeamAudio ?? "crossfade");
        if (!EditTimelineValidator.SeamAudioWords.Contains(audioWord)) audioWord = "crossfade";

        JsonObject Transition(Guid id, string? audio)
        {
            JsonObject node = new()
            {
                ["id"] = id.ToString(),
                ["name"] = Truncate("Seam " + action.Ids[0], 40),
                ["transitionType"] = type,
                ["easing"] = "linear",
                ["enabled"] = true
            };
            if (audio is not null) node["audioRamp"] = audio;
            return node;
        }

        PrimitiveResult seamResult = primitives.AddTransition(document, outgoing.Id.ToString(), Transition(ItemIdOf(key), null), before, after);
        if (seamResult.Edit is not { } videoEdit) return Step.Fail(TimelineDropReason.ValidatorRefused);
        EditTimeline next = videoEdit.Document;
        if (Find(next, DialogTrack) is not null && outgoing.LinkId is { } link)
        {
            Item? sound = Find(next, DialogTrack)!.Items.FirstOrDefault(i => i is MediaClip m && m.LinkId == link);
            if (sound is not null)
            {
                // The dialogue may have no handle for a soft seam: a refusal leaves it a cut (the planner reports the same case on render).
                PrimitiveResult audio = primitives.AddTransition(next, sound.Id.ToString(), Transition(ItemIdOf(key, 1), audioWord), before, after);
                if (audio.Edit is { } audioEdit) next = audioEdit.Document;
            }
        }

        return Step.Ok(next);
    }
}
