using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using ReelBolt.Shared.IntegrationEvents;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.VideoEvents;

namespace ReelBolt.Engine.Local;

/// <summary>Beat grid in the hosted <c>PublicBeatsView</c> shape.</summary>
public sealed record BeatsView(
    string Status,
    string FileName,
    double Bpm,
    string? TempoWord,
    double Confidence,
    bool Steady,
    int BeatsPerBar,
    double DurationSec,
    double AnalysedSec,
    double? DropSec,
    double? OutroSec,
    int BarCount,
    IReadOnlyList<double> BarTimesSec,
    bool Truncated);

/// <summary>Reads that combine several stored analyses: the beat grid and the project's video events.</summary>
public sealed class FootageViews
{
    public const int MaxBarTimes = 64;
    public const string NoEventsMessage = "No video analysis with events was found in this project. Run an analysis with events switched on first.";

    private static readonly JsonSerializerOptions Json = MediaAnalysisJson.Options;
    private readonly LocalStore _store;
    private readonly Func<string, string> _versionOf;

    public FootageViews(LocalStore store, Func<string, string> versionOf)
    {
        _store = store;
        _versionOf = versionOf;
    }

    public BeatsView? Beats(FileRecord file)
    {
        var row = _store.GetAnalysis(file.Sha256, FootageKinds.Beats, _versionOf(FootageKinds.Beats));
        if (row is null || row.ErrorCode is not null)
        {
            return null;
        }

        var beats = JsonSerializer.Deserialize<AnalysisBeatsResult>(row.Json, Json);
        if (beats is null)
        {
            return null;
        }

        List<double> bars = [];
        if (beats.BeatsPerBar > 0 && beats.BeatTimesSec.Count > 0)
        {
            var first = Math.Clamp(beats.FirstDownbeatIndex, 0, beats.BeatTimesSec.Count - 1);
            for (var i = first; i < beats.BeatTimesSec.Count; i += beats.BeatsPerBar)
            {
                bars.Add(beats.BeatTimesSec[i]);
            }
        }

        return new BeatsView(
            "ready",
            Path.GetFileName(file.RelPath),
            Math.Round(beats.Bpm, 1),
            beats.TempoWord,
            Math.Round(beats.Confidence, 2),
            beats.Steady,
            beats.BeatsPerBar,
            Math.Round(beats.DurationSec, 2),
            Math.Round(beats.AnalysedSec, 2),
            beats.DropSec is { } drop ? Math.Round(drop, 2) : null,
            beats.OutroSec is { } outro ? Math.Round(outro, 2) : null,
            bars.Count,
            [.. bars.Take(MaxBarTimes).Select(t => Math.Round(t, 2))],
            bars.Count > MaxBarTimes);
    }

    public JsonObject? ListEvents(Guid projectId, int? source, string? section, IReadOnlyList<string>? types, int? limit)
    {
        var artifact = BuildArtifact(projectId);
        return artifact is null ? null : Whitelist(VideoEventReader.List(artifact, source, section, types, limit), ["total", "shown", "truncated", "events", "error"]);
    }

    public JsonObject? DescribeWindow(Guid projectId, string fromEventId, string toEventId)
    {
        var artifact = BuildArtifact(projectId);
        return artifact is null
            ? null
            : Whitelist(VideoEventReader.Describe(artifact, fromEventId, toEventId), ["from", "to", "eventCount", "motion", "events", "suppressed", "speech", "error"]);
    }

    public VideoAnalysisArtifact? BuildArtifact(Guid projectId)
    {
        var sources = new List<VideoAnalysisSourceInfo>();
        var shots = new List<VideoAnalysisShot>();
        var silences = new List<VideoAnalysisSilenceSpan>();
        var events = new List<VideoAnalysisRenderEvent>();
        var shotNumber = 0;
        var silenceNumber = 0;
        var eventNumber = 0;

        foreach (var file in _store.ListFiles(projectId).Where(f => f.Kind == FileKinds.Video).OrderBy(f => f.RelPath, StringComparer.Ordinal))
        {
            var stored = ReadEvents(file);
            if (stored is null)
            {
                continue;
            }

            var index = sources.Count;
            sources.Add(new VideoAnalysisSourceInfo(index, MediaRef.Of(file.Id), MediaOf(file.ProbeJson)));
            foreach (var range in ReadShots(file))
            {
                shots.Add(new VideoAnalysisShot($"s{shotNumber++}", range.StartSec, range.EndSec, SourceIndex: index));
            }

            foreach (var range in ReadSilences(file))
            {
                silences.Add(new VideoAnalysisSilenceSpan($"g{silenceNumber++}", range.StartSec, range.EndSec, SourceIndex: index));
            }

            foreach (var e in stored.Events)
            {
                var id = $"e{eventNumber++}";
                events.Add(new VideoAnalysisRenderEvent(
                    id, id, string.Empty, e.Frame, e.TimeSec, index,
                    Type: e.Type, Origin: "detected", Strength: e.Strength,
                    Region: e.Region is { } r ? new VideoEventRegion(r.X, r.Y, r.W, r.H) : null,
                    EndFrame: e.EndFrame, Direction: e.Direction, SpeedWord: e.Speed, Kind: e.Kind));
            }
        }

        if (events.Count == 0)
        {
            return null;
        }

        return new VideoAnalysisArtifact(
            2,
            sources[0].Media,
            shots,
            silences,
            [],
            [],
            [],
            new VideoAnalysisProvenance(VideoTranscriptionMode.Off, false, false),
            Sources: sources,
            Events: events);
    }

    private AnalysisEventsResult? ReadEvents(FileRecord file)
    {
        var row = _store.GetAnalysis(file.Sha256, FootageKinds.Events, _versionOf(FootageKinds.Events));
        if (row is null || row.ErrorCode is not null)
        {
            return null;
        }

        var result = JsonSerializer.Deserialize<AnalysisEventsResult>(row.Json, Json);
        return result is { Events.Count: > 0 } ? result : null;
    }

    private IReadOnlyList<AnalysisRange> ReadShots(FileRecord file)
    {
        var row = _store.GetAnalysis(file.Sha256, FootageKinds.Shots, _versionOf(FootageKinds.Shots));
        return row is { ErrorCode: null } ? JsonSerializer.Deserialize<AnalysisShotsResult>(row.Json, Json)?.Shots ?? [] : [];
    }

    private IReadOnlyList<AnalysisRange> ReadSilences(FileRecord file)
    {
        var row = _store.GetAnalysis(file.Sha256, FootageKinds.Silence, _versionOf(FootageKinds.Silence));
        return row is { ErrorCode: null } ? JsonSerializer.Deserialize<AnalysisSilenceResult>(row.Json, Json)?.Ranges ?? [] : [];
    }

    private static VideoAnalysisMedia MediaOf(string? probeJson)
    {
        if (string.IsNullOrWhiteSpace(probeJson))
        {
            return new VideoAnalysisMedia(0, 0, 1, 0, 0);
        }

        using var document = JsonDocument.Parse(probeJson);
        var root = document.RootElement;
        double Number(string name) => root.TryGetProperty(name, out var v) && v.TryGetDouble(out var d) ? d : 0;
        return new VideoAnalysisMedia(
            Number("durationSec"),
            (int)Number("fpsNum"),
            Math.Max(1, (int)Number("fpsDen")),
            (int)Number("width"),
            (int)Number("height"));
    }

    private static JsonObject Whitelist(string json, string[] keys)
    {
        var source = JsonNode.Parse(json, documentOptions: new JsonDocumentOptions { AllowTrailingCommas = true })!.AsObject();
        var result = new JsonObject();
        foreach (var key in keys)
        {
            if (source.TryGetPropertyValue(key, out var value))
            {
                result[key] = value?.DeepClone();
            }
        }

        return result;
    }
}
