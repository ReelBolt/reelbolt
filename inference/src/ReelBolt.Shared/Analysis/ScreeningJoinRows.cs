using System.Globalization;
using System.Text.Json.Nodes;
using ReelBolt.Shared.IntegrationEvents;

namespace ReelBolt.Shared.Analysis;

internal static class ScreeningRows
{
    public const double FrameToleranceSec = 0.04;
    public const int LongestGapsPerShot = 2;
    public const string CountOnlyEventType = "beat";
    public const string CutEventType = "transition";

    private static readonly IReadOnlyList<string> LookKeys = ["brightness", "colour"];

    public static List<JsonObject> Render(ScreeningFilm film, double from, double to, ScreeningDetail detail)
    {
        List<ScreeningShot> all = film.Shots.Value!;
        Buckets buckets = Buckets.Of(film, all);
        List<int> selected = [];
        for (int i = 0; i < all.Count; i++)
        {
            if (all[i].End > from && all[i].Start < to) selected.Add(i);
        }

        List<JsonObject> rows = [Header(film, from, to, selected.Count, detail, buckets, CutSummary(film, buckets, selected))];
        for (int k = 0; k < selected.Count; k++)
        {
            int i = selected[k];
            if (k > 0 && selected[k - 1] == i - 1)
            {
                rows.Add(Boundary(film, all[i - 1], all[i], buckets.BoundaryCuts[i]));
            }

            rows.Add(Shot(film, all[i], buckets, i, detail));
        }

        return rows;
    }

    private static ScreeningCutSummary? CutSummary(ScreeningFilm film, Buckets buckets, List<int> selected)
    {
        if (!film.Cuts.Ready) return null;
        int usable = 0, risky = 0, ranges = 0;
        foreach (int i in selected)
        {
            usable += buckets.Cuts[i].Count(c => c.Grade == CutPointFormat.Usable);
            risky += buckets.Cuts[i].Count(c => c.Grade == CutPointFormat.Risky);
            ranges += buckets.NoCuts[i].Count;
        }

        return new ScreeningCutSummary(usable, risky, ranges);
    }

    public static JsonObject Header(
        ScreeningFilm film, double from, double to, int shotsShown, ScreeningDetail detail, Buckets? buckets = null, ScreeningCutSummary? cuts = null)
    {
        JsonObject filmFacts = new();
        if (film.Facts.DurationSec is { } duration) filmFacts["durationSec"] = R(duration);
        if (film.Facts.DurationFrom is { } source) filmFacts["durationFrom"] = source;
        if (film.Facts.Fps is { } fps) filmFacts["fps"] = fps;
        else filmFacts["fps"] = "unknown: no events analysis stored, so rows carry no frame numbers";
        if (film.Facts.FrameCount is { } frames) filmFacts["frames"] = frames;
        filmFacts["times"] = film.ShotsSource is { } source2 && source2.StartsWith("transitions", StringComparison.Ordinal)
            ? "frame exact: shot edges checked frame by frame"
            : "approximate: shot edges are from the shots detector, not frame checked";

        JsonObject header = new() { ["row"] = "header", ["film"] = filmFacts };
        if (double.IsFinite(from) || double.IsFinite(to))
        {
            JsonObject window = new();
            if (double.IsFinite(from)) window["fromSec"] = R(from);
            if (double.IsFinite(to)) window["toSec"] = R(to);
            window["shotsShown"] = shotsShown;
            header["window"] = window;
        }

        if (film.Shots.Ready)
        {
            header["shots"] = film.Shots.Value!.Count;
            if (film.SkippedShots > 0) header["skippedShots"] = film.SkippedShots;
        }

        if (film.ShotsSource is { } shotsSource) header["shotsFrom"] = shotsSource;
        header["inputs"] = InputStates(film);
        if (film.Words.Ready)
        {
            header["speech"] = detail.SpeechInline ? "words" : "first and last words per line; read the transcript for the rest";
            int estimated = film.Words.Value!.Count(w => w.Estimated);
            JsonObject counts = new() { ["words"] = film.Words.Value!.Count };
            if (estimated > 0) counts["estimatedWords"] = estimated;
            header["counts"] = counts;
            header["speakers"] = SpeakersWords(film);
        }

        if (film.Cuts.Ready && cuts is not null)
        {
            header["cutpoints"] = new JsonObject
            {
                ["hiddenUsable"] = cuts.HiddenUsable,
                ["hiddenRisky"] = cuts.HiddenRisky,
                ["noCutRanges"] = cuts.NoCutRanges
            };
        }

        if (film.Audio.Ready) header["audio"] = ScreeningExtraRows.AudioLine(film.Audio.Value!);
        if (film.Texts.Ready) header["text"] = new JsonObject { ["lines"] = film.Texts.Value!.Lines.Count, ["unreadable"] = film.Texts.Value!.Unreadable };

        if (buckets is not null && buckets.Outside.Count > 0)
        {
            JsonObject outside = new();
            foreach ((string name, int count) in buckets.Outside) outside[name] = count;
            header["outsideShots"] = outside;
        }

        if (detail.Trimmed.Length > 0)
        {
            JsonArray trimmed = [];
            foreach (string name in detail.Trimmed) trimmed.Add(name);
            header["trimmed"] = trimmed;
        }

        header["legend"] = "s shot, w word, g silence: 1-based ids as the other kinds count them; c cut candidate, e event id as stored; "
            + "vis vision model, px pixels, asr speech recognition, aud audio measurement (silence; bed: what plays under the shot; lm: landmarks), file the file's own track; "
            + "txt on-screen text [from, to, role, text]; cp on a shot: clean cut candidates 'id time grade score window reasons', on a cut row: the candidate at that boundary "
            + "'id grade score window reasons', hidden usable and risky ones are counted in the header; nc no-cut ranges 'from-to reason'; "
            + "t seconds to 10 ms, f frames; motion: classes by share, then mean; speech lines: word ids, times, [speaker] when it changes, text; "
            + "a missing field means its input is ready and found nothing there; shotsFrom names the list the s ids count";
        return header;
    }

    private static string SpeakersWords(ScreeningFilm film)
    {
        if (film.SpeakerLabelsProvided is null) return "not recorded: the transcript was stored before speaker labels were kept";
        if (film.SpeakerLabelsProvided == false) return "labels not provided: the recogniser gave no speaker for any word";
        int count = film.Words.Value!.Select(w => w.Speaker).Where(s => s is not null).Distinct(StringComparer.Ordinal).Count();
        return count == 1 ? "1 speaker" : $"{count} speakers";
    }

    private static JsonObject InputStates(ScreeningFilm film)
    {
        JsonArray ready = [];
        JsonObject notMeasured = new(), failed = new(), incomplete = new(), unreadable = new();
        void Put(string name, string state, string? reason, string? degraded)
        {
            if (state == ScreeningInputStates.Ready)
            {
                ready.Add(name);
                if (degraded is not null) incomplete[name] = degraded;
            }
            else if (state == ScreeningInputStates.Failed) failed[name] = reason;
            else if (state == ScreeningInputStates.Unreadable) unreadable[name] = reason;
            else notMeasured[name] = reason;
        }

        Put(ScreeningInputNames.Shots, film.Shots.State, film.Shots.Reason, film.Shots.Degraded);
        Put(ScreeningInputNames.ShotCaptions, film.Captions.State, film.Captions.Reason, film.Captions.Degraded);
        Put(ScreeningInputNames.ShotLook, film.Looks.State, film.Looks.Reason, film.Looks.Degraded);
        Put(ScreeningInputNames.Transcript, film.Words.State, film.Words.Reason, film.Words.Degraded);
        Put(ScreeningInputNames.Gaps, film.Gaps.State, film.Gaps.Reason, film.Gaps.Degraded);
        Put(ScreeningInputNames.Silence, film.Silence.State, film.Silence.Reason, film.Silence.Degraded);
        Put(ScreeningInputNames.Motion, film.Motion.State, film.Motion.Reason, film.Motion.Degraded);
        Put(ScreeningInputNames.Events, film.Events.State, film.Events.Reason, film.Events.Degraded);
        Put(ScreeningInputNames.Beats, film.Beats.State, film.Beats.Reason, film.Beats.Degraded);
        Put(ScreeningInputNames.SubtitleTrack, film.Subtitles.State, film.Subtitles.Reason, film.Subtitles.Degraded);
        foreach (string name in ScreeningInputNames.Extra)
        {
            ScreeningExtraInput extra = film.Extras[name];
            Put(name, extra.State, extra.Reason, null);
        }

        Put(ScreeningInputNames.Cutpoints, film.Cuts.State, film.Cuts.Reason, film.Cuts.Degraded);
        Put(ScreeningInputNames.Audio, film.Audio.State, film.Audio.Reason, film.Audio.Degraded);
        Put(ScreeningInputNames.Text, film.Texts.State, film.Texts.Reason, film.Texts.Degraded);

        JsonObject inputs = new() { ["ready"] = ready };
        if (incomplete.Count > 0) inputs["incomplete"] = incomplete;
        if (notMeasured.Count > 0) inputs["notMeasured"] = notMeasured;
        if (failed.Count > 0) inputs["failed"] = failed;
        if (unreadable.Count > 0) inputs["unreadable"] = unreadable;
        return inputs;
    }

    private static JsonObject Shot(ScreeningFilm film, ScreeningShot shot, Buckets buckets, int index, ScreeningDetail detail)
    {
        double? fps = film.Facts.Fps;
        JsonObject row = new() { ["shot"] = shot.Id, ["t"] = Pair(shot.Start, shot.End) };
        if (fps is { } rate) row["f"] = new JsonArray(Frame(shot.Start, rate), Frame(shot.End, rate));

        if (film.Captions.Ready)
        {
            row["vis"] = Caption(film.Captions.Value!, shot, detail);
        }

        JsonObject px = new();
        if (film.Looks.Ready && detail.Look) Look(film.Looks.Value!, shot, px);
        if (film.Motion.Ready && MotionWords(film.Motion.Value!, shot) is { } motion) px["motion"] = motion;
        if (film.Events.Ready) Events(buckets.Events[index], shot, px, fps, detail);
        if (px.Count > 0) row["px"] = px;

        JsonObject asr = new();
        if (film.Words.Ready && buckets.Words[index].Count > 0) asr["speech"] = Speech(buckets.Words[index], detail.SpeechInline);
        if (film.Gaps.Ready && LongestGaps(buckets.Gaps[index]) is { Count: > 0 } gaps) asr["gaps"] = gaps;
        if (asr.Count > 0) row["asr"] = asr;

        JsonObject aud = new();
        if (film.Silence.Ready && SilenceIn(film.Silence.Value!, shot) is { Count: > 0 } silence) aud["silence"] = silence;
        if (film.Audio.Ready) Audio(buckets, index, shot, aud, detail);
        if (aud.Count > 0) row["aud"] = aud;

        if (film.Cuts.Ready) CutLists(buckets, index, row, detail);
        if (film.Texts.Ready && buckets.Texts[index].Count > 0)
        {
            JsonArray lines = [];
            foreach (ScreeningTextLine line in buckets.Texts[index]) lines.Add(ScreeningExtraRows.TextLine(line));
            row["txt"] = lines;
        }

        if (film.Subtitles.Ready && buckets.Subtitles[index].Count > 0)
        {
            JsonArray lines = [];
            foreach (ScreeningTimed line in buckets.Subtitles[index])
            {
                lines.Add(new JsonObject { ["t"] = Pair(line.Start, line.End), ["text"] = line.Fields["text"]?.GetValue<string>() ?? string.Empty });
            }

            row["file"] = new JsonObject { ["subtitles"] = lines };
        }

        foreach ((string name, ScreeningExtraInput extra) in film.Extras)
        {
            if (extra.State == ScreeningInputStates.Ready && extra.ForShot?.Invoke(shot.Start, shot.End) is { } node)
            {
                row[name] = node;
            }
        }

        return row;
    }

    private static void Audio(Buckets buckets, int index, ScreeningShot shot, JsonObject aud, ScreeningDetail detail)
    {
        if (buckets.Beds[index].Count > 0)
        {
            JsonArray bed = [];
            foreach (AudioTimelineSpan span in buckets.Beds[index]) bed.Add(ScreeningExtraRows.Bed(span, shot));
            aud["bed"] = bed;
        }

        if (detail.Landmarks && buckets.Landmarks[index].Count > 0)
        {
            JsonArray landmarks = [];
            foreach (AudioTimelineEvent e in buckets.Landmarks[index]) landmarks.Add(ScreeningExtraRows.Landmark(e));
            aud["lm"] = landmarks;
        }
    }

    private static void CutLists(Buckets buckets, int index, JsonObject row, ScreeningDetail detail)
    {
        JsonArray clean = [];
        foreach (CutPointCandidate c in buckets.Cuts[index].Where(c => c.Grade == CutPointFormat.Clean)) clean.Add(ScreeningExtraRows.Candidate(c, true));
        if (clean.Count > 0) row["cp"] = clean;
        if (detail.NoCut && buckets.NoCuts[index].Count > 0)
        {
            JsonArray ranges = [];
            foreach ((double start, double end, string reason) in buckets.NoCuts[index]) ranges.Add(ScreeningExtraRows.Range(start, end, reason));
            row["nc"] = ranges;
        }
    }

    private static JsonObject Caption(IReadOnlyList<ScreeningTimed> captions, ScreeningShot shot, ScreeningDetail detail)
    {
        ScreeningTimed? best = Best(captions, shot);
        if (best is null) return new JsonObject { ["caption"] = "none" };
        JsonObject vis = Carried(best.Fields, detail.Subjects ? null : ["subjects"]);
        if (!Within(best, shot)) vis["range"] = Pair(best.Start, best.End);
        return vis;
    }

    private static void Look(IReadOnlyList<ScreeningTimed> looks, ScreeningShot shot, JsonObject px)
    {
        ScreeningTimed? best = Best(looks, shot);
        if (best is null)
        {
            px["look"] = "none";
            return;
        }

        List<string> parts = [];
        foreach (string key in LookKeys)
        {
            if (best.Fields[key] is JsonValue v && v.TryGetValue(out string? text) && !string.IsNullOrWhiteSpace(text)) parts.Add(text);
        }

        if (parts.Count > 0) px["look"] = string.Join(", ", parts);
        foreach ((string key, JsonNode? value) in Carried(best.Fields, LookKeys)) px[key] = value?.DeepClone();
        if (!Within(best, shot)) px["lookRange"] = Pair(best.Start, best.End);
    }

    private static JsonObject Carried(JsonObject fields, IReadOnlyList<string>? skip)
    {
        JsonObject result = new();
        foreach ((string key, JsonNode? value) in fields)
        {
            if (key is "startSec" or "endSec" || (skip is not null && skip.Contains(key))) continue;
            bool empty = value is null
                || (value is JsonValue v && v.TryGetValue(out string? text) && string.IsNullOrWhiteSpace(text))
                || (value is JsonArray { Count: 0 });
            if (!empty) result[key] = value!.DeepClone();
        }

        return result;
    }

    private static bool Within(ScreeningTimed item, ScreeningShot shot) =>
        Math.Abs(item.Start - shot.Start) <= FrameToleranceSec && Math.Abs(item.End - shot.End) <= FrameToleranceSec;

    private static ScreeningTimed? Best(IReadOnlyList<ScreeningTimed> items, ScreeningShot shot)
    {
        ScreeningTimed? best = null;
        double bestOverlap = 0;
        foreach (ScreeningTimed item in items)
        {
            double overlap = Math.Min(item.End, shot.End) - Math.Max(item.Start, shot.Start);
            if (overlap > bestOverlap)
            {
                bestOverlap = overlap;
                best = item;
            }
        }

        return best is not null && bestOverlap / (shot.End - shot.Start) >= ScreeningJoin.MinimumCoverage ? best : null;
    }

    private static string? MotionWords(IReadOnlyList<AnalysisMotionWindow> windows, ScreeningShot shot)
    {
        Dictionary<string, double> byClass = new(StringComparer.Ordinal);
        double total = 0, weighted = 0;
        foreach (AnalysisMotionWindow w in windows)
        {
            double overlap = Math.Min(w.EndSec, shot.End) - Math.Max(w.StartSec, shot.Start);
            if (overlap <= 0) continue;
            string name = string.IsNullOrWhiteSpace(w.MotionClass) ? "unclassified" : w.MotionClass;
            byClass[name] = byClass.GetValueOrDefault(name) + overlap;
            total += overlap;
            weighted += overlap * w.Mean;
        }

        if (total <= 0) return null;
        List<KeyValuePair<string, double>> ordered = [.. byClass.OrderByDescending(p => p.Value).ThenBy(p => p.Key, StringComparer.Ordinal)];
        string classes = ordered.Count == 1
            ? ordered[0].Key
            : string.Join(" ", ordered.Select(p => $"{p.Key} {(int)Math.Round(100 * p.Value / total)}%"));
        return $"{classes} {(weighted / total).ToString("0.0", CultureInfo.InvariantCulture)}";
    }

    private static void Events(List<(int Position, AnalysisEvent Event)> events, ScreeningShot shot, JsonObject px, double? fps, ScreeningDetail detail)
    {
        if (events.Count == 0) return;
        List<(int Position, AnalysisEvent Event)> strong = [.. events.Where(e =>
            e.Event.Strength >= ScreeningJoin.StrongEventStrength
            && !string.Equals(e.Event.Type, CountOnlyEventType, StringComparison.Ordinal)
            && !RestatesCut(e.Event, shot))];
        List<(int Position, AnalysisEvent Event)> listed = [.. strong
            .OrderByDescending(e => e.Event.Strength).ThenBy(e => e.Event.TimeSec)
            .Take(ScreeningJoin.MaxStrongEventsPerShot)
            .OrderBy(e => e.Event.TimeSec)];
        if (listed.Count > 0)
        {
            JsonArray array = [];
            foreach ((int position, AnalysisEvent e) in listed) array.Add(EventWords(e, position, fps));
            px["events"] = array;
        }

        Dictionary<string, int> rest = new(StringComparer.Ordinal);
        foreach ((int position, AnalysisEvent e) in events)
        {
            if (listed.Any(l => l.Position == position)) continue;
            rest[e.Type] = rest.GetValueOrDefault(e.Type) + 1;
        }

        if (rest.Count > 0 && detail.OtherEvents)
        {
            JsonObject others = new();
            foreach ((string type, int count) in rest.OrderByDescending(p => p.Value).ThenBy(p => p.Key, StringComparer.Ordinal)) others[type] = count;
            px["otherEvents"] = others;
        }
    }

    private static bool RestatesCut(AnalysisEvent e, ScreeningShot shot) =>
        string.Equals(e.Type, CutEventType, StringComparison.Ordinal)
        && e.EndFrame is null
        && Math.Abs(e.TimeSec - shot.Start) <= FrameToleranceSec;

    private static string EventWords(AnalysisEvent e, int position, double? fps)
    {
        string id = string.IsNullOrWhiteSpace(e.Id) ? $"e{position}" : e.Id;
        string time = R(e.TimeSec).ToString(CultureInfo.InvariantCulture);
        if (e.EndFrame is { } endFrame && fps is { } rate && endFrame > e.Frame)
        {
            time += "-" + R(endFrame / rate).ToString(CultureInfo.InvariantCulture);
        }

        List<string> parts = [id, e.Type, time];
        if (!string.IsNullOrWhiteSpace(e.Direction)) parts.Add(e.Direction);
        if (!string.IsNullOrWhiteSpace(e.Speed)) parts.Add(e.Speed);
        return string.Join(' ', parts);
    }

    private static JsonArray Speech(List<ScreeningWord> words, bool inline)
    {
        JsonArray lines = [];
        string? previous = null;
        foreach (List<ScreeningWord> line in Group(words))
        {
            ScreeningWord first = line[0], last = line[^1];
            string ids = line.Count == 1 ? first.Id : $"{first.Id}-{last.Id}";
            string times = $"{R(first.Start).ToString(CultureInfo.InvariantCulture)}-{R(last.End).ToString(CultureInfo.InvariantCulture)}";
            string text = inline || line.Count <= 2 * ScreeningJoin.CompactEdgeWords
                ? string.Join(' ', line.Select(w => w.Text))
                : string.Join(' ', line.Take(ScreeningJoin.CompactEdgeWords).Select(w => w.Text)) + " ... "
                    + string.Join(' ', line.Skip(line.Count - ScreeningJoin.CompactEdgeWords).Select(w => w.Text));
            string? speaker = first.Speaker;
            string label = speaker is not null && !string.Equals(speaker, previous, StringComparison.Ordinal) ? $"[{speaker}] " : string.Empty;
            previous = speaker ?? previous;
            lines.Add($"{ids} {times} {label}{text}");
        }

        return lines;
    }

    internal static List<List<ScreeningWord>> Group(IReadOnlyList<ScreeningWord> words)
    {
        List<List<ScreeningWord>> lines = [];
        List<ScreeningWord> current = [];
        foreach (ScreeningWord word in words)
        {
            if (current.Count > 0 && (word.Start - current[^1].End > ScreeningJoin.SpeechPauseSec || !string.Equals(word.Speaker, current[^1].Speaker, StringComparison.Ordinal)))
            {
                lines.Add(current);
                current = [];
            }

            current.Add(word);
            if (current.Count >= ScreeningJoin.MaxWordsPerLine || EndsSentence(word.Text))
            {
                lines.Add(current);
                current = [];
            }
        }

        if (current.Count > 0) lines.Add(current);
        return lines;
    }

    private static bool EndsSentence(string text) => text.EndsWith('.') || text.EndsWith('!') || text.EndsWith('?');

    private static JsonArray LongestGaps(List<ScreeningGap> gaps)
    {
        JsonArray array = [];
        foreach (ScreeningGap g in gaps
            .Where(g => g.Duration >= ScreeningJoin.LongGapSec)
            .OrderByDescending(g => g.Duration).ThenBy(g => g.Start)
            .Take(LongestGapsPerShot)
            .OrderBy(g => g.Start))
        {
            array.Add(Pair(g.Start, g.End));
        }

        return array;
    }

    private static JsonArray SilenceIn(IReadOnlyList<ScreeningGap> silences, ScreeningShot shot)
    {
        JsonArray array = [];
        for (int i = 0; i < silences.Count; i++)
        {
            double start = Math.Max(silences[i].Start, shot.Start), end = Math.Min(silences[i].End, shot.End);
            if (end > start) array.Add($"g{i + 1} {R(start).ToString(CultureInfo.InvariantCulture)}-{R(end).ToString(CultureInfo.InvariantCulture)}");
        }

        return array;
    }

    private static JsonObject Boundary(ScreeningFilm film, ScreeningShot before, ScreeningShot after, CutPointCandidate? atBoundary)
    {
        double t = after.Start;
        JsonObject row = new() { ["cut"] = $"{before.Id}|{after.Id}", ["t"] = R(t) };
        if (film.Facts.Fps is { } fps) row["f"] = Frame(t, fps);
        if (after.Start - before.End > 1e-6) row["uncovered"] = Pair(before.End, after.Start);

        if (film.Words.Ready)
        {
            ScreeningWord? across = film.Words.Value!.FirstOrDefault(w => w.Start < t && w.End > t);
            if (across is not null)
            {
                row["speechAcross"] = $"{across.Id} {R(across.Start).ToString(CultureInfo.InvariantCulture)}-{R(across.End).ToString(CultureInfo.InvariantCulture)} {across.Text}";
            }
        }

        if (film.Gaps.Ready && film.Gaps.Value!.FirstOrDefault(g => g.Start <= t && g.End >= t && g.Duration >= ScreeningJoin.LongGapSec) is { } gap)
        {
            row["gap"] = Pair(gap.Start, gap.End);
        }

        if (film.Silence.Ready)
        {
            List<ScreeningGap> silences = film.Silence.Value!;
            int at = silences.FindIndex(s => s.Start <= t && s.End >= t);
            if (at >= 0) row["silence"] = $"g{at + 1} {R(silences[at].Start).ToString(CultureInfo.InvariantCulture)}-{R(silences[at].End).ToString(CultureInfo.InvariantCulture)}";
        }

        if (film.Beats.Ready)
        {
            List<double> beats = film.Beats.Value!;
            int nearest = -1;
            for (int i = 0; i < beats.Count; i++)
            {
                if (Math.Abs(beats[i] - t) <= ScreeningJoin.BeatBoundarySec && (nearest < 0 || Math.Abs(beats[i] - t) < Math.Abs(beats[nearest] - t))) nearest = i;
            }

            if (nearest >= 0)
            {
                row["beat"] = new JsonObject { ["n"] = nearest + 1, ["offsetMs"] = (int)Math.Round((beats[nearest] - t) * 1000) };
            }
        }

        if (film.Subtitles.Ready && film.Subtitles.Value!.FirstOrDefault(l => l.Start < t && l.End > t) is { } line)
        {
            row["subtitle"] = Pair(line.Start, line.End);
        }

        foreach ((string name, ScreeningExtraInput extra) in film.Extras)
        {
            if (name != ScreeningInputNames.Transitions) continue;
            if (extra.State == ScreeningInputStates.Ready && extra.ForBoundary?.Invoke(t) is { } node) row["transition"] = node;
        }

        if (film.Cuts.Ready) row["cp"] = atBoundary is null ? "none" : ScreeningExtraRows.Candidate(atBoundary, false);
        return row;
    }

    internal static JsonArray Pair(double a, double b) => new(R(a), R(b));

    internal static double R(double value) => Math.Round(value, 2);

    private static int Frame(double seconds, double fps) => (int)Math.Round(seconds * fps);

    internal sealed class Buckets
    {
        public required List<List<ScreeningWord>> Words { get; init; }

        public required List<List<ScreeningGap>> Gaps { get; init; }

        public required List<List<(int Position, AnalysisEvent Event)>> Events { get; init; }

        public required List<List<ScreeningTimed>> Subtitles { get; init; }

        public required List<CutPointCandidate?> BoundaryCuts { get; init; }

        public required List<List<CutPointCandidate>> Cuts { get; init; }

        public required List<List<(double Start, double End, string Reason)>> NoCuts { get; init; }

        public required List<List<AudioTimelineSpan>> Beds { get; init; }

        public required List<List<AudioTimelineEvent>> Landmarks { get; init; }

        public required List<List<ScreeningTextLine>> Texts { get; init; }

        public required SortedDictionary<string, int> Outside { get; init; }

        public static Buckets Of(ScreeningFilm film, List<ScreeningShot> shots)
        {
            Buckets b = new()
            {
                Words = [.. shots.Select(_ => new List<ScreeningWord>())],
                Gaps = [.. shots.Select(_ => new List<ScreeningGap>())],
                Events = [.. shots.Select(_ => new List<(int, AnalysisEvent)>())],
                Subtitles = [.. shots.Select(_ => new List<ScreeningTimed>())],
                BoundaryCuts = [.. shots.Select(_ => (CutPointCandidate?)null)],
                Cuts = [.. shots.Select(_ => new List<CutPointCandidate>())],
                NoCuts = [.. shots.Select(_ => new List<(double, double, string)>())],
                Beds = [.. shots.Select(_ => new List<AudioTimelineSpan>())],
                Landmarks = [.. shots.Select(_ => new List<AudioTimelineEvent>())],
                Texts = [.. shots.Select(_ => new List<ScreeningTextLine>())],
                Outside = []
            };
            if (film.Words.Ready) Place(film.Words.Value!, w => w.Middle, shots, b.Words, "words", b.Outside);
            if (film.Gaps.Ready) Place(film.Gaps.Value!, g => (g.Start + g.End) / 2, shots, b.Gaps, "gaps", b.Outside);
            if (film.Subtitles.Ready) Place(film.Subtitles.Value!, l => (l.Start + l.End) / 2, shots, b.Subtitles, "subtitles", b.Outside);
            if (film.Events.Ready)
            {
                List<(int, AnalysisEvent)> numbered = [.. film.Events.Value!.Select((e, i) => (i + 1, e))];
                Place(numbered, e => e.Item2.TimeSec, shots, b.Events, "events", b.Outside);
            }

            if (film.Cuts.Ready) PlaceCuts(film.Cuts.Value!, shots, b);
            if (film.Audio.Ready)
            {
                foreach (AudioTimelineSpan span in film.Audio.Value!.Spans) Overlapping(shots, span.StartSec, span.EndSec, i => b.Beds[i].Add(span), "audioSpans", b.Outside);
                Place(film.Audio.Value!.Events, e => e.TimeSec, shots, b.Landmarks, "audioLandmarks", b.Outside);
            }

            if (film.Texts.Ready) Place(film.Texts.Value!.Lines, l => l.Start, shots, b.Texts, "text", b.Outside);
            return b;
        }

        private static void PlaceCuts(ScreeningCuts cuts, List<ScreeningShot> shots, Buckets b)
        {
            foreach (CutPointCandidate c in cuts.Candidates)
            {
                int boundary = c.Reasons.ShotBoundary == true ? BoundaryAt(shots, c.TimeSec) : -1;
                if (boundary > 0)
                {
                    if (b.BoundaryCuts[boundary] is not { } held || c.Score > held.Score) b.BoundaryCuts[boundary] = c;
                    continue;
                }

                int index = ShotIndexAt(shots, c.TimeSec);
                if (index >= 0) b.Cuts[index].Add(c);
                else b.Outside["cutCandidates"] = b.Outside.GetValueOrDefault("cutCandidates") + 1;
            }

            foreach (CutPointNoCut range in cuts.NoCut)
            {
                Overlapping(shots, range.StartSec, range.EndSec,
                    i => b.NoCuts[i].Add((Math.Max(range.StartSec, shots[i].Start), Math.Min(range.EndSec, shots[i].End), range.Reason)), "noCutRanges", b.Outside);
            }
        }

        private static int BoundaryAt(List<ScreeningShot> shots, double t)
        {
            int index = ShotIndexAt(shots, t);
            if (index > 0 && Math.Abs(shots[index].Start - t) <= FrameToleranceSec) return index;
            int next = index + 1;
            return index >= 0 && next < shots.Count && Math.Abs(shots[next].Start - t) <= FrameToleranceSec ? next : -1;
        }

        private static void Overlapping(List<ScreeningShot> shots, double start, double end, Action<int> add, string name, SortedDictionary<string, int> outside)
        {
            bool any = false;
            for (int i = 0; i < shots.Count; i++)
            {
                if (shots[i].Start >= end) break;
                if (shots[i].End <= start) continue;
                add(i);
                any = true;
            }

            if (!any) outside[name] = outside.GetValueOrDefault(name) + 1;
        }

        private static void Place<T>(
            IEnumerable<T> items, Func<T, double> at, List<ScreeningShot> shots, List<List<T>> target, string name, SortedDictionary<string, int> outside)
        {
            foreach (T item in items)
            {
                int index = ShotIndexAt(shots, at(item));
                if (index >= 0) target[index].Add(item);
                else outside[name] = outside.GetValueOrDefault(name) + 1;
            }
        }

        private static int ShotIndexAt(List<ScreeningShot> shots, double t)
        {
            int lo = 0, hi = shots.Count - 1, found = -1;
            while (lo <= hi)
            {
                int mid = (lo + hi) / 2;
                if (shots[mid].Start <= t)
                {
                    found = mid;
                    lo = mid + 1;
                }
                else hi = mid - 1;
            }

            return found >= 0 && t < shots[found].End ? found : -1;
        }
    }
}
