using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using ReelBolt.Shared.IntegrationEvents;

namespace ReelBolt.Shared.Analysis;

internal sealed record ScreeningCuts(IReadOnlyList<CutPointCandidate> Candidates, IReadOnlyList<CutPointNoCut> NoCut);

internal sealed record ScreeningAudio(
    IReadOnlyList<AudioTimelineSpan> Spans, IReadOnlyList<AudioTimelineEvent> Events, AudioTimelineTempo Tempo, string Evidence);

internal sealed record ScreeningTextLine(double Start, double End, string Role, string Text);

internal sealed record ScreeningTexts(IReadOnlyList<ScreeningTextLine> Lines, int Unreadable);

internal sealed record ScreeningCutSummary(int HiddenUsable, int HiddenRisky, int NoCutRanges);

internal static class ScreeningExtraReads
{
    public static ScreeningInput<ScreeningCuts> Cuts(IReadOnlyDictionary<string, ScreeningStoredKind> stored) =>
        Read<ScreeningCuts>(stored, ScreeningInputNames.Cutpoints, json =>
        {
            CutPointResult result = StoredRowShape.Cutpoints(json);
            List<CutPointCandidate> candidates = [.. result.Candidates.OrderBy(c => c.TimeSec)];
            List<CutPointNoCut> noCut = [.. result.NoCut.OrderBy(n => n.StartSec)];
            return (new ScreeningCuts(candidates, noCut), null);
        });

    public static ScreeningInput<ScreeningAudio> Audio(IReadOnlyDictionary<string, ScreeningStoredKind> stored) =>
        Read<ScreeningAudio>(stored, ScreeningInputNames.Audio, json =>
        {
            AudioTimelineResult result = StoredRowShape.Audio(json);
            if (!AudioTimelineReaderView.IsComplete(result)) throw new JsonException(StoredRowShape.Code(ScreeningInputNames.Audio));
            List<AudioTimelineSpan> spans = [.. result.Spans.Where(s => s.EndSec > s.StartSec).OrderBy(s => s.StartSec)];
            List<AudioTimelineEvent> events = [.. result.Events.OrderBy(e => e.TimeSec)];
            return (new ScreeningAudio(spans, events, result.Tempo, result.SpanEvidence), result.Truncated ? "the stored audio was cut short" : null);
        });

    public static ScreeningInput<ScreeningTexts> Texts(IReadOnlyDictionary<string, ScreeningStoredKind> stored) =>
        Read<ScreeningTexts>(stored, ScreeningInputNames.Text, json =>
        {
            AnalysisTextResult result = StoredRowShape.Text(json);
            List<ScreeningTextLine> lines = [];
            int unreadable = 0;
            bool skipped = false;
            foreach (AnalysisTextItem item in result.Items)
            {
                if (!double.IsFinite(item.StartSec) || !double.IsFinite(item.EndSec) || item.EndSec < item.StartSec)
                {
                    skipped = true;
                }
                else if (string.IsNullOrWhiteSpace(item.Text) || item.Role == OnScreenTextRoles.Unreadable)
                {
                    unreadable++;
                }
                else
                {
                    lines.Add(new ScreeningTextLine(item.StartSec, item.EndSec, item.Role ?? OnScreenTextRoles.Other, item.Text.Trim()));
                }
            }

            string? degraded = skipped ? "some stored text entries were unreadable and skipped" : null;
            return (new ScreeningTexts([.. lines.OrderBy(l => l.Start).ThenBy(l => l.End)], unreadable), degraded);
        });

    internal static ScreeningInput<T> Read<T>(
        IReadOnlyDictionary<string, ScreeningStoredKind> stored, string kind, Func<string, (T Value, string? Degraded)> parse)
    {
        if (!stored.TryGetValue(kind, out ScreeningStoredKind? row))
        {
            return ScreeningInput<T>.Missing(ScreeningGate.IsUnbuilt(kind) ? ScreeningJoin.NotBuiltReason : ScreeningJoin.NotStoredReason);
        }

        if (ScreeningGate.IsUnbuilt(kind) && row.State == ScreeningInputStates.NotMeasured && row.Json is null)
        {
            return ScreeningInput<T>.Missing(ScreeningJoin.NotBuiltReason);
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

internal static class ScreeningExtraRows
{
    private static string N(double value) => ScreeningRows.R(value).ToString(CultureInfo.InvariantCulture);

    public static string Candidate(CutPointCandidate c, bool withTime)
    {
        List<string> parts = [c.Id];
        if (withTime) parts.Add(N(c.TimeSec));
        parts.Add(c.Grade);
        parts.Add(c.Score.ToString("0.00", CultureInfo.InvariantCulture));
        if (c.WindowStartSec is { } from && c.WindowEndSec is { } to) parts.Add($"{N(from)}-{N(to)}");
        parts.Add(Reasons(c.Reasons));
        return string.Join(' ', parts);
    }

    public static string Reasons(CutPointReasons r)
    {
        List<string> parts = [];
        if (r.DipDb is not null) parts.Add("pause");
        if (r.GapMs is not null) parts.Add("gap");
        if (r.SilenceMs is not null) parts.Add("silence");
        if (r.SentenceEnd == true) parts.Add("sentEnd");
        else if (r.PhraseEnd == true) parts.Add("phraseEnd");
        if (r.ShotBoundary == true) parts.Add(string.IsNullOrWhiteSpace(r.TransitionType) ? "shot" : r.TransitionType);
        if (r.DownBeat == true) parts.Add("downbeat");
        else if (r.BeatOffsetMs is not null) parts.Add("beat");
        if (r.AfterMovement == true) parts.Add("afterMove");
        if (r.DuringMovement == true) parts.Add("inMove");
        if (r.SpeechStart == true) parts.Add("speechStart");
        if (r.SpeechEnd == true) parts.Add("speechEnd");
        if (r.InsideWord == true) parts.Add("inWord");
        if (r.CarryAudio == true) parts.Add("carryAudio");
        if (!string.IsNullOrWhiteSpace(r.Agreement) && r.Agreement != CutPointFormat.Agree) parts.Add(r.Agreement);
        return parts.Count == 0 ? "-" : string.Join(',', parts);
    }

    public static string Range(double start, double end, string reason) => $"{N(start)}-{N(end)} {reason}";

    public static string Bed(AudioTimelineSpan span, ScreeningShot shot)
    {
        double from = Math.Max(span.StartSec, shot.Start), to = Math.Min(span.EndSec, shot.End);
        bool whole = from - shot.Start <= ScreeningRows.FrameToleranceSec && shot.End - to <= ScreeningRows.FrameToleranceSec;
        return whole ? span.Label : $"{span.Label} {N(from)}-{N(to)}";
    }

    public static string Landmark(AudioTimelineEvent e) => $"{e.Type} {N(e.TimeSec)} {e.Strength}";

    public static string AudioLine(ScreeningAudio audio)
    {
        AudioTimelineTempo tempo = audio.Tempo;
        string line = tempo.Measured && tempo.Bpm is { } bpm
            ? $"tempo {Math.Round(bpm, 1).ToString(CultureInfo.InvariantCulture)} bpm{(string.IsNullOrWhiteSpace(tempo.Word) ? string.Empty : " " + tempo.Word)}, {(tempo.Steady ? "steady" : "not steady")}"
            : $"tempo not measured: {tempo.Reason ?? "no reason stored"}";
        return $"spans from {audio.Evidence}; {line}";
    }

    public static JsonArray TextLine(ScreeningTextLine line) => new(ScreeningRows.R(line.Start), ScreeningRows.R(line.End), line.Role, line.Text);
}
