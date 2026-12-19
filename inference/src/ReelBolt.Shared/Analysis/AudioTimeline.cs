using System.Text.Json;

namespace ReelBolt.Shared.Analysis;

/// <summary>One 100 ms loudness and texture sample of the <c>audio</c> kind: RMS in dBFS and the zero-crossing rate in 0..1.</summary>
public sealed record AudioTimelineBin(double Dbfs, double Zcr);

/// <summary>One second of the <c>audio</c> kind: the music pulse confidence (0 where the second is not music) and the zero-crossing rate.</summary>
public sealed record AudioTimelineSecond(double Pulse, double Zcr);

/// <summary>One merged stretch of the <c>audio</c> kind. <see cref="Label"/> is one of <c>music</c>, <c>speech-over-music</c>, <c>speech</c>, <c>quiet</c> or <c>other</c>.</summary>
public sealed record AudioTimelineSpan(string Label, double StartSec, double EndSec, double Confidence);

/// <summary>One landmark of the <c>audio</c> kind. <see cref="Type"/> is one of <c>section</c>, <c>rise</c>, <c>drop</c> or <c>hit</c>; <see cref="Strength"/> is the plain word.</summary>
public sealed record AudioTimelineEvent(string Type, double TimeSec, string Strength, double Confidence);

/// <summary>
/// The tempo of the <c>audio</c> kind. <see cref="Measured"/> false says plainly that no tempo could be made and
/// <see cref="Reason"/> why; otherwise <see cref="Bpm"/> and <see cref="Confidence"/> are the estimate and
/// <see cref="Steady"/> false is stated as <c>unsteady</c> in <see cref="Reason"/> rather than dropped.
/// </summary>
public sealed record AudioTimelineTempo(bool Measured, double? Bpm, double Confidence, bool Steady, string? Word, string? Reason);

/// <summary>
/// The stored <c>audio</c> result, in 100 ms loudness bins plus per-second, per-span and event detail.
/// Everything is in seconds from the start of the file and finite: the producer stores the floored, rounded values.
/// </summary>
public sealed record AudioTimelineResult(
    int Version,
    double DurationSec,
    double AnalysedSec,
    int BinMs,
    IReadOnlyList<double> BinDbfs,
    IReadOnlyList<AudioTimelineSecond> Seconds,
    IReadOnlyList<AudioTimelineSpan> Spans,
    IReadOnlyList<AudioTimelineEvent> Events,
    AudioTimelineTempo Tempo,
    bool Truncated,
    string SpanEvidence = "acoustic");

/// <summary>The measured inputs of the <c>audio</c> kind, in the order one pass over the decoded PCM produces them.</summary>
/// <param name="Bins">One per 100 ms: RMS dBFS (floored) and zero-crossing rate.</param>
/// <param name="CellPulse">One per second: the music pulse confidence, 0 where the second is not music.</param>
/// <param name="CellFlux">One per second: the mean broadband spectral flux (change activity) of that second.</param>
/// <param name="Peaks">The onset peaks (time seconds, strength 0..1) of the flux curve.</param>
/// <param name="DurationSec">The probed length of the file.</param>
/// <param name="AnalysedSec">The length the pass actually analysed.</param>
/// <param name="Truncated">True when the file ran longer than the pass's cap.</param>
/// <param name="QuietFloorDbfs">The silence floor in dBFS, from the beat detector's own silence constant.</param>
/// <param name="Tempo">The tempo estimate, or null for no measure at all.</param>
public sealed record AudioTimelineInput(
    IReadOnlyList<AudioTimelineBin> Bins,
    IReadOnlyList<double> CellPulse,
    IReadOnlyList<double> CellFlux,
    IReadOnlyList<(double TimeSec, double Strength)> Peaks,
    double DurationSec,
    double AnalysedSec,
    bool Truncated,
    double QuietFloorDbfs,
    AudioTimelineTempo? Tempo,
    AudioSpanInput? SpanInput = null);

/// <summary>
/// The pure heart of the <c>audio</c> kind: turns one pass of measured 100 ms bins, per-second pulse and flux, and onset
/// peaks into the stored result. Cloud and local read the same stored row through <see cref="AudioTimelineReaderView"/>, so
/// the labels, events and tempo here are the only place the words are decided.
/// </summary>
public static class AudioTimelineAnalysis
{
    /// <summary>The stored-shape version: bump it when the detector gives other spans or events for the same file, or the shape gains a field.</summary>
    public const int CurrentVersion = 2;

    public const double CurrentFloorForTests = -50.46;

    public const int BinMs = 100;

    /// <summary>Seconds of loudness bins one stored bin covers.</summary>
    public const double BinSec = 0.1;

    /// <summary>The reader's default loudness resolution: 5 points a second, the shape of the curve without its samples.</summary>
    public const int ReaderBinMs = 500;

    /// <summary>A sustained build is at least this many dB from trough to peak; smaller moves are texture, not a rise.</summary>
    public const double RiseMinDb = 6;

    /// <summary>The longest dip inside a rise, in dB: a build that never falls further than this keeps its shape.</summary>
    public const double RiseMaxDipDb = 4;

    /// <summary>How long, in seconds, the peak must hold (within 3 dB) for the rise to be a build and not a spike.</summary>
    public const int RiseHoldFrames = 5;

    /// <summary>How far back, in 1 s smoothed frames, a rise looks for the level it builds from.</summary>
    public const int RiseLookbackFrames = 30;

    /// <summary>The fewest 1 s frames a rise runs over: shorter is a transient, not a build.</summary>
    public const int RiseMinRunFrames = 3;

    /// <summary>A fall of at least this many dB between the second before and the second after is a drop.</summary>
    public const double DropMinDb = 6;

    /// <summary>A fall this deep, onto the silence floor, is a stop rather than a dynamic drop.</summary>
    public const double StopMinDb = 20;

    /// <summary>Two drops closer than this are one drop: the larger is kept.</summary>
    public const double DropMinSpacingSec = 2;

    /// <summary>The strength of an isolated onset to be a hit: at least twice the local median flux level.</summary>
    public const double HitMinStrength = 0.5;

    /// <summary>How isolated a hit must be: no other hit-strength onset within this many seconds either side.</summary>
    public const double HitIsolationSec = 1.0;

    /// <summary>The strength at which a hit is called strong rather than medium.</summary>
    public const double HitStrongStrength = 0.75;

    /// <summary>A level step of at least this many dB between neighbouring seconds starts a new loudness plateau.</summary>
    public const double SectionLevelDb = 6;

    /// <summary>The new plateau must hold within 3 dB for this many more seconds, or the step is a passage, not a section.</summary>
    public const int SectionHoldSeconds = 4;

    /// <summary>A second whose change activity is at least this multiple of the previous seconds' median is new material.</summary>
    public const double SectionFluxRatio = 2.5;

    /// <summary>
    /// The least change activity of one second to count as new material at all: the same floor the peak picker uses to call
    /// a flux value an onset rather than texture, so silence and steady levels (whose flux is 0) never read as novelty.
    /// </summary>
    public const double SectionFluxMin = 1.0;

    /// <summary>How long, in seconds, the new change activity must hold.</summary>
    public const int SectionFluxHoldSeconds = 3;

    /// <summary>The lookback, in seconds, of the median the flux novelty is measured against.</summary>
    public const int SectionFluxLookbackSeconds = 3;

    /// <summary>A section change this close to a rise or drop is the same event wearing two names and is kept once.</summary>
    public const double SectionEnergySpacingSec = 1.0;

    /// <summary>Two section changes closer than this are one: the stronger is kept.</summary>
    public const double SectionMinSpacingSec = 8;

    public static AudioTimelineResult Build(AudioTimelineInput input)
    {
        double floor = input.QuietFloorDbfs;
        int seconds = (int)Math.Floor(input.AnalysedSec + 1e-9);
        double[] level = LevelPerSecond(input.Bins, seconds);
        double[] zcr = ZcrPerSecond(input.Bins, seconds);
        double[] pulse = new double[seconds];
        for (int s = 0; s < seconds; s++)
            pulse[s] = s < input.CellPulse.Count ? Math.Clamp(input.CellPulse[s], 0.0, 1.0) : 0.0;

        AudioSpanAnalysis.Tracks tracks = input.SpanInput is null
            ? new(Enumerable.Range(0, seconds).Select(i => level[i] < floor ? "quiet" : "music").ToArray(), Enumerable.Repeat(AudioSpanAnalysis.LowConfidence, seconds).ToArray(), AudioSpanAnalysis.AcousticEvidence)
            : AudioSpanAnalysis.Analyse(input.SpanInput, seconds, floor, level);
        List<AudioTimelineSpan> spans = Spans(tracks, seconds);
        List<AudioTimelineEvent> energy = EnergyEvents(input.Bins, floor);
        List<AudioTimelineEvent> hits = HitEvents(input.Peaks);
        List<AudioTimelineEvent> sections = SectionEvents(level, input.CellFlux, energy, seconds);
        sections.AddRange(BedSectionEvents(spans, energy, sections));
        List<AudioTimelineEvent> events = [.. energy.Concat(hits).Concat(sections).OrderBy(e => e.TimeSec).ThenBy(e => e.Type, StringComparer.Ordinal)];

        List<AudioTimelineSecond> perSecond = [];
        for (int s = 0; s < seconds; s++)
            perSecond.Add(new(Round3(pulse[s]), Round3(zcr[s])));

        int binCount = input.Bins.Count;
        double[] dbfs = new double[binCount];
        for (int i = 0; i < binCount; i++)
            dbfs[i] = Round2(input.Bins[i].Dbfs);

        return new AudioTimelineResult(
            CurrentVersion,
            Round2(input.DurationSec),
            Round2(input.AnalysedSec),
            BinMs,
            dbfs,
            perSecond,
            spans,
            events,
            input.Tempo ?? new AudioTimelineTempo(false, null, 0, false, null, "No tempo could be measured: the audio carries no repeating onsets."),
            input.Truncated,
            tracks.Evidence);
    }

    /// <summary>Consecutive seconds with the same label merge into one span; the confidence is the mean of the seconds' own evidence.</summary>
    internal static List<AudioTimelineSpan> Spans(AudioSpanAnalysis.Tracks tracks, int seconds)
    {
        List<AudioTimelineSpan> spans = [];
        for (int s = 0; s < seconds;)
        {
            int end = s + 1;
            while (end < seconds && tracks.Labels[end] == tracks.Labels[s])
                end++;
            spans.Add(new(tracks.Labels[s], Round1(s), Round1(end), Round2(Math.Clamp(Mean(tracks.Confidence, s, end), 0.0, 1.0))));
            s = end;
        }

        return spans;
    }

    /// <summary>Rises (sustained builds) and drops (sudden falls and stops) on the 1 s smoothed loudness curve.</summary>
    internal static List<AudioTimelineEvent> EnergyEvents(IReadOnlyList<AudioTimelineBin> bins, double floor)
    {
        List<AudioTimelineEvent> events = [];
        double[] smooth = SmoothPerSecond(bins);
        if (smooth.Length < 3)
            return events;

        for (int j = 1; j + RiseHoldFrames < smooth.Length; j++)
        {
            if (smooth[j + RiseHoldFrames] < smooth[j] - 3)
                continue;

            int from = Math.Max(0, j - RiseLookbackFrames);
            int start = -1;
            for (int s = from; s < j; s++)
            {
                if (j - s < RiseMinRunFrames)
                    break;
                if (smooth[s] < floor)
                    continue;
                if (s > 0 && Math.Abs(smooth[s] - smooth[s - 1]) > RiseMaxDipDb)
                    continue;
                bool dipless = true;
                for (int i = s + 1; i <= j; i++)
                {
                    if (smooth[s] - smooth[i] > RiseMaxDipDb)
                    {
                        dipless = false;
                        break;
                    }
                }

                if (dipless)
                {
                    start = s;
                    break;
                }
            }

            if (start < 0)
                continue;

            double rise = smooth[j] - smooth[start];
            if (rise >= RiseMinDb)
                events.Add(new("rise", (double)j, RiseWord(rise), Confidence(rise, 18)));
        }

        events = KeepBestPerSpacing(events, DropMinSpacingSec);
        events.AddRange(DropEvents(smooth, floor));
        return KeepBestPerSpacing(events, DropMinSpacingSec);
    }

    private static List<AudioTimelineEvent> DropEvents(double[] smooth, double floor)
    {
        List<AudioTimelineEvent> drops = [];
        for (int t = 1; t + 1 < smooth.Length; t++)
        {
            double before = smooth[t - 1];
            double after = smooth[t];
            double fall = before - after;
            if (fall < DropMinDb)
                continue;

            string word = fall >= StopMinDb && after <= floor + 1e-9 ? "stop" : fall >= 20 ? "hard" : fall >= 12 ? "strong" : "gentle";
            drops.Add(new("drop", (double)t, word, Confidence(fall, 20)));
        }

        return drops;
    }

    /// <summary>Strong isolated onsets: the hits a person hears as a stab, a sting or a burst.</summary>
    internal static List<AudioTimelineEvent> HitEvents(IReadOnlyList<(double TimeSec, double Strength)> peaks)
    {
        List<(double Time, double Strength)> strong = [.. peaks
            .Where(p => p.Strength >= HitMinStrength)
            .Select(p => (Time: p.TimeSec, Strength: p.Strength))
            .OrderBy(p => p.Time)];
        List<AudioTimelineEvent> hits = [];
        for (int i = 0; i < strong.Count; i++)
        {
            bool isolated = true;
            for (int k = 0; k < strong.Count && isolated; k++)
            {
                if (k != i && Math.Abs(strong[k].Time - strong[i].Time) < HitIsolationSec)
                    isolated = false;
            }

            if (isolated)
                hits.Add(new("hit", Round2(strong[i].Time), strong[i].Strength >= HitStrongStrength ? "strong" : "medium", Round2(Math.Clamp(strong[i].Strength, 0.0, 1.0))));
        }

        return hits;
    }

    /// <summary>
    /// Section changes: a loudness plateau that steps and holds, or a step in change activity (new material).
    /// Steps a rise or drop already names are not reported twice.
    /// </summary>
    internal static List<AudioTimelineEvent> SectionEvents(double[] level, IReadOnlyList<double> cellFlux, List<AudioTimelineEvent> energy, int seconds)
    {
        List<(double Time, string Strength, double Confidence)> levelCandidates = [];
        for (int s = 1; s < seconds; s++)
        {
            double step = level[s] - level[s - 1];
            if (Math.Abs(step) >= SectionLevelDb && s + SectionHoldSeconds < seconds)
            {
                bool holds = true;
                for (int h = s; h < s + SectionHoldSeconds; h++)
                {
                    if (Math.Abs(level[h] - level[s]) > 3)
                    {
                        holds = false;
                        break;
                    }
                }

                if (holds)
                    levelCandidates.Add((s, Math.Abs(step) >= 8 ? "strong" : "gentle", Confidence(Math.Abs(step), 12)));
            }
        }

        List<(double Time, string Strength, double Confidence)> candidates = [.. levelCandidates];
        for (int s = SectionFluxLookbackSeconds; s + SectionFluxHoldSeconds < seconds; s++)
        {
            if (levelCandidates.Exists(c => Math.Abs(c.Time - s) <= 1))
                continue;
            double median = Median(SelectFlux(cellFlux, s - SectionFluxLookbackSeconds, s));
            double now = FluxAt(cellFlux, s);
            if (now >= SectionFluxMin && now >= SectionFluxRatio * median && FluxAt(cellFlux, s + 1) >= 1.5 * median)
                candidates.Add((s, now / Math.Max(median, 1e-9) >= 4 ? "strong" : "gentle", Confidence(now / Math.Max(median, 1e-9), 5)));
        }

        List<AudioTimelineEvent> sections = [];
        foreach ((double time, string strength, double confidence) in candidates
            .OrderBy(c => c.Time)
            .GroupBy(c => (int)Math.Round(c.Time / SectionMinSpacingSec))
            .Select(g => g.OrderByDescending(c => c.Confidence).First()))
        {
            bool nearEnergy = energy.Exists(e => Math.Abs(e.TimeSec - time) < SectionEnergySpacingSec);
            if (!nearEnergy)
                sections.Add(new("section", time, strength, Round2(Math.Clamp(confidence, 0.3, 1.0))));
        }

        return sections;
    }

    /// <summary>A bed that fills out or drops away for good: the boundary between two spans of at least 4 s where music presence flips.</summary>
    internal static List<AudioTimelineEvent> BedSectionEvents(IReadOnlyList<AudioTimelineSpan> spans, List<AudioTimelineEvent> energy, List<AudioTimelineEvent> sections)
    {
        List<AudioTimelineEvent> found = [];
        for (int i = 1; i < spans.Count; i++)
        {
            AudioTimelineSpan before = spans[i - 1];
            AudioTimelineSpan after = spans[i];
            bool bedBefore = before.Label is "music" or "speech-over-music";
            bool bedAfter = after.Label is "music" or "speech-over-music";
            bool longEnough = before.EndSec - before.StartSec >= 4 && after.EndSec - after.StartSec >= 4;
            bool clear = energy.All(e => Math.Abs(e.TimeSec - after.StartSec) >= SectionEnergySpacingSec)
                && sections.Concat(found).All(e => Math.Abs(e.TimeSec - after.StartSec) >= SectionMinSpacingSec);
            if (bedBefore != bedAfter && longEnough && clear)
                found.Add(new("section", after.StartSec, bedAfter ? "strong" : "gentle", Round2(Math.Min(before.Confidence, after.Confidence))));
        }

        return found;
    }

    /// <summary>The loudness of each 1 s second, power-averaged from its 100 ms bins.</summary>
    internal static double[] LevelPerSecond(IReadOnlyList<AudioTimelineBin> bins, int seconds)
    {
        double[] level = new double[seconds];
        for (int s = 0; s < seconds; s++)
        {
            double power = 0;
            int count = 0;
            for (int i = s * 10; i < Math.Min(bins.Count, (s + 1) * 10); i++)
            {
                power += Math.Pow(10, bins[i].Dbfs / 10.0);
                count++;
            }

            level[s] = count > 0 ? 10 * Math.Log10(power / count) : -96.0;
        }

        return level;
    }

    /// <summary>The zero-crossing rate of each 1 s second, averaged from its 100 ms bins.</summary>
    internal static double[] ZcrPerSecond(IReadOnlyList<AudioTimelineBin> bins, int seconds)
    {
        double[] zcr = new double[seconds];
        for (int s = 0; s < seconds; s++)
        {
            double sum = 0;
            int count = 0;
            for (int i = s * 10; i < Math.Min(bins.Count, (s + 1) * 10); i++)
            {
                sum += bins[i].Zcr;
                count++;
            }

            zcr[s] = count > 0 ? sum / count : 0.0;
        }

        return zcr;
    }

    /// <summary>The onset count of each 1 s second.</summary>
    internal static int[] OnsetsPerSecond(IReadOnlyList<(double TimeSec, double Strength)> peaks, int seconds)
    {
        int[] onsets = new int[seconds];
        foreach ((double timeSec, _) in peaks)
        {
            int s = (int)Math.Floor(timeSec + 1e-9);
            if (s >= 0 && s < seconds)
                onsets[s]++;
        }

        return onsets;
    }

    /// <summary>The loudness curve smoothed to 1 s, power-averaged.</summary>
    internal static double[] SmoothPerSecond(IReadOnlyList<AudioTimelineBin> bins)
    {
        int seconds = (int)Math.Floor(bins.Count / 10.0 + 1e-9);
        double[] smooth = new double[seconds];
        for (int s = 0; s < seconds; s++)
        {
            double power = 0;
            int count = 0;
            for (int i = s * 10; i < Math.Min(bins.Count, (s + 1) * 10); i++)
            {
                power += Math.Pow(10, bins[i].Dbfs / 10.0);
                count++;
            }

            smooth[s] = count > 0 ? 10 * Math.Log10(power / count) : -96.0;
        }

        return smooth;
    }

    private static string RiseWord(double db) => db >= 18 ? "very strong" : db >= 12 ? "strong" : "gentle";

    private static double Confidence(double magnitude, double fullAt) => Math.Clamp(magnitude / fullAt, 0.3, 1.0);

    /// <summary>Within the min spacing the largest event wins; the rest are the same event twice.</summary>
    private static List<AudioTimelineEvent> KeepBestPerSpacing(List<AudioTimelineEvent> events, double spacingSec)
    {
        List<AudioTimelineEvent> kept = [];
        foreach (AudioTimelineEvent candidate in events.OrderBy(e => e.TimeSec).ThenBy(e => e.Type, StringComparer.Ordinal))
        {
            int i = kept.FindIndex(e => Math.Abs(e.TimeSec - candidate.TimeSec) < spacingSec);
            if (i < 0)
            {
                kept.Add(candidate);
                continue;
            }

            if (candidate.Confidence > kept[i].Confidence)
                kept[i] = candidate;
        }

        return [.. kept.OrderBy(e => e.TimeSec).ThenBy(e => e.Type, StringComparer.Ordinal)];
    }

    private static double Mean(double[] values, int from, int to)
    {
        double sum = 0;
        for (int i = from; i < to; i++)
            sum += values[i];
        return to > from ? sum / (to - from) : 0;
    }

    private static double[] SelectFlux(IReadOnlyList<double> cellFlux, int from, int to)
    {
        int count = Math.Max(0, to - from);
        double[] slice = new double[count];
        for (int i = 0; i < count; i++)
            slice[i] = FluxAt(cellFlux, from + i);
        return slice;
    }

    private static double FluxAt(IReadOnlyList<double> cellFlux, int index) =>
        index >= 0 && index < cellFlux.Count ? cellFlux[index] : 0;

    private static double Median(double[] values)
    {
        if (values.Length == 0)
            return 0;
        Array.Sort(values);
        return values.Length % 2 == 1 ? values[values.Length / 2] : (values[values.Length / 2 - 1] + values[values.Length / 2]) / 2;
    }

    private static double Round1(double value) => Math.Round(value, 1, MidpointRounding.AwayFromZero);

    private static double Round2(double value) => Math.Round(value, 2, MidpointRounding.AwayFromZero);

    private static double Round3(double value) => Math.Round(value, 3, MidpointRounding.AwayFromZero);
}

/// <summary>
/// The one render of a stored <c>audio</c> row into reader items: the cloud and local readers both call this, so the same
/// stored row and the same window answer the same JSON on both.
/// </summary>
public static class AudioTimelineReaderView
{
    private static readonly System.Text.Json.JsonSerializerOptions Json = new(System.Text.Json.JsonSerializerDefaults.Web);

    public static System.Text.Json.JsonSerializerOptions Options => Json;

    /// <summary>The stored row as the result, or null when the JSON is not the shape.</summary>
    public static AudioTimelineResult? Parse(string json)
    {
        try
        {
            return StoredRowShape.Audio(json);
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    public const string TruncatedCode = "audio_result_truncated";
    public const string OutdatedCode = "audio_result_outdated";
    public const string IncompleteCode = "audio_result_incomplete";

    public static string? DegradedCode(AudioTimelineResult result, bool outdatedByState) =>
        result.Truncated ? TruncatedCode
        : !IsCurrent(result) || outdatedByState ? OutdatedCode
        : !IsComplete(result) ? IncompleteCode
        : null;

    /// <summary>True when the row was made by the current version of the analysis.</summary>
    public static bool IsCurrent(AudioTimelineResult result) => result.Version == AudioTimelineAnalysis.CurrentVersion;

    /// <summary>True when every stored number is finite; a row with one that is not is degraded, never served whole.</summary>
    public static bool IsComplete(AudioTimelineResult result)
    {
        if (!IsFinite(result.DurationSec, result.AnalysedSec))
            return false;
        if (result.BinDbfs.Any(db => !double.IsFinite(db)))
            return false;
        if (result.Seconds.Any(s => !IsFinite(s.Pulse, s.Zcr)))
            return false;
        if (result.Spans.Any(sp => !IsFinite(sp.StartSec, sp.EndSec, sp.Confidence)))
            return false;
        if (result.Events.Any(e => !IsFinite(e.TimeSec, e.Confidence)))
            return false;
        AudioTimelineTempo tempo = result.Tempo;
        if (!double.IsFinite(tempo.Confidence))
            return false;
        return tempo.Bpm is not { } bpm || double.IsFinite(bpm);
    }

    /// <summary>
    /// The items of one window, in order: the loudness curve downsampled to <see cref="AudioTimelineAnalysis.ReaderBinMs"/>,
    /// then the spans, then the events, then the tempo. Each item is the stored shape in the hosted spelling.
    /// </summary>
    public static IReadOnlyList<JsonElement> Items(AudioTimelineResult result, double from, double to)
    {
        List<JsonElement> items = [];
        int readerBins = result.BinDbfs.Count / (AudioTimelineAnalysis.ReaderBinMs / AudioTimelineAnalysis.BinMs);
        for (int g = 0; g < readerBins; g++)
        {
            double center = g * (AudioTimelineAnalysis.ReaderBinMs / 1000.0) + (AudioTimelineAnalysis.ReaderBinMs / 2000.0);
            if (center < from || center >= to)
                continue;
            int first = g * 5;
            int count = Math.Max(1, Math.Min(result.BinDbfs.Count, first + 5) - first);
            double power = 0;
            for (int i = first; i < first + count; i++)
                power += Math.Pow(10, result.BinDbfs[i] / 10.0);
            double db = 10 * Math.Log10(power / count);
            items.Add(Element(new { t = Round3(center), db = Round2(db) }));
        }

        foreach (AudioTimelineSpan span in result.Spans.Where(sp => sp.EndSec > from && sp.StartSec < to))
            items.Add(Element(new { label = span.Label, startSec = span.StartSec, endSec = span.EndSec, confidence = span.Confidence, evidence = result.SpanEvidence }));

        foreach (AudioTimelineEvent e in result.Events.Where(ev => ev.TimeSec >= from && ev.TimeSec < to))
            items.Add(Element(new { type = e.Type, timeSec = e.TimeSec, strength = e.Strength, confidence = e.Confidence }));

        AudioTimelineTempo tempo = result.Tempo;
        if (tempo.Measured)
        {
            items.Add(Element(new { measured = true, bpm = tempo.Bpm, confidence = tempo.Confidence, steady = tempo.Steady, word = tempo.Word, reason = tempo.Reason }));
        }
        else
        {
            items.Add(Element(new { measured = false, reason = tempo.Reason }));
        }

        return items;
    }

    /// <summary>Every stored item the window might page through, before the window cut.</summary>
    public static int StoredCount(AudioTimelineResult result) =>
        result.BinDbfs.Count / (AudioTimelineAnalysis.ReaderBinMs / AudioTimelineAnalysis.BinMs) + result.Spans.Count + result.Events.Count + 1;

    private static bool IsFinite(params double[] values) => values.All(double.IsFinite);

    private static double Round2(double value) => Math.Round(value, 2, MidpointRounding.AwayFromZero);

    private static double Round3(double value) => Math.Round(value, 3, MidpointRounding.AwayFromZero);

    private static JsonElement Element<T>(T value) => System.Text.Json.JsonSerializer.SerializeToElement(value, Json);
}
