using System.Text.Json.Nodes;
using ReelBolt.Shared.Workflows;

namespace ReelBolt.WorkflowEngine.Services.Video;

/// <summary>Which music track the beat grid is read from, and the grid the analysis already carries for it (null when it has to be measured).</summary>
public sealed record MusicGridChoice(Guid? FileId, MusicBeatAnalysis? FactsGrid, string? TrackName, string? Reason)
{
    public static MusicGridChoice Pick(RunTimelineStepConfig config, VideoAnalysisArtifact artifact, string? plannedTrackId)
    {
        if (!config.EnableMusic)
            return new MusicGridChoice(null, null, null, "music_not_enabled");

        Guid? fileId = null;
        if (plannedTrackId is { Length: > 0 } trackId && (artifact.OfferedMusicIds ?? []).Contains(trackId))
            fileId = artifact.MusicCandidates?.FirstOrDefault(m => m.Id == trackId)?.ProjectFileId;

        fileId ??= config.MusicTrackProjectFileId;
        if (fileId is null)
            return new MusicGridChoice(null, null, null, "no_music_track");

        VideoAnalysisMusicBeat? facts = artifact.Music?.ProjectFileId == fileId
            ? artifact.Music.Beat
            : artifact.MusicCandidates?.FirstOrDefault(m => m.ProjectFileId == fileId)?.Beat;
        string? trackName = artifact.Music?.ProjectFileId == fileId
            ? artifact.Music.FileName
            : artifact.MusicCandidates?.FirstOrDefault(m => m.ProjectFileId == fileId)?.FileName;
        return new MusicGridChoice(fileId, facts is null ? null : MusicBeatProbe.FromFacts(facts), trackName, null);
    }
}

/// <summary>A resolved beat grid with where it came from, or why there is none.</summary>
public sealed record ResolvedMusicGrid(MusicBeatAnalysis? Grid, string GridSource, string? TrackName, Guid? FileId, string? Reason);

/// <summary>The beat-synced cut: the spans moved onto the music's grid, the report node and the beat lines the cuts were placed on.</summary>
public sealed record BeatSyncCutResult(
    List<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> Spans, JsonObject Node, IReadOnlyList<double>? Lines)
{
    public bool Applied => Node["applied"]?.GetValue<bool>() == true;
}

/// <summary>
/// The pure half of cutting to the beat: once the grid is resolved, every span's tail moves onto the music's beat or bar and the cut
/// nearest the drop lands on it. Shared by the compile and the run-timeline cut resolver so both place the same cuts.
/// </summary>
public static class BeatSyncCutStage
{
    public static BeatSyncCutResult Apply(
        RunTimelineStepConfig config,
        List<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> spans,
        ResolvedMusicGrid music,
        IReadOnlyList<double> narrationFloors,
        IReadOnlyList<double>? footageBeforeFit,
        double bodyShiftSec)
    {
        var node = new JsonObject { ["mode"] = config.BeatSync.ToString(), ["applied"] = false };
        if (music.Grid is not { } grid)
        {
            node["reason"] = music.Reason ?? "no_beat_grid";
            return new BeatSyncCutResult(spans, node, null);
        }

        double total = spans.Sum(sp => sp.End - sp.Start);
        MusicBeatAnalysis bodyGrid = MusicFilmTime.ToBodyTime(grid, bodyShiftSec, out bool dropInColdOpen);
        List<double> beats = MusicFilmTime.LinesInBodyTime(
            BeatSyncPlanner.LoopedGrid(grid.BeatTimes(grid.DurationSec), grid.DurationSec, total + grid.BarSec - bodyShiftSec), bodyShiftSec);
        List<double> bars = MusicFilmTime.LinesInBodyTime(
            BeatSyncPlanner.LoopedGrid(grid.BarTimes(grid.DurationSec), grid.DurationSec, total + grid.BarSec - bodyShiftSec), bodyShiftSec);
        (List<double> durations, List<BeatSyncCut> cuts, bool dropAligned) = BeatSyncPlanner.Plan(
            spans.Select(sp => sp.End - sp.Start).ToList(), beats, bars, grid.BeatSec, bodyGrid.DropSec,
            useBars: config.BeatSync == VideoBeatSync.Bar, minDurations: narrationFloors,
            maxDurations: footageBeforeFit is { } footage && footage.Count == spans.Count ? footage : null);
        if (narrationFloors.Any(f => f > 0))
            node["narrationProtectedSpans"] = narrationFloors.Count(f => f > 0);

        var synced = spans.Select((sp, i) => (sp.Start, sp.Start + durations[i], sp.SourceIndex, sp.OriginIds)).ToList();
        node["applied"] = true;
        node["track"] = ReelBolt.WorkflowEngine.Execution.StepExecutors.VideoAnalyzeStepExecutor.SanitizeUserName(
            music.TrackName, (music.FileId ?? Guid.Empty).ToString("N"));
        node["gridSource"] = music.GridSource;
        node["bpm"] = grid.Bpm;
        node["beatSec"] = Math.Round(grid.BeatSec, 4);
        node["barSec"] = Math.Round(grid.BarSec, 4);
        node["dropSec"] = grid.DropSec;
        if (bodyShiftSec != 0)
        {
            node["bodyShiftMs"] = Math.Round(bodyShiftSec * 1000.0, 1);
            node["dropBodySec"] = bodyGrid.DropSec is { } bodyDrop ? Math.Round(bodyDrop, 3) : null;
        }

        if (dropInColdOpen)
            node["dropReason"] = "drop_in_cold_open";
        node["dropAligned"] = dropAligned;
        node["keptWholeSpans"] = cuts.Count(c => c.Grid == "none");
        node["trimmedSec"] = Math.Round(cuts.Sum(c => c.TrimmedSec), 3);
        if (footageBeforeFit is { } fit && fit.Count == spans.Count)
            node["targetLength"] = true;
        node["cuts"] = new JsonArray(cuts.Select(c => (JsonNode)new JsonObject
        {
            ["segment"] = c.Segment,
            ["outputEndSec"] = c.OutputEndSec,
            ["snappedEndSec"] = c.SnappedEndSec,
            ["trimmedSec"] = c.TrimmedSec,
            ["grid"] = c.Grid
        }).ToArray());
        List<double> lines = [.. beats];
        if (bodyGrid.DropSec is { } dropLine)
            lines.Add(dropLine);
        return new BeatSyncCutResult(synced, node, lines);
    }
}
