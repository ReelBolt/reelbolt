using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows.RunTimeline;

namespace ReelBolt.WorkflowEngine.Services.Video.Timeline;

/// <summary>The audio family: the music bed, sound cues and voice lines, each a clip of a file the artifact names.</summary>
public sealed partial class TimelineFold
{
    private const double MaxSoundSeconds = 3.0;
    private const long TimingNudgeFrames = 3;

    /// <summary>PlaceMusic [trackId]: the track from the start of the program to its end, no longer than the file.</summary>
    private Step CompilePlaceMusic(EditTimeline document, TimelineAction action, string key)
    {
        if (anchors.Asset(action.Ids.FirstOrDefault() ?? "") is not { } asset) return Step.Fail(TimelineDropReason.TargetGone);
        long end = ProgramEnd(document);
        if (end <= 0) return Step.Fail(TimelineDropReason.AnchorCutAway);
        if (anchors.SoundMix?.Music is { } bed && bed.TrackId == action.Ids[0]) return PlaceKeptBed(document, action, key, asset, bed, end);
        if (asset.DurationSec is { } sec) end = Math.Min(end, Frames(document, sec));

        Keyframed<double>? gain = anchors.ProgramPlan?.MusicGainDb is { } db && db != 0 ? new Keyframed<double>(db) : null;
        MediaClip clip = new(ItemIdOf(key), Truncate(action.Ids[0], 40), 0, Math.Max(1, end), asset.Ref, GainDb: gain);
        return PlaceFree(document, "Music", TrackKind.Audio, clip) is { } next ? Step.Ok(next) : Step.Fail(TimelineDropReason.Overlap);
    }

    /// <summary>The bed as the compile resolved it: from its shifted start to where it stops playing, repeated end to end when it loops, with its level, dip under speech and fades.</summary>
    private Step PlaceKeptBed(EditTimeline document, TimelineAction action, string key, AnchorAsset asset, AnchorMusicBed bed, long programEnd)
    {
        double fps = Fps(document);
        Keyframed<double>? gain = MusicBedKeys.Build(bed, fps);
        if (gain is null) return Step.Fail(TimelineDropReason.SettingRejected);

        long start = bed.StartShiftSec > 0 ? Frames(document, bed.StartShiftSec) : 0;
        long sourceIn = bed.StartShiftSec < 0 ? Frames(document, -bed.StartShiftSec) : 0;
        long end = Math.Min(programEnd, Math.Max(start + 1, Frames(document, bed.PlayEndSec)));
        long trackLength = asset.DurationSec is { } sec ? Math.Max(1, Frames(document, sec) - sourceIn) : end - start;
        long pieceLength = bed.Loop ? trackLength : Math.Min(trackLength, end - start);
        long fadeIn = Math.Min(Frames(document, bed.FadeInSec), end - start);
        long fadeOut = Math.Min(Frames(document, bed.FadeOutSec), end - start);

        EditTimeline next = document;
        for (int piece = 0; start + piece * pieceLength < end; piece++)
        {
            long from = start + piece * pieceLength, to = Math.Min(end, from + pieceLength);
            bool first = piece == 0, last = to == end;
            MediaClip clip = new(ItemIdOf(key, piece), Truncate("Music " + action.Ids[0], 40), from, to, asset.Ref, SourceIn: first ? sourceIn : 0, GainDb: gain,
                FadeInFrames: first ? Math.Min(fadeIn, to - from) : 0, FadeOutFrames: last ? Math.Min(fadeOut, to - from) : 0);
            if (PlaceFree(next, "Music", TrackKind.Audio, clip) is not { } placed) return Step.Fail(TimelineDropReason.Overlap);
            next = placed;
        }

        return Step.Ok(bed.Limit ? WithSoleSoundtrackLimiter(next, ItemIdOf(key)) : next);
    }

    private static EditTimeline WithSoleSoundtrackLimiter(EditTimeline document, Guid firstPiece) =>
        document with
        {
            Tracks = [.. document.Tracks.Select(t => t.Items.Any(i => i.Id == firstPiece)
                ? t with { Dynamics = (t.Dynamics ?? new AudioDynamics()) with { Limiter = new AudioLimiter(MusicMixFilterBuilder.SoleSoundtrackCeilingDb) } }
                : t)]
        };

    /// <summary>PlaceSound [sfxId, anchorId]: the cue starts where the anchor does, nudged by its timing word.</summary>
    private Step CompilePlaceSound(EditTimeline document, TimelineAction action, string key)
    {
        if (action.Ids.Count < 2 || anchors.Asset(action.Ids[0]) is not { } asset) return Step.Fail(TimelineDropReason.TargetGone);
        if (RangeOfIds(document, [action.Ids[1]]) is not { } range) return Step.Fail(TimelineDropReason.AnchorCutAway);

        if (!Known(action, ("timing", ["oncut", "onbeat", "exact", "lead", "lag"]))) return Step.Fail(TimelineDropReason.SettingRejected);

        AnchorSfxCue? kept = anchors.SoundMix?.Sfx.FirstOrDefault(c => c.SfxId == action.Ids[0] && c.AnchorId == action.Ids[1]);
        long start = kept is not null
            ? Math.Max(0, Frames(document, kept.StartSec))
            : Word(action, "timing") switch
            {
                "lead" => Math.Max(0, range.Start - TimingNudgeFrames),
                "lag" => range.Start + TimingNudgeFrames,
                _ => range.Start
            };
        long length = kept is null
            ? Frames(document, Math.Min(asset.DurationSec ?? MaxSoundSeconds, MaxSoundSeconds))
            : Frames(document, Math.Min(kept.PlaySec, asset.DurationSec ?? kept.PlaySec));
        long clipLength = Math.Max(1, length);
        MediaClip clip = new(ItemIdOf(key), Truncate(action.Ids[0], 40), start, start + clipLength, asset.Ref,
            GainDb: kept is null ? null : new Keyframed<double>(Math.Round(kept.GainDb, 3)),
            FadeOutFrames: kept is null ? 0 : Math.Min(clipLength, Frames(document, kept.FadeOutSec)),
            FadeOutSec: kept?.FadeOutSec)
        {
            Intent = new ItemIntent("sfx", SafeId(action.Ids[1]), Word(action, "timing"))
        };
        return PlaceFree(document, "Sfx", TrackKind.Audio, clip) is { } next ? Step.Ok(next) : Step.Fail(TimelineDropReason.Overlap);
    }

    /// <summary>PlaceVoiceLine [lineId]: the generated line from where the compile put it on the program.</summary>
    private Step CompilePlaceVoiceLine(EditTimeline document, TimelineAction action, string key)
    {
        string id = action.Ids.FirstOrDefault() ?? "";
        if (anchors.Asset(id) is not { } asset || asset.Ref.ProjectFileId is not { } file || file == Guid.Empty)
            return Step.Fail(TimelineDropReason.VoiceLineUnregistered);
        if (anchors.Resolve(id) is not { Domain: AnchorDomain.Program } span || ProgramRange(document, span) is not { } range)
            return Step.Fail(TimelineDropReason.AnchorCutAway);

        long length = asset.DurationSec is { } sec ? Math.Max(1, (long)Math.Floor(sec * Fps(document))) : range.End - range.Start;
        MediaClip clip = new(ItemIdOf(key), Truncate(id, 40), range.Start, range.Start + length, asset.Ref);
        return PlaceFree(document, "Voice", TrackKind.Audio, clip) is { } next ? Step.Ok(next) : Step.Fail(TimelineDropReason.Overlap);
    }

    /// <summary>SetDialogueMutes: the compile's SilenceTrim Mute spans silence the cut's own sound (the dialogue track).</summary>
    private Step CompileSetDialogueMutes(EditTimeline document, TimelineAction action, string key)
    {
        if (anchors.SilenceMuteWindows is not { Count: > 0 } windows) return Step.Ok(document);
        double fps = Fps(document);
        long programEnd = document.Tracks.SelectMany(t => t.Items).Select(i => i.RecordOut).DefaultIfEmpty(0).Max();
        IReadOnlyList<MutedSpan> spans = [.. windows
            .Select(w => new MutedSpan(
                (long)Math.Round(w.StartSec * fps, MidpointRounding.AwayFromZero),
                Math.Min(programEnd, (long)Math.Round(w.EndSec * fps, MidpointRounding.AwayFromZero))))
            .Where(s => s.StartFrame >= 0 && s.EndFrame > s.StartFrame)
            .OrderBy(s => s.StartFrame)];
        if (spans.Count == 0) return Step.Ok(document);

        (EditTimeline withAudio, Track audio) = EnsureTrack(document, DialogTrack, TrackKind.Audio);
        return Step.Ok(withAudio with { Tracks = [.. withAudio.Tracks.Select(t => t.Id == audio.Id ? t with { MutedSpans = spans } : t)] });
    }
}
