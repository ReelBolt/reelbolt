using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using ReelBolt.Inference.Api.Controllers;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Editing;
using ReelBolt.Inference.Api.Services.Outputs;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Editing.Silence;
using ReelBolt.Shared.IntegrationEvents;
using ReelBolt.Shared.Storage;

namespace ReelBolt.Inference.Api.Services.EditTimelines;

public enum SilenceTrimOutcome
{
    NoChange,
    Applied,
    TooManyGaps,
    TooLarge
}

/// <summary>What a silence-trim request produced: the new document, its one op program, and the planner's report.</summary>
public sealed record SilenceTrimComputation(
    SilenceTrimOutcome Outcome,
    EditTimeline Document,
    string OpsJson,
    SilenceTrimReport Report,
    int Count,
    int Limit,
    bool Capped = false);

/// <summary>
/// Wires the shared <see cref="ISilenceTrimmer"/> to a stored timeline: reads each source's gap catalogue from the stored
/// analysis, plans the policy's ranges, maps them onto the record clock and applies them to the document. Remove, Cap and
/// Pad ripple the tracks; Mute splits the sound and silences it without moving the picture.
/// </summary>
public sealed class SilenceTrimService
{
    /// <summary>The most gaps one source may contribute: 20,000 covers 2.5 hours at one gap every 0.5 s.</summary>
    public const int MaxGapsPerSource = 20_000;

    /// <summary>The most gaps one request may contribute across all its sources.</summary>
    public const int MaxGapsPerRequest = 50_000;

    private const double SilenceGainDb = -60;

    private readonly InferenceApiDbContext _db;
    private readonly ISilenceTrimmer _trimmer;

    public SilenceTrimService(InferenceApiDbContext db, ISilenceTrimmer? trimmer = null)
    {
        _db = db;
        _trimmer = trimmer ?? SilenceTrimmer.Default;
    }

    /// <summary>Plans and applies <paramref name="policy"/> to <paramref name="document"/>, never writing the timeline row.</summary>
    public async Task<SilenceTrimComputation> ComputeAsync(
        EditTimeline document,
        SilencePolicy policy,
        IReadOnlyList<string>? mediaRefs,
        CancellationToken ct)
    {
        double fps = FramesPerSecond(document);
        IReadOnlyList<TimelineSource> sources = ScopedSources(document, mediaRefs);
        Dictionary<string, SourceAnalysis> analysis = await LoadAnalysisAsync(document.ProjectId, sources, ct);

        int totalGaps = 0;
        bool anyCapped = false;
        foreach (TimelineSource source in sources)
        {
            (int gaps, bool capped) = SelectedGaps(analysis, source);
            anyCapped |= capped;
            if (gaps > MaxGapsPerSource)
            {
                return Refuse(document, SilenceTrimOutcome.TooManyGaps, gaps, MaxGapsPerSource, capped);
            }

            totalGaps += gaps;
            if (totalGaps > MaxGapsPerRequest)
            {
                return Refuse(document, SilenceTrimOutcome.TooManyGaps, totalGaps, MaxGapsPerRequest, anyCapped);
            }
        }

        List<SilenceGapLeftAlone> leftAlone = [];
        Dictionary<Guid, List<RecordRange>> byTrack = [];
        SilenceGapSource usedSource = SilenceGapSource.None;
        int considered = 0;
        int touched = 0;
        double removed = 0;
        double muted = 0;

        foreach (TimelineSource source in sources)
        {
            analysis.TryGetValue(source.MediaRef, out SourceAnalysis? stored);
            IReadOnlyList<ISilenceGap> scribe = stored?.ScribeGaps ?? [];
            IReadOnlyList<ISilenceGap> fallback = stored?.SilenceRanges ?? [];
            IReadOnlyList<SpokenWordRange> words = stored?.Words ?? [];

            SilenceTrimPlan plan = _trimmer.Plan(new SilenceTrimRequest(
                policy,
                new SilenceGapCatalogue(scribe, fallback),
                words));

            considered += plan.Report.GapsConsidered;
            touched += plan.Report.GapsTouched;
            removed += plan.Report.SecondsRemoved;
            muted += plan.Report.SecondsMuted;
            leftAlone.AddRange(plan.Report.LeftAlone);
            usedSource = Combine(usedSource, plan.Report.Source);

            foreach (SilenceRange range in plan.Ranges)
            {
                foreach (Track track in document.Tracks)
                {
                    foreach (MediaClip clip in track.Items.OfType<MediaClip>())
                    {
                        if (SourceRefOf(clip) != source.MediaRef) continue;
                        if (MapToRecord(clip, range, fps) is { } record)
                        {
                            if (!byTrack.TryGetValue(track.Id, out List<RecordRange>? ranges))
                            {
                                ranges = [];
                                byTrack[track.Id] = ranges;
                            }

                            ranges.Add(record);
                        }
                    }
                }
            }
        }

        SilenceTrimReport report = new(usedSource, considered, touched, removed, muted, leftAlone);
        if (byTrack.Count == 0)
        {
            return new SilenceTrimComputation(SilenceTrimOutcome.NoChange, document, "[]", report, 0, 0);
        }

        (EditTimeline updated, JsonArray program) = policy.Mode == SilenceTrimMode.Mute
            ? ApplyMute(document, byTrack)
            : ApplyRipple(document, byTrack, policy.Mode);

        int bytes = JsonSerializer.SerializeToUtf8Bytes(updated, EditTimelineJson.Options).Length;
        if (bytes > EditTimelinesController.MaxDocumentBytes)
        {
            return Refuse(document, SilenceTrimOutcome.TooLarge, bytes, EditTimelinesController.MaxDocumentBytes);
        }

        return new SilenceTrimComputation(SilenceTrimOutcome.Applied, updated, program.ToJsonString(), report, 0, 0);
    }

    private static (int Count, bool Capped) SelectedGaps(Dictionary<string, SourceAnalysis> analysis, TimelineSource source)
    {
        if (!analysis.TryGetValue(source.MediaRef, out SourceAnalysis? stored)) return (0, false);
        if (stored.ScribeGaps is { Count: > 0 } scribe) return (scribe.Count, stored.ScribeCapped);
        return (stored.SilenceRanges?.Count ?? 0, false);
    }

    private static SilenceTrimComputation Refuse(
        EditTimeline document, SilenceTrimOutcome outcome, int count, int limit, bool capped = false) =>
        new(outcome, document, "[]", new SilenceTrimReport(SilenceGapSource.None, 0, 0, 0, 0, []), count, limit, capped);

    private sealed record TimelineSource(string MediaRef);

    private sealed record RecordRange(long StartFrame, long EndFrame);

    private sealed record SourceAnalysis(
        IReadOnlyList<ISilenceGap>? ScribeGaps,
        IReadOnlyList<ISilenceGap>? SilenceRanges,
        IReadOnlyList<SpokenWordRange> Words,
        bool ScribeCapped = false);

    private static double FramesPerSecond(EditTimeline document) =>
        document.Settings.Rate.Den == 0 ? 30 : (double)document.Settings.Rate.Num / document.Settings.Rate.Den;

    private static string? SourceRefOf(MediaClip clip) => clip.AssetRef.Kind switch
    {
        AssetRefKind.ProjectFile when clip.AssetRef.ProjectFileId is { } file => $"file:{file}",
        AssetRefKind.StepResult when clip.AssetRef.StepResultId is { } step => $"step_result:{step}",
        _ => null
    };

    private static IReadOnlyList<TimelineSource> ScopedSources(EditTimeline document, IReadOnlyList<string>? mediaRefs)
    {
        HashSet<string>? scope = mediaRefs is { Count: > 0 }
            ? new HashSet<string>(mediaRefs.Select(NormaliseRef), StringComparer.OrdinalIgnoreCase)
            : null;

        return document.Tracks
            .SelectMany(track => track.Items.OfType<MediaClip>())
            .Select(SourceRefOf)
            .OfType<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(reference => scope is null || scope.Contains(reference))
            .Select(reference => new TimelineSource(reference))
            .ToList();
    }

    private static string NormaliseRef(string reference)
    {
        if (Guid.TryParse(reference, out Guid id)) return $"file:{id}";
        return reference.Trim();
    }

    private async Task<Dictionary<string, SourceAnalysis>> LoadAnalysisAsync(
        Guid projectId, IReadOnlyList<TimelineSource> sources, CancellationToken ct)
    {
        Dictionary<string, SourceAnalysis> result = new(StringComparer.OrdinalIgnoreCase);
        if (sources.Count == 0) return result;

        ProjectOutputHoldState marker = await OutputGate.ReadAsync(_db, projectId, ct);
        if (marker.Unreadable)
        {
            foreach (TimelineSource source in sources) result[source.MediaRef] = new SourceAnalysis(null, null, []);
            return result;
        }

        string[] refs = sources.Select(source => source.MediaRef).ToArray();
        Dictionary<string, List<MediaAnalysisRequest>> rowsByRef = (await _db.MediaAnalysisRequests.AsNoTracking()
            .Where(r => r.ProjectId == projectId && refs.Contains(r.MediaRef) && r.State == MediaAnalysisStates.Ready && r.ResultId != null)
            .ToListAsync(ct))
            .GroupBy(r => (r.MediaRef, r.Kind))
            .Select(group => group.OrderByDescending(r => r.UpdatedAt).First())
            .GroupBy(r => r.MediaRef, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.ToList(), StringComparer.OrdinalIgnoreCase);

        Guid[] resultIds = rowsByRef.Values.SelectMany(rows => rows).Select(r => r.ResultId!.Value).Distinct().ToArray();
        Dictionary<Guid, (Guid Org, string Json)> stored = resultIds.Length == 0
            ? []
            : (await _db.MediaAnalysisResults.AsNoTracking()
                .Where(r => resultIds.Contains(r.Id))
                .Select(r => new { r.Id, r.OrganizationId, r.ResultJson })
                .ToListAsync(ct))
                .ToDictionary(r => r.Id, r => (r.OrganizationId, r.ResultJson));

        foreach (TimelineSource source in sources)
        {
            SourceBucket bucket = new();
            bool held = await MediaAnalysisAccess.IsHeldAsync(_db, projectId, source.MediaRef, ct);
            await SourceLookup(source, await MediaAnalysisAccess.FindSourceAsync(_db, projectId, source.MediaRef, ct), rowsByRef, stored, marker, held, bucket, ct);
            result[source.MediaRef] = new SourceAnalysis(bucket.Scribe, bucket.Silence, bucket.Words, bucket.ScribeCapped);
        }

        return result;
    }

    private async Task SourceLookup(
        TimelineSource source,
        MediaAnalysisAccess.SourceLookup lookup,
        Dictionary<string, List<MediaAnalysisRequest>> rowsByRef,
        Dictionary<Guid, (Guid Org, string Json)> stored,
        ProjectOutputHoldState marker,
        bool held,
        SourceBucket bucket,
        CancellationToken ct)
    {
        if (lookup.Status != MediaAnalysisAccess.SourceStatus.Found || lookup.Source is not { Analysable: true }) return;
        if (!rowsByRef.TryGetValue(source.MediaRef, out List<MediaAnalysisRequest>? rows)) return;

        foreach (MediaAnalysisRequest row in rows)
        {
            if (row.ResultId is not { } resultId || !stored.TryGetValue(resultId, out var storedResult) || storedResult.Org != row.OrganizationId) continue;
            DateTime? resultCreatedAt = await MediaAnalysisAccess.ResultCreatedAtAsync(_db, row, ct);
            if (!MediaAnalysisAccess.MayServe(held, marker, row, resultCreatedAt)) continue;

            try
            {
                if (row.Kind == MediaAnalysisKinds.Silence)
                {
                    AnalysisSilenceResult? silence = JsonSerializer.Deserialize<AnalysisSilenceResult>(storedResult.Json, MediaAnalysisJson.Options);
                    bucket.Silence ??= [];
                    foreach (AnalysisRange range in silence?.Ranges ?? [])
                    {
                        bucket.Silence.Add(new StructuredGap(range.StartSec, range.EndSec));
                    }
                }
                else if (row.Kind == MediaAnalysisKinds.Transcript)
                {
                    AnalysisTranscriptResult? transcript = JsonSerializer.Deserialize<AnalysisTranscriptResult>(storedResult.Json, MediaAnalysisJson.Options);
                    bucket.Words.AddRange((transcript?.Words ?? [])
                        .Where(word => word.EndSec >= word.StartSec && double.IsFinite(word.StartSec) && double.IsFinite(word.EndSec))
                        .Select(word => new SpokenWordRange(word.StartSec, word.EndSec)));

                    MediaAnalysisAccess.StoredTranscriptGaps storedTranscript = MediaAnalysisAccess.ReadStoredGaps(storedResult.Json);
                    bucket.ScribeCapped |= storedTranscript.OverLimit;
                    if (storedTranscript.Gaps is { Count: > 0 } gaps)
                    {
                        bucket.Scribe ??= [];
                        bucket.Scribe.AddRange(gaps.Select(gap => new StructuredGap(gap.StartSec, gap.EndSec)));
                    }
                }
            }
            catch (JsonException)
            {
            }
        }
    }

    private sealed class SourceBucket
    {
        public List<ISilenceGap>? Scribe { get; set; }

        public List<ISilenceGap>? Silence { get; set; }

        public List<SpokenWordRange> Words { get; } = [];

        public bool ScribeCapped { get; set; }
    }

    private sealed record StructuredGap(double StartSec, double EndSec) : ISilenceGap;

    private static RecordRange? MapToRecord(MediaClip clip, SilenceRange range, double fps)
    {
        if (clip.Reverse || clip.Hold) return null;

        double rate = clip.PlaybackRate > 0 ? clip.PlaybackRate : 1;
        long duration = clip.RecordOut - clip.RecordIn;
        if (duration <= 0) return null;

        double sourceIn = clip.SourceIn;
        double sourceEnd = sourceIn + duration * rate;
        double silenceStart = range.StartSec * fps;
        double silenceEnd = range.EndSec * fps;
        if (silenceEnd <= sourceIn || silenceStart >= sourceEnd) return null;

        long startFrame = silenceStart <= sourceIn + 1
            ? clip.RecordIn
            : clip.RecordIn + (long)Math.Ceiling(Math.Max(0, silenceStart - sourceIn) / rate);
        long endFrame = silenceEnd >= sourceEnd - 1
            ? clip.RecordOut
            : clip.RecordIn + (long)Math.Min(duration, Math.Floor((silenceEnd - sourceIn) / rate));

        return endFrame > startFrame ? new RecordRange(startFrame, endFrame) : null;
    }

    private static (EditTimeline Document, JsonArray Program) ApplyRipple(
        EditTimeline document, Dictionary<Guid, List<RecordRange>> byTrack, SilenceTrimMode mode)
    {
        JsonArray program = [new JsonObject
        {
            ["type"] = "silenceTrim",
            ["mode"] = mode.ToString(),
            ["ripple"] = true,
            ["tracks"] = TrackProgram(byTrack)
        }];

        List<Track> tracks = document.Tracks
            .Select(track => byTrack.TryGetValue(track.Id, out List<RecordRange>? ranges)
                ? track with { Items = Ripple(track.Items, RecordSpans.From(ranges)).ToList() }
                : track)
            .ToList();

        return (document with { Tracks = tracks }, program);
    }

    private static (EditTimeline Document, JsonArray Program) ApplyMute(
        EditTimeline document, Dictionary<Guid, List<RecordRange>> byTrack)
    {
        JsonArray program = [new JsonObject
        {
            ["type"] = "silenceTrim",
            ["mode"] = SilenceTrimMode.Mute.ToString(),
            ["ripple"] = false,
            ["tracks"] = TrackProgram(byTrack)
        }];

        List<Track> tracks = document.Tracks
            .Select(track => byTrack.TryGetValue(track.Id, out List<RecordRange>? ranges)
                ? track with { Items = Mute(track.Items, RecordSpans.From(ranges)).ToList() }
                : track)
            .ToList();

        return (document with { Tracks = tracks }, program);
    }

    private static JsonArray TrackProgram(Dictionary<Guid, List<RecordRange>> byTrack)
    {
        JsonArray tracks = [];
        foreach ((Guid trackId, List<RecordRange> ranges) in byTrack)
        {
            JsonArray spans = [];
            foreach (RecordRange range in RecordSpans.From(ranges).Ranges)
            {
                spans.Add(new JsonObject { ["startFrame"] = range.StartFrame, ["endFrame"] = range.EndFrame });
            }

            tracks.Add(new JsonObject { ["trackId"] = trackId.ToString("D"), ["ranges"] = spans });
        }

        return tracks;
    }

    /// <summary>
    /// The merged removal ranges of one track with a prefix-sum of their lengths, so the offset a frame moves by is a
    /// binary search rather than a rescan of every range for every item.
    /// </summary>
    private sealed class RecordSpans
    {
        private readonly long[] _starts;
        private readonly long[] _ends;
        private readonly long[] _prefix;

        private RecordSpans(IReadOnlyList<RecordRange> ranges)
        {
            Ranges = ranges;
            _starts = ranges.Select(range => range.StartFrame).ToArray();
            _ends = ranges.Select(range => range.EndFrame).ToArray();
            _prefix = new long[ranges.Count + 1];
            for (int index = 0; index < ranges.Count; index++)
            {
                _prefix[index + 1] = _prefix[index] + (_ends[index] - _starts[index]);
            }
        }

        public IReadOnlyList<RecordRange> Ranges { get; }

        public static RecordSpans From(IReadOnlyList<RecordRange> ranges)
        {
            List<RecordRange> ordered = ranges
                .Where(range => range.EndFrame > range.StartFrame)
                .OrderBy(range => range.StartFrame)
                .ThenBy(range => range.EndFrame)
                .Select(range => new RecordRange(Math.Max(0, range.StartFrame), range.EndFrame))
                .ToList();

            List<RecordRange> merged = [];
            foreach (RecordRange range in ordered)
            {
                if (merged.Count > 0 && range.StartFrame <= merged[^1].EndFrame)
                {
                    RecordRange last = merged[^1];
                    merged[^1] = last with { EndFrame = Math.Max(last.EndFrame, range.EndFrame) };
                    continue;
                }

                merged.Add(range);
            }

            return new RecordSpans(merged);
        }

        public long RemovedBefore(long frame)
        {
            int index = FirstIndexWithEndAfter(frame);
            if (index == 0) return 0;
            int previous = index - 1;
            long before = _prefix[previous];
            return before + Math.Max(0, Math.Min(frame, _ends[previous]) - _starts[previous]);
        }

        public bool Overlaps(long start, long end)
        {
            int index = FirstIndexWithEndAfter(start);
            return index < _starts.Length && _starts[index] < end;
        }

        public IEnumerable<(long Start, long End)> Subtract(long start, long end)
        {
            long cursor = start;
            for (int index = FirstIndexWithEndAfter(start); index < _starts.Length && _starts[index] < end; index++)
            {
                if (_ends[index] <= cursor) continue;
                if (_starts[index] > cursor) yield return (cursor, Math.Min(_starts[index], end));
                cursor = Math.Max(cursor, _ends[index]);
                if (cursor >= end) break;
            }

            if (cursor < end) yield return (cursor, end);
        }

        private int FirstIndexWithEndAfter(long frame)
        {
            int low = 0;
            int high = _ends.Length;
            while (low < high)
            {
                int mid = low + ((high - low) / 2);
                if (_ends[mid] > frame) high = mid;
                else low = mid + 1;
            }

            return low;
        }
    }

    private static IEnumerable<Item> Ripple(IReadOnlyList<Item> items, RecordSpans spans)
    {
        List<Item> result = [];
        foreach (Item item in items)
        {
            int piece = 0;
            foreach ((long start, long end) in spans.Subtract(item.RecordIn, item.RecordOut))
            {
                long newStart = start - spans.RemovedBefore(start);
                long newEnd = end - spans.RemovedBefore(end);
                if (newEnd <= newStart) continue;

                Guid id = piece == 0 ? item.Id : Guid.NewGuid();
                long sourceIn = item switch
                {
                    MediaClip media => media.SourceIn + (long)Math.Round((start - item.RecordIn) * media.PlaybackRate),
                    CompoundClip compound => compound.SourceIn + (start - item.RecordIn),
                    MulticamClip multicam => multicam.SourceIn + (start - item.RecordIn),
                    _ => 0
                };
                result.Add(Respan(item, id, newStart, newEnd, sourceIn, null));
                piece++;
            }
        }

        return result.OrderBy(item => item.RecordIn).ToList();
    }

    private static IEnumerable<Item> Mute(IReadOnlyList<Item> items, RecordSpans spans)
    {
        List<Item> result = [];
        foreach (Item item in items)
        {
            if (item is not MediaClip clip)
            {
                result.Add(item);
                continue;
            }

            List<long> boundaries = [item.RecordIn, item.RecordOut];
            foreach (RecordRange range in spans.Ranges)
            {
                if (range.StartFrame > item.RecordIn && range.StartFrame < item.RecordOut) boundaries.Add(range.StartFrame);
                if (range.EndFrame > item.RecordIn && range.EndFrame < item.RecordOut) boundaries.Add(range.EndFrame);
            }

            long[] ordered = boundaries.Distinct().OrderBy(frame => frame).ToArray();
            int piece = 0;
            for (int index = 0; index + 1 < ordered.Length; index++)
            {
                long start = ordered[index];
                long end = ordered[index + 1];
                if (end <= start) continue;

                bool muted = spans.Overlaps(start, end);
                Guid id = piece == 0 ? item.Id : Guid.NewGuid();
                long sourceIn = clip.SourceIn + (long)Math.Round((start - item.RecordIn) * clip.PlaybackRate);
                result.Add(Respan(clip, id, start, end, sourceIn, muted ? new Keyframed<double>(SilenceGainDb) : clip.GainDb));
                piece++;
            }
        }

        return result;
    }

    internal static Item Respan(Item item, Guid id, long recordIn, long recordOut, long sourceIn, Keyframed<double>? gainDb) => item switch
    {
        MediaClip clip => new MediaClip(id, clip.Name, recordIn, recordOut, clip.AssetRef, sourceIn, clip.PlaybackRate, clip.Enabled, clip.Provenance,
            gainDb, clip.Transform, clip.Crop, clip.Reverse, clip.Hold, clip.FadeInFrames, clip.FadeOutFrames, clip.Grade, clip.Mask, clip.Keyer,
            clip.Effects, clip.Stabilize, clip.Reframe, clip.RetimeQuality, clip.CornerPin, clip.ChannelMap, clip.LinkId, clip.RegionEffects,
            clip.InputProfile, clip.SourceRotation, clip.BlendMode, clip.SpeedRamp, clip.Border, clip.Purpose, clip.Overlay,
            clip.FadeOutSec, clip.ReframeZoompan, clip.Whips, clip.Audio)
        { Intent = clip.Intent },
        TitleClip title => new TitleClip(id, title.Name, recordIn, recordOut, title.Text, title.FontSize, title.FontFamily, title.Color,
            title.Enabled, title.Provenance, title.Template, title.Position, title.Transform),
        GeneratorClip generator => new GeneratorClip(id, generator.Name, recordIn, recordOut, generator.GeneratorType, generator.GeneratorConfig,
            generator.Enabled, generator.Provenance),
        InsertClip insert => new InsertClip(id, insert.Name, recordIn, recordOut, insert.AssetRef, insert.Quad, insert.Enabled, insert.Provenance,
            insert.Matte, InsertIntent: insert.InsertIntent, ContentFill: insert.ContentFill),
        Caption caption => new Caption(id, caption.Name, recordIn, recordOut, caption.Text, caption.Language, caption.Enabled, caption.Provenance,
            caption.Look, caption.Position),
        Transition transition => new Transition(id, transition.Name, recordIn, recordOut, transition.TransitionType, transition.Easing,
            transition.Enabled, transition.Provenance),
        CompoundClip compound => new CompoundClip(id, compound.Name, recordIn, recordOut, compound.SequenceId,
            sourceIn, compound.Enabled, compound.Provenance),
        MulticamClip multicam => new MulticamClip(id, multicam.Name, recordIn, recordOut, multicam.Angles, multicam.ActiveAngleId,
            multicam.Cuts, sourceIn, multicam.Enabled, multicam.Provenance, gainDb, multicam.AudioSource),
        AdjustmentClip adjustment => new AdjustmentClip(id, adjustment.Name, recordIn, recordOut, adjustment.Provenance, adjustment.Grade,
            adjustment.Effects, adjustment.Enabled),
        _ => throw new InvalidOperationException($"Unsupported timeline item {item.GetType().Name}.")
    };

    private static SilenceGapSource Combine(SilenceGapSource current, SilenceGapSource next) =>
        current switch
        {
            SilenceGapSource.None => next,
            _ when next == SilenceGapSource.None => current,
            SilenceGapSource.ScribeSpacing when next == SilenceGapSource.ScribeSpacing => SilenceGapSource.ScribeSpacing,
            SilenceGapSource.AnalysisFallback when next == SilenceGapSource.AnalysisFallback => SilenceGapSource.AnalysisFallback,
            _ => SilenceGapSource.AnalysisFallback
        };
}
