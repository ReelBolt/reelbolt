using System.Text.Json;
using System.Text.Json.Nodes;
using ReelBolt.Shared.IntegrationEvents;

namespace ReelBolt.Shared.Analysis;

internal sealed record ScreeningInput<T>(string State, string? Reason, T? Value, string? Degraded = null)
{
    public bool Ready => State == ScreeningInputStates.Ready;

    public static ScreeningInput<T> Missing(string reason) => new(ScreeningInputStates.NotMeasured, reason, default);
}

internal sealed record ScreeningShot(int Number, double Start, double End)
{
    public string Id => $"s{Number}";
}

internal sealed record ScreeningWord(int Number, string Text, double Start, double End, bool Estimated, string? Speaker = null)
{
    public string Id => $"w{Number}";

    public double Middle => (Start + End) / 2;
}

internal sealed record ScreeningTimed(double Start, double End, JsonObject Fields);

internal sealed record ScreeningGap(double Start, double End)
{
    public double Duration => End - Start;
}

internal sealed record ScreeningFilmFacts(double? Fps, int? FrameCount, double? DurationSec, string? DurationFrom);

internal sealed class ScreeningFilm
{
    public required ScreeningInput<List<ScreeningShot>> Shots { get; init; }

    public required ScreeningInput<List<ScreeningTimed>> Captions { get; init; }

    public required ScreeningInput<List<ScreeningTimed>> Looks { get; init; }

    public required ScreeningInput<List<ScreeningTimed>> Subtitles { get; init; }

    public required ScreeningInput<List<ScreeningWord>> Words { get; init; }

    public bool? SpeakerLabelsProvided { get; init; }

    public string? ShotsSource { get; init; }

    public required ScreeningInput<List<ScreeningGap>> Gaps { get; init; }

    public required ScreeningInput<List<ScreeningGap>> Silence { get; init; }

    public required ScreeningInput<List<AnalysisMotionWindow>> Motion { get; init; }

    public required ScreeningInput<List<AnalysisEvent>> Events { get; init; }

    public required ScreeningInput<List<double>> Beats { get; init; }

    public required IReadOnlyDictionary<string, ScreeningExtraInput> Extras { get; init; }

    public required ScreeningInput<ScreeningCuts> Cuts { get; init; }

    public required ScreeningInput<ScreeningAudio> Audio { get; init; }

    public required ScreeningInput<ScreeningTexts> Texts { get; init; }

    public required ScreeningFilmFacts Facts { get; init; }

    public required int SkippedShots { get; init; }

    public required double? SilenceDuration { get; init; }

    private static readonly JsonSerializerOptions Json = MediaAnalysisJson.Options;

    public static ScreeningFilm Parse(IReadOnlyDictionary<string, ScreeningStoredKind> stored, IReadOnlyDictionary<string, ScreeningExtraInput>? extras)
    {
        int skipped = 0;
        ScreeningInput<List<ScreeningShot>> shots = Read(stored, ScreeningInputNames.Shots, json =>
        {
            AnalysisShotsResult result = StoredRowShape.Parse<AnalysisShotsResult>(ScreeningInputNames.Shots, json, Json, r => StoredRowShape.Complete(r.Shots));
            List<ScreeningShot> list = [];
            int number = 0;
            foreach (AnalysisRange range in result.Shots)
            {
                number++;
                if (!double.IsFinite(range.StartSec) || !double.IsFinite(range.EndSec) || range.EndSec <= range.StartSec || range.StartSec < 0)
                {
                    skipped++;
                    continue;
                }

                list.Add(new ScreeningShot(number, range.StartSec, range.EndSec));
            }

            return (list.OrderBy(s => s.Start).ThenBy(s => s.Number).ToList(), result.Truncated ? "the stored shots were cut short" : null);
        });

        ScreeningTransitionsRead? exact = ScreeningTransitions.From(stored);
        string? shotsSource = exact is null ? null : "shots";
        if (exact is not null && exact.Shots is { } frameExact)
        {
            shots = new ScreeningInput<List<ScreeningShot>>(ScreeningInputStates.Ready, null, frameExact);
            skipped = 0;
            shotsSource = "transitions: frame exact";
        }

        ScreeningInput<List<AnalysisEvent>> events = Read(stored, ScreeningInputNames.Events, json =>
        {
            AnalysisEventsResult result = StoredRowShape.Parse<AnalysisEventsResult>(ScreeningInputNames.Events, json, Json, r => StoredRowShape.Complete(r.Events));
            List<AnalysisEvent> list = result.Events
                .Where(e => double.IsFinite(e.TimeSec) && double.IsFinite(e.Strength))
                .OrderBy(e => e.TimeSec)
                .ToList();
            string? degraded = result.Degraded ? "part of the event detection failed" : result.Truncated ? "the stored events were cut short" : null;
            return (list, degraded);
        });

        double? fps = null;
        int? frames = null;
        if (events.Ready && stored.TryGetValue(ScreeningInputNames.Events, out ScreeningStoredKind? eventsRow) && eventsRow.Json is { } eventsJson)
        {
            AnalysisEventsResult? result = StoredRowShape.TryParse<AnalysisEventsResult>(eventsJson, Json);
            if (result is { Fps: > 0 } && double.IsFinite(result.Fps))
            {
                fps = result.Fps;
                frames = result.FrameCount > 0 ? result.FrameCount : null;
            }
        }

        double? silenceDuration = null;
        ScreeningInput<List<ScreeningGap>> silence = Read(stored, ScreeningInputNames.Silence, json =>
        {
            AnalysisSilenceResult result = StoredRowShape.Parse<AnalysisSilenceResult>(ScreeningInputNames.Silence, json, Json, r => StoredRowShape.Complete(r.Ranges));
            silenceDuration = result.DurationSec is { } d && double.IsFinite(d) && d > 0 ? d : null;
            List<ScreeningGap> list = result.Ranges
                .Where(r => double.IsFinite(r.StartSec) && double.IsFinite(r.EndSec) && r.EndSec > r.StartSec)
                .Select(r => new ScreeningGap(r.StartSec, r.EndSec))
                .OrderBy(g => g.Start)
                .ToList();
            return (list, result.Truncated ? "the stored silences were cut short" : null);
        });

        ScreeningInput<List<AnalysisMotionWindow>> motion = Read(stored, ScreeningInputNames.Motion, json =>
        {
            AnalysisMotionResult result = StoredRowShape.Parse<AnalysisMotionResult>(ScreeningInputNames.Motion, json, Json, r => StoredRowShape.Complete(r.Windows));
            List<AnalysisMotionWindow> list = result.Windows
                .Where(w => double.IsFinite(w.StartSec) && double.IsFinite(w.EndSec) && double.IsFinite(w.Mean) && w.EndSec > w.StartSec)
                .OrderBy(w => w.StartSec)
                .ToList();
            return (list, result.Truncated ? "the stored motion windows were cut short" : null);
        });

        ScreeningInput<List<double>> beats = Read(stored, ScreeningInputNames.Beats, json =>
        {
            AnalysisBeatsResult result = StoredRowShape.Parse<AnalysisBeatsResult>(ScreeningInputNames.Beats, json, Json, r => r.BeatTimesSec is not null);
            return (result.BeatTimesSec.Where(double.IsFinite).ToList(), result.Truncated ? "the stored beats were cut short" : null);
        });

        bool? speakerLabelsProvided = null;
        ScreeningInput<List<ScreeningWord>> words = Read(stored, ScreeningInputNames.Transcript, json =>
        {
            AnalysisTranscriptResult result = StoredRowShape.Parse<AnalysisTranscriptResult>(ScreeningInputNames.Transcript, json, Json, r => StoredRowShape.Complete(r.Words));
            List<ScreeningWord> list = result.Words
                .Where(w => !string.IsNullOrWhiteSpace(w.Text) && double.IsFinite(w.StartSec) && double.IsFinite(w.EndSec))
                .OrderBy(w => w.StartSec)
                .Select((w, i) => new ScreeningWord(i + 1, w.Text.Trim(), w.StartSec, Math.Max(w.StartSec, w.EndSec), w.Estimated, string.IsNullOrWhiteSpace(w.Speaker) ? null : w.Speaker.Trim()))
                .ToList();
            speakerLabelsProvided = result.SpeakerLabelsProvided;
            return (list, result.Truncated ? "the stored transcript was cut short" : null);
        });

        ScreeningInput<List<ScreeningGap>> gaps = GapsOf(stored, words);

        ScreeningInput<List<ScreeningTimed>> captions = ReadTimed(stored, ScreeningInputNames.ShotCaptions, "shots");
        ScreeningInput<List<ScreeningTimed>> looks = ReadTimed(stored, ScreeningInputNames.ShotLook, "shots");
        ScreeningInput<List<ScreeningTimed>> subtitles = ReadTimed(stored, ScreeningInputNames.SubtitleTrack, "lines");

        double? maxShotEnd = shots is { Ready: true, Value: { Count: > 0 } list2 } ? list2.Max(s => s.End) : null;
        ScreeningFilmFacts facts = FactsOf(fps, frames, silenceDuration, maxShotEnd);

        Dictionary<string, ScreeningExtraInput> extra = [];
        foreach (string name in ScreeningInputNames.Extra)
        {
            extra[name] = extras is not null && extras.TryGetValue(name, out ScreeningExtraInput? given)
                ? given
                : name == ScreeningInputNames.Transitions && exact is not null
                    ? exact.Extra
                    : ScreeningExtraInput.NotMeasured(ScreeningJoin.NotStoredReason);
        }

        return new ScreeningFilm
        {
            Cuts = ScreeningExtraReads.Cuts(stored),
            Audio = ScreeningExtraReads.Audio(stored),
            Texts = ScreeningExtraReads.Texts(stored),
            Shots = shots,
            Captions = captions,
            Looks = looks,
            Subtitles = subtitles,
            Words = words,
            SpeakerLabelsProvided = speakerLabelsProvided,
            ShotsSource = shotsSource,
            Gaps = gaps,
            Silence = silence,
            Motion = motion,
            Events = events,
            Beats = beats,
            Extras = extra,
            Facts = facts,
            SkippedShots = skipped,
            SilenceDuration = silenceDuration
        };
    }

    private static ScreeningFilmFacts FactsOf(double? fps, int? frames, double? silenceDuration, double? maxShotEnd)
    {
        if (silenceDuration is { } probed)
        {
            return new ScreeningFilmFacts(fps, frames, probed, ScreeningInputNames.Silence);
        }

        if (fps is { } rate && frames is { } count)
        {
            return new ScreeningFilmFacts(fps, frames, count / rate, ScreeningInputNames.Events);
        }

        return new ScreeningFilmFacts(fps, frames, maxShotEnd, maxShotEnd is null ? null : ScreeningInputNames.Shots);
    }

    public string? DegradedNote()
    {
        List<string> notes = [];
        void Add(string name, string? degraded)
        {
            if (degraded is not null) notes.Add($"{name}: {degraded}");
        }

        Add(ScreeningInputNames.Shots, Shots.Degraded);
        Add(ScreeningInputNames.ShotCaptions, Captions.Degraded);
        Add(ScreeningInputNames.ShotLook, Looks.Degraded);
        Add(ScreeningInputNames.Transcript, Words.Degraded);
        Add(ScreeningInputNames.Silence, Silence.Degraded);
        Add(ScreeningInputNames.Motion, Motion.Degraded);
        Add(ScreeningInputNames.Events, Events.Degraded);
        Add(ScreeningInputNames.Beats, Beats.Degraded);
        Add(ScreeningInputNames.SubtitleTrack, Subtitles.Degraded);
        Add(ScreeningInputNames.Cutpoints, Cuts.Degraded);
        Add(ScreeningInputNames.Audio, Audio.Degraded);
        Add(ScreeningInputNames.Text, Texts.Degraded);
        return notes.Count == 0 ? null : "Some inputs are incomplete: " + string.Join("; ", notes) + ".";
    }

    private static ScreeningInput<List<ScreeningGap>> GapsOf(
        IReadOnlyDictionary<string, ScreeningStoredKind> stored, ScreeningInput<List<ScreeningWord>> words)
    {
        if (!words.Ready || !stored.TryGetValue(ScreeningInputNames.Transcript, out ScreeningStoredKind? row) || row.Json is not { } json)
        {
            return ScreeningInput<List<ScreeningGap>>.Missing("transcript not measured");
        }

        AnalysisTranscriptResult? result = StoredRowShape.TryParse<AnalysisTranscriptResult>(json, Json);
        if (result?.Gaps is not { } gaps || !StoredRowShape.Complete(gaps))
        {
            return ScreeningInput<List<ScreeningGap>>.Missing("transcript stored without measured gaps");
        }

        List<ScreeningGap> list = gaps
            .Where(g => double.IsFinite(g.StartSec) && double.IsFinite(g.EndSec) && g.EndSec >= g.StartSec)
            .Select(g => new ScreeningGap(g.StartSec, g.EndSec))
            .OrderBy(g => g.Start)
            .ToList();
        return new ScreeningInput<List<ScreeningGap>>(ScreeningInputStates.Ready, null, list);
    }

    private static ScreeningInput<List<ScreeningTimed>> ReadTimed(
        IReadOnlyDictionary<string, ScreeningStoredKind> stored, string kind, string arrayName) =>
        Read(stored, kind, json =>
        {
            JsonNode root = JsonNode.Parse(json) ?? throw new JsonException();
            JsonArray array = root[arrayName] as JsonArray ?? throw new JsonException();
            List<ScreeningTimed> list = [];
            bool bad = false;
            foreach (JsonNode? item in array)
            {
                if (item is JsonObject fields
                    && TryNumber(fields["startSec"], out double start)
                    && TryNumber(fields["endSec"], out double end)
                    && end >= start)
                {
                    list.Add(new ScreeningTimed(start, end, fields));
                }
                else
                {
                    bad = true;
                }
            }

            bool truncated = root["truncated"] is JsonValue t && t.TryGetValue(out bool flag) && flag;
            string? degraded = truncated ? $"the stored {kind} were cut short" : bad ? $"some stored {kind} entries were unreadable and skipped" : null;
            return (list.OrderBy(i => i.Start).ToList(), degraded);
        });

    private static bool TryNumber(JsonNode? node, out double value)
    {
        value = 0;
        return node is JsonValue v && v.TryGetValue(out value) && double.IsFinite(value);
    }

    private static ScreeningInput<T> Read<T>(
        IReadOnlyDictionary<string, ScreeningStoredKind> stored, string kind, Func<string, (T Value, string? Degraded)> parse)
    {
        if (!stored.TryGetValue(kind, out ScreeningStoredKind? row))
        {
            return ScreeningInput<T>.Missing("not stored");
        }

        if (row.State != ScreeningInputStates.Ready || row.Json is null)
        {
            return new ScreeningInput<T>(row.State, row.Reason ?? $"The {kind} analysis is not available.", default);
        }

        try
        {
            (T value, string? degraded) = parse(row.Json);
            return new ScreeningInput<T>(ScreeningInputStates.Ready, null, value, row.Degraded ?? degraded);
        }
        catch (JsonException)
        {
            return new ScreeningInput<T>(ScreeningInputStates.Unreadable, StoredRowShape.Code(kind), default);
        }
    }
}
