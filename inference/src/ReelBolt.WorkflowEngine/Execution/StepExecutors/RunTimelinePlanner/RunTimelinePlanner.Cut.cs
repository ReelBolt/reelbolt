using ReelBolt.WorkflowEngine.Services.Voiceover;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Amazon.S3;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ReelBolt.Shared;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Data.OutputSchemas;
using ReelBolt.Shared.Inference;
using ReelBolt.Shared.Metering;
using ReelBolt.Shared.Moderation;
using ReelBolt.Shared.Storage;
using ReelBolt.Shared.Styles;
using ReelBolt.Shared.Tenancy;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Data;
using ReelBolt.WorkflowEngine.Execution.Caching;
using ReelBolt.WorkflowEngine.Services.Compute;
using ReelBolt.WorkflowEngine.Services.DesignSystems;
using ReelBolt.WorkflowEngine.Services.Segmentation;
using ReelBolt.WorkflowEngine.Services.Storage;
using ReelBolt.WorkflowEngine.Services.Briefs;
using ReelBolt.WorkflowEngine.Services.Styles;
using HdrToneMap = ReelBolt.WorkflowEngine.Services.Video.TimelineRender.HdrToneMap;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.Dynamics;
using ReelBolt.WorkflowEngine.Services.Video.Timeline;
using ReelBolt.WorkflowEngine.Services.Video.Timeline.Anchors;
using ReelBolt.WorkflowEngine.Services.Video.Timeline.Translators;
using ReelBolt.Shared.Editing.Color;
using ReelBolt.Shared.Editing.Silence;
using CameraProfileStage = ReelBolt.WorkflowEngine.Services.Video.TimelineRender.CameraProfileStage;
using FfmpegCameraProfileCapability = ReelBolt.WorkflowEngine.Services.Video.TimelineRender.FfmpegCameraProfileCapability;
using TimelinePrimitives = ReelBolt.Shared.Editing.TimelinePrimitives;

namespace ReelBolt.WorkflowEngine.Execution.StepExecutors;

public partial class RunTimelinePlanner
{
    /// <summary>Music gain (dB) when it is the whole soundtrack — no dialogue, no narration.</summary>
    internal const int SoleSoundtrackMusicDb = -6;

    /// <summary>How far above the intensity's bed the music plays between narration lines when the program has no dialogue.</summary>
    internal const int NarrationGapLiftDb = 12;

    /// <summary>
    /// Each editor keep's WHOLE source range, by its origin id (the keep's FromId): from the start of its first element to the
    /// end of its last. The length fit needs the whole range so a keep's minimum and its footage are measured on the keep, not
    /// on its first element alone. A keep naming an unknown id, or two ids on different sources, is left out.
    /// </summary>
    internal static Dictionary<string, (double Start, double End, int SourceIndex)> BuildKeepRanges(
        IEnumerable<VideoEditKeepSpan> keeps, IReadOnlyDictionary<string, (double Start, double End, int SourceIndex)> idTimes) =>
        CutPlan.BuildKeepRanges(keeps, idTimes);

    /// <summary>
    /// The speech units of each source: from the artifact's words when it has them, else from its transcript segments
    /// split at measured pauses of at least <see cref="SentenceBoundaries.PauseOnlySec"/> (the provider returned no word
    /// timings). A source with no transcript, a composition or a generated clip has no units, so its spans are never touched.
    /// <paramref name="report"/>, when given, receives one entry per considered source naming where its units came from.
    /// </summary>
    internal static Dictionary<int, IReadOnlyList<SpeechUnit>> BuildSentenceUnits(
        VideoAnalysisArtifact artifact, IEnumerable<int> sourceIndexes, ISet<int> skip, IDictionary<int, (string Source, string? Reason)>? report = null) =>
        CutPlan.BuildSentenceUnits(artifact, sourceIndexes, skip, report);

    /// <summary>Per source, where its speech units came from (words, or segments plus pauses with the reason) or why it has none; never silent.</summary>
    internal static JsonObject? BuildSentenceUnitsNode(IDictionary<int, (string Source, string? Reason)> report) =>
        CutPlan.SentenceUnitsNode(report);

    // ---------------------------------------------------------------------
    // Id -> time resolution, normalization
    // ---------------------------------------------------------------------

    /// <summary>
    /// How far forward (seconds) a transcript segment's raw ASR end time may be extended to reach
    /// a following detected silence gap — see <see cref="ExtendSegmentEndTowardNextSilence"/>.
    /// </summary>
    internal const double MaxSegmentEndExtensionSec = 1.0;

    /// <summary>
    /// Root cause (evidence-based, see docs/video-editing.md): Whisper-family ASR segment end
    /// timestamps can land slightly BEFORE the actual trailing audio genuinely stops — a trailing
    /// word or syllable that is present in the source audio but excluded from the segment's own
    /// <c>EndSec</c>. When a Keep span's <c>ToId</c> resolves to a transcript segment, trusting
    /// that raw <c>EndSec</c> verbatim is exactly what produced an edit that audibly stopped
    /// mid-sentence even when the story editor's chosen ids were otherwise reasonable. This never
    /// trusts the MODEL with a time value (the rushcut invariant is unchanged — the model still
    /// only ever chooses an id) — it corrects a purely deterministic ASR-boundary artifact using
    /// data the system itself already computed: <see cref="ISilenceDetector"/>'s independently
    /// detected silence gaps are a physically grounded signal for "speech has actually stopped"
    /// that a segment's own timestamp is not. Extends <paramref name="rawEndSec"/> forward only,
    /// and only up to <see cref="MaxSegmentEndExtensionSec"/>, to the start of the nearest silence
    /// gap that begins at or after it — never backward, never unbounded (a segment with no nearby
    /// following silence gap, e.g. because ASR degraded or the segment truly runs into more
    /// speech, is left exactly as reported).
    /// </summary>
    internal static double ExtendSegmentEndTowardNextSilence(
        double rawEndSec, IReadOnlyList<VideoAnalysisSilenceSpan> silenceSpans)
    {
        double best = rawEndSec;
        double bestGap = double.MaxValue;
        foreach (VideoAnalysisSilenceSpan gap in silenceSpans)
        {
            if (gap.StartSec < rawEndSec)
                continue;

            double delta = gap.StartSec - rawEndSec;
            if (delta < bestGap)
            {
                bestGap = delta;
                best = gap.StartSec;
            }
        }

        return bestGap <= MaxSegmentEndExtensionSec ? best : rawEndSec;
    }

    /// <summary>
    /// Whether a transcript segment's own text reads as a finished sentence. The implementation
    /// now lives in <see cref="TranscriptPunctuation"/>, shared verbatim with
    /// <see cref="VideoAnalyzeStepExecutor"/> so the per-segment <c>endsSentence</c> flag offered
    /// in the bounded view and this compile-time check can never disagree; the name is kept here
    /// because it is this executor's established internal API.
    /// </summary>
    internal static bool EndsWithSentenceTerminalPunctuation(string text) =>
        TranscriptPunctuation.EndsSentence(text);

    /// <summary>
    /// Leading words that, when capitalized, signal the START of a new clause/topic rather than the
    /// continuation of the previous one. Deliberately a short, common-case list — a cheap lexical
    /// signal, not a discourse parser: the point is to stop the purely-temporal proximity test in
    /// <see cref="BuildSentenceCheck"/> from calling `"But one of the big things is…"`, 0.44s after
    /// a segment that ended on a complete sentence, a "continuation" of that sentence.
    /// </summary>
    private static readonly HashSet<string> NewThoughtLeadingMarkers = new(StringComparer.OrdinalIgnoreCase)
    {
        "Actually", "Additionally", "Also", "Alright", "And", "Anyway", "Besides", "But",
        "Finally", "First", "However", "Meanwhile", "Moreover", "Nevertheless", "Next",
        "Now", "Okay", "Otherwise", "Plus", "So", "Then", "Therefore", "Well", "Yet"
    };

    /// <summary>Leading quote/paren/dash characters stripped before reading a segment's first word.</summary>
    private static readonly char[] LeadingWrapperChars = ['"', '\'', '“', '‘', '(', '[', '-', '–', '—', '…', '.'];

    /// <summary>
    /// True when <paramref name="text"/> opens with a CAPITALIZED discourse/contrast marker from
    /// <see cref="NewThoughtLeadingMarkers"/> — ASR output capitalizes what it segmented as a new
    /// sentence, so "But …" reads as a new thought while a lowercase "but …" reads as a clause the
    /// previous segment was still in the middle of.
    /// </summary>
    internal static bool StartsWithNewThoughtMarker(string? text)
    {
        string trimmed = (text ?? string.Empty).TrimStart().TrimStart(LeadingWrapperChars).TrimStart();
        if (trimmed.Length == 0 || !char.IsUpper(trimmed[0]))
            return false;

        int end = 0;
        while (end < trimmed.Length && char.IsLetter(trimmed[end]))
            end++;

        return NewThoughtLeadingMarkers.Contains(trimmed[..end]);
    }

    /// <summary>
    /// Deterministic evidence for <c>AgentType.VideoReviewAgent</c> (see docs/video-editing.md
    /// "review loop"): whether the LAST kept span's <c>ToId</c> resolves to a transcript segment
    /// whose own text reads as a complete sentence. This is a cheap, reliable, non-LLM check —
    /// deliberately computed here in code rather than asked of the review model, exactly like
    /// every other id-anchored fact in this feature is resolved deterministically rather than
    /// trusted from a model. Always present in the compile step's output JSON (`applicable: false`
    /// when it does not apply — no transcript, or the last kept id is not a segment — rather than
    /// omitted, so a consumer never has to distinguish "not computed" from "not present").
    ///
    /// <para>
    /// The check also reports how much its own punctuation signal can be trusted for the source
    /// clip the last kept segment came from (<c>punctuationRatio</c>/<c>punctuationReliable</c>/
    /// <c>punctuationSampleSize</c>, see <see cref="TranscriptPunctuation"/>). Without that,
    /// <c>endsAtSentenceBoundary: false</c> reads identically whether the edit really cuts a
    /// sentence in half or the ASR deployment simply never emits full stops — and the review
    /// agent's hard score cap would fire unconditionally on an unpunctuated source regardless of
    /// edit quality (observed in production on a source where only 12% of segments were
    /// punctuated). Recomputed here from the artifact's own full segment list rather than read
    /// from a persisted field, so it works identically on artifacts written before this existed.
    /// </para>
    /// </summary>
    internal static JsonObject BuildSentenceCheck(VideoAnalysisArtifact artifact, VideoEditDecisionOutput decision, JsonObject? endSnap = null)
    {
        var result = new JsonObject { ["applicable"] = false };

        if (decision.Keep.Count == 0)
            return result;

        string lastToId = decision.Keep[^1].ToId;
        if (!lastToId.StartsWith('t'))
            return result;

        List<VideoAnalysisSegment> segments = artifact.Segments.ToList();
        int idx = segments.FindIndex(s => s.Id == lastToId);
        if (idx < 0 || string.IsNullOrWhiteSpace(segments[idx].Text))
            return result;

        VideoAnalysisSegment lastSegment = segments[idx];
        // endsAtSentenceBoundary means: the end that plays sits on a speech-unit boundary (the end snap's own measurement). Only
        // when no speech units exist (no word timings) is there nothing to measure, and the last segment's closing punctuation is
        // the signal, as it always was.
        bool endsAtSentenceBoundary = endSnap?["onBoundary"]?.GetValue<bool>()
            ?? EndsWithSentenceTerminalPunctuation(lastSegment.Text);

        // A near-contiguous following segment (in the FULL artifact, not merely the offered view)
        // is a signal Whisper's own segmentation split what was really one sentence in two —
        // evidence for the review agent, not itself a correction (the compile step never trusts an
        // id the story editor was not actually offered/did not choose).
        //
        // Timing proximity ALONE is not enough: two consecutive, unrelated sentences in continuous
        // speech are also typically <1s apart, so the gap test on its own reported "continues" for
        // an edit that had in fact stopped at a perfectly good point — feeding the review agent a
        // false "ends mid-sentence" verdict. Both a tight gap AND a next segment that does not open
        // with a new-thought discourse marker must now agree before this claims continuation.
        bool nextSegmentContinues = false;
        if (!endsAtSentenceBoundary && idx + 1 < segments.Count)
        {
            VideoAnalysisSegment next = segments[idx + 1];
            bool nearContiguous = next.StartSec - lastSegment.EndSec < 1.0;
            nextSegmentContinues = nearContiguous && !StartsWithNewThoughtMarker(next.Text);
        }

        // How trustworthy trailing punctuation is on THIS source clip (never the whole artifact:
        // one clip can come from a punctuating transcriber and another not, and only the clip the
        // last kept segment belongs to says anything about this particular cut).
        TranscriptPunctuation.Stats punctuation =
            TranscriptPunctuation.Summarize(segments.Where(s => s.SourceIndex == lastSegment.SourceIndex));

        result["applicable"] = true;
        result["lastKeptId"] = lastToId;
        result["lastSegmentText"] = lastSegment.Text;
        result["endsAtSentenceBoundary"] = endsAtSentenceBoundary;
        result["nextSegmentContinues"] = nextSegmentContinues;
        if (endSnap is not null) result["endSnap"] = endSnap.DeepClone();
        result["src"] = lastSegment.SourceIndex;
        result["punctuationRatio"] = punctuation.Ratio is { } ratio ? (JsonNode)TranscriptPunctuation.Round(ratio) : null;
        result["punctuationReliable"] = punctuation.Reliable;
        result["punctuationSampleSize"] = punctuation.SegmentCount;
        return result;
    }

    /// <summary>
    /// A Keep span whose ids run FORWARD across clips in the offered order, as one span per clip:
    /// the ids from <c>FromId</c> to <c>ToId</c> inclusive, grouped into consecutive same-source
    /// runs, each run from its first id's start to its last id's end. The first piece keeps the
    /// span's own <c>FromId</c> as its origin (so its transition still applies). Empty when either
    /// id is not in the offered order or the ids run backwards.
    /// </summary>
    internal static List<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> SplitAcrossSources(
        VideoEditKeepSpan span, IReadOnlyList<string> offeredOrder,
        IReadOnlyDictionary<string, (double Start, double End, int SourceIndex)> idTimes)
    {
        var pieces = new List<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)>();
        int from = -1, to = -1;
        for (int i = 0; i < offeredOrder.Count; i++)
        {
            if (from < 0 && offeredOrder[i] == span.FromId)
                from = i;
            if (offeredOrder[i] == span.ToId)
                to = i;
        }

        if (from < 0 || to < from)
            return pieces;

        string? runFirst = null;
        (double Start, double End, int Source) run = default;
        for (int i = from; i <= to; i++)
        {
            if (!idTimes.TryGetValue(offeredOrder[i], out var t))
                continue;
            if (runFirst is not null && t.SourceIndex == run.Source)
            {
                run = (Math.Min(run.Start, t.Start), Math.Max(run.End, t.End), run.Source);
                continue;
            }

            if (runFirst is not null && run.End > run.Start)
                pieces.Add((run.Start, run.End, run.Source, new[] { runFirst }));
            runFirst = pieces.Count == 0 && runFirst is null ? span.FromId : offeredOrder[i];
            run = (t.Start, t.End, t.SourceIndex);
        }

        if (runFirst is not null && run.End > run.Start)
            pieces.Add((run.Start, run.End, run.Source, new[] { runFirst }));
        return pieces;
    }

    /// <summary>Silence kept after a narration line before a beat-synced cut may land.</summary>
    internal const double NarrationCutTailSec = 0.25;

    /// <summary>
    /// The shortest each span may become when cut to the beat: long enough for every narration line
    /// anchored inside it to finish (plus <see cref="NarrationCutTailSec"/>). Read from the Voiceover
    /// step's own output — the lines' anchor ids and measured durations — because beat sync runs
    /// before the compile resolves narration onto the timeline. A line starts at its anchor or right
    /// after the previous line in the same span, whichever is later, exactly as narration is placed.
    /// Zero everywhere when there is no narration (byte-identical to the narration-blind planner).
    /// </summary>
    internal static IReadOnlyList<double> NarrationSpanFloors(
        StepExecutionContext context, RunTimelineStepConfig config, VideoAnalysisArtifact artifact,
        IReadOnlyList<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> spans)
    {
        var floors = new double[spans.Count];
        if (!config.EnableVoiceover || config.VoiceoverStepOrder is not int voStep)
            return floors;
        StepOutputHistoryEntry? entry = context.StepOutputHistory.LastOrDefault(h => h.StepOrder == voStep);
        if (entry is null)
            return floors;

        List<(string Anchor, double Duration)> lines = [];
        try
        {
            using JsonDocument doc = JsonDocument.Parse(entry.Output);
            if (!doc.RootElement.TryGetProperty("view", out JsonElement view) ||
                !view.TryGetProperty("lines", out JsonElement lineArray) || lineArray.ValueKind != JsonValueKind.Array)
                return floors;
            foreach (JsonElement line in lineArray.EnumerateArray())
            {
                if (line.TryGetProperty("status", out JsonElement status) && status.GetString() != "ok")
                    continue;
                if (line.TryGetProperty("anchorId", out JsonElement anchor) && anchor.GetString() is { Length: > 0 } id &&
                    line.TryGetProperty("durationSec", out JsonElement dur) && dur.TryGetDouble(out double seconds) && seconds > 0)
                    lines.Add((id, seconds));
            }
        }
        catch (JsonException)
        {
            return floors;
        }

        Dictionary<string, (double Start, double End, int SourceIndex)> idTimes = BuildIdTimeIndex(artifact);
        for (int i = 0; i < spans.Count; i++)
        {
            var span = spans[i];
            double lineEnd = 0;
            foreach ((string anchor, double duration) in lines
                         .Where(l => idTimes.TryGetValue(l.Anchor, out var t) && t.SourceIndex == span.SourceIndex &&
                                     t.Start >= span.Start - 1e-6 && t.Start < span.End - 1e-6)
                         .OrderBy(l => idTimes[l.Anchor].Start))
            {
                double start = Math.Max(idTimes[anchor].Start - span.Start, lineEnd);
                lineEnd = start + duration;
            }

            if (lineEnd > 0)
                floors[i] = lineEnd + NarrationCutTailSec;
        }

        return floors;
    }

    /// <summary>The music beat grid the way beat sync finds it (analysis facts first, else measured); null and why when there is none.</summary>
    private async Task<(MusicBeatAnalysis? Grid, string? Reason)> ResolveBeatGridAsync(
        StepExecutionContext context, RunTimelineStepConfig config, VideoAnalysisArtifact artifact, IMediaWorkspace workspace, CancellationToken ct)
    {
        try
        {
            MusicGridChoice choice = MusicGridChoice.Pick(config, artifact, PlannedMusicTrackId(context, config));
            ResolvedMusicGrid music = await MusicGridResolver.ResolveAsync(
                choice, context.Execution.ProjectId, _workspace, () => Task.FromResult<IMediaWorkspace?>(workspace), _audioExtractor, _logger, ct);
            return (music.Grid, music.Reason);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Dynamics beat grid failed; the cut is left as is.");
            return (null, "beat_grid_failed");
        }
    }

    /// <summary>The cells of one applied alternation in body time: from its first line to the end of its last whole cell.</summary>
    internal readonly record struct AlternationWindow(double Start, double End, bool HalfBeat);

    /// <summary>
    /// The output-time windows (seconds, body time) of the cells of every applied BeatAlternate/StrobeCut: from the alternation's first line
    /// to the end of its last whole cell, from the plan's own frames. Empty without Dynamics or without an alternation.
    /// </summary>
    internal static IReadOnlyList<AlternationWindow> AlternationCellWindows(JsonObject? dynamicsNode, double frameSec)
    {
        var windows = new List<AlternationWindow>();
        foreach (JsonNode? node in dynamicsNode?["applied"] as JsonArray ?? [])
        {
            if (node is not JsonObject a || a["division"] is null)
                continue;
            long from = a["programFrame"]?.GetValue<long>() ?? 0;
            long to = a["cellsEndFrame"]?.GetValue<long>() ?? 0;
            if (to > from)
                windows.Add(new AlternationWindow(from * frameSec, to * frameSec, a["division"]?.GetValue<string>() == nameof(DynamicDivision.HalfBeat)));
        }

        return windows;
    }

    private static double MedianLineSpacing(IReadOnlyList<double> lines)
    {
        double[] sorted = [.. lines.Order()];
        return sorted.Length > 1 ? sorted.Zip(sorted.Skip(1), (a, b) => b - a).Order().ElementAt((sorted.Length - 2) / 2) : 0;
    }

    private async Task<(List<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> Spans, JsonObject Node, IReadOnlyList<double>? Lines)> ApplyBeatSyncAsync(
        StepExecutionContext context, RunTimelineStepConfig config, VideoAnalysisArtifact artifact, IMediaWorkspace workspace,
        List<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> spans, CancellationToken ct,
        IReadOnlyList<double>? footageBeforeFit = null, double bodyShiftSec = 0)
    {
        try
        {
            MusicGridChoice choice = MusicGridChoice.Pick(config, artifact, PlannedMusicTrackId(context, config));
            ResolvedMusicGrid music = await MusicGridResolver.ResolveAsync(
                choice, context.Execution.ProjectId, _workspace, () => Task.FromResult<IMediaWorkspace?>(workspace), _audioExtractor, _logger, ct);
            IReadOnlyList<double> narrationFloors = music.Grid is null ? [] : NarrationSpanFloors(context, config, artifact, spans);
            BeatSyncCutResult result = BeatSyncCutStage.Apply(config, spans, music, narrationFloors, footageBeforeFit, bodyShiftSec);
            return (result.Spans, result.Node, result.Lines);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Run timeline step {StepOrder}: cutting to the beat failed; keeping the editor's cuts.", context.Step.StepOrder);
            return (spans, new JsonObject { ["mode"] = config.BeatSync.ToString(), ["applied"] = false, ["reason"] = "beat_sync_failed" }, null);
        }
    }

    /// <summary>The music track id the run's music plan names, or null when there is no plan or it cannot be read.</summary>
    internal static string? PlannedMusicTrackId(StepExecutionContext context, RunTimelineStepConfig config)
    {
        if (config.MusicPlan is null)
            return null;
        (string? planJson, _) = ResolveDecisionJson(context, config.MusicPlan, "MusicPlan");
        if (planJson is null)
            return null;
        try
        {
            return DeserializeWithQuoteFallback<MusicPlanOutput>(planJson, DecisionJsonOptions)?.TrackId;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// KeepOrder=AsListed: each span minus every part of it an EARLIER span (in list order) of the
    /// same source already covers, in list order. A span split in two by an earlier one becomes two
    /// spans, in source order; one covered entirely disappears. Returns how many spans lost anything.
    /// </summary>
    internal static (List<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> Spans, int Trimmed) RemoveEarlierCoverage(
        IReadOnlyList<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> spans) =>
        SpanNormaliser.RemoveEarlierCoverage(spans);

    /// <summary>How many spans start earlier in their clip than a span of the same clip played before them — 0 means source order.</summary>
    internal static int CountOutOfSourceOrder(IReadOnlyList<ResolvedSpan> spans)
    {
        int count = 0;
        var lastStartBySource = new Dictionary<int, double>();
        foreach (ResolvedSpan span in spans)
        {
            if (lastStartBySource.TryGetValue(span.SourceIndex, out double lastStart) && span.SnappedStart < lastStart)
                count++;
            lastStartBySource[span.SourceIndex] = lastStartBySource.TryGetValue(span.SourceIndex, out double prev)
                ? Math.Max(prev, span.SnappedStart)
                : span.SnappedStart;
        }

        return count;
    }

    // ---------------------------------------------------------------------
    // Frame-exact rational arithmetic (R9) — internal so tests can assert exact frame numbers.
    // ---------------------------------------------------------------------

    /// <summary>The nearest frame: for times that are already a whole frame over the rate (the dynamics planner's pieces), where floor/ceil would be off by one on float error.</summary>
    internal static long SnapToFrame(double sec, int fpsNum, int fpsDen) =>
        (long)Math.Round(sec * fpsNum / fpsDen, MidpointRounding.AwayFromZero);

    internal static long ToStartFrame(double startSec, int fpsNum, int fpsDen) =>
        (long)Math.Floor(startSec * fpsNum / fpsDen);

    internal static long ToEndFrame(double endSec, int fpsNum, int fpsDen) =>
        (long)Math.Ceiling(endSec * fpsNum / fpsDen);

    /// <summary>
    /// The end frame a span may claim on a source: one that reaches the source's end stops on its last whole frame. A snapped end rounds UP onto a
    /// fraction of a frame, while the run timeline's duration table floors the file, so without the clamp a source whose container runs a little past
    /// its last video frame (an AAC tail is enough) would claim a frame it does not have and the fold would drop the cut.
    /// </summary>
    internal static long ClampEndFrameToSource(long endFrame, long startFrame, double sourceDurationSec, int fpsNum, int fpsDen) =>
        Math.Min(endFrame, Math.Max(startFrame + 1, (long)Math.Floor(sourceDurationSec * fpsNum / fpsDen)));

    internal static double FrameToSec(long frame, int fpsNum, int fpsDen) =>
        frame * (double)fpsDen / fpsNum;

    // ---------------------------------------------------------------------
    // Phase 3 (motion graphics): source-timeline -> output-timeline mapping. This is the single
    // most important correctness function in Phase 3 (see docs/video-editing.md "Motion graphics
    // (Phase 3)") — a placement's window was resolved against the SOURCE video, but drawtext's
    // `enable=`/`alpha=` expressions run against the OUTPUT video's own timeline (the one the
    // select/setpts filtergraph produces), which is shorter than the source and has every cut
    // gap removed. Both methods work purely from `spans` — already sorted, non-overlapping, using
    // their SnappedStart/SnappedEnd (the ACTUAL frame-quantized times that determine the real
    // output timeline, never the pre-quantization requested times) — by walking the spans and
    // accumulating output-timeline duration up to the point of interest.
    // ---------------------------------------------------------------------

    /// <summary>
    /// Maps a source-timeline second to its position in the compiled output timeline. Returns
    /// <c>null</c> when <paramref name="sourceSec"/> falls inside a CUT region (no corresponding
    /// output frame exists) — including before the first kept span or after the last.
    /// </summary>
    /// <param name="sourceIndex">
    /// Multi-source addition: which source clip <paramref name="sourceSec"/> is a moment of.
    /// Defaults to 0 (every existing single-source caller/test — where every span's own
    /// <see cref="ResolvedSpan.SourceIndex"/> is also 0 — is unaffected). <paramref name="spans"/>
    /// is still walked IN FULL to correctly accumulate output-timeline duration (spans from other
    /// sources interleaved before/between this source's own spans still consume real output time),
    /// but only a span whose own <see cref="ResolvedSpan.SourceIndex"/> matches this parameter is
    /// ever checked against <paramref name="sourceSec"/> — a span from a DIFFERENT source can never
    /// spuriously "contain" a time value that is only meaningful on this source's own clock.
    /// </param>
    internal static double? MapSourceToOutputSec(IReadOnlyList<ResolvedSpan> spans, double sourceSec, int sourceIndex = 0) =>
        OutputTimeline.Build(spans, BuildHardCutSeamsForFallback(spans.Count)).MapToOutputSec(sourceSec, sourceIndex);

    /// <summary>
    /// Puts a model-supplied rendered-asset key back onto THIS execution's own storage prefix,
    /// returning null when nothing usable can be recovered.
    ///
    /// <para>
    /// An agent is handed the real key by <c>RenderVideoAndUploadToStorage</c> and asked only to
    /// echo it back, but it is a long opaque string containing a GUID and models retype it. On the
    /// alpha launch film the graphics room returned all five of its assets under execution id
    /// <c>…-84f1-…</c> when the execution was <c>…-80f1-…</c>: one wrong hex digit, consistently,
    /// in every key. The prefix check then rejected all five and the finished film lost both
    /// tracked inserts and all three overlays — the brief's "single most important visual proof" —
    /// to a silent degrade whose only trace was a log line. The run before it had survived the
    /// same hazard purely by transcribing correctly.
    /// </para>
    /// <para>
    /// Rebuilding the key from the TRUSTED prefix plus the filename does not widen the boundary
    /// that check exists to hold — it narrows it. The result lies inside this execution's own
    /// prefix by construction, so a key naming another project or execution can no longer be
    /// followed even in principle, where today an exactly-correct one for somebody else's prefix
    /// is caught only by a string comparison. The filename is the sole model-controlled part, and
    /// it already was. <see cref="Path.GetFileName(string)"/> strips any directory component, so a
    /// traversal attempt collapses to a bare name inside our own prefix.
    /// </para>
    /// <para>
    /// Existence is deliberately NOT checked here: the caller downloads the object next and
    /// already drops the overlay/insert when that fails, so an unrecoverable name degrades exactly
    /// as it did before.
    /// </para>
    /// </summary>
    /// <summary>
    /// Indices of the kept spans that contain a tracked chroma plate, for
    /// <see cref="SeamTransitionPlanner.Plan"/> to keep overlapping transitions away from.
    ///
    /// <para>
    /// Deliberately keyed on the PLATE existing in the analysis, not on an insert having been
    /// planned onto it: the plate is a saturated green rectangle either way, and blending a
    /// neighbouring shot into one is never right. It is also the only ordering that works — seams
    /// are planned here, well before the graphics plan is resolved, because the insert resolution
    /// needs the real overlap-aware timeline this planning produces.
    /// </para>
    /// <para>
    /// Empty when inserts are switched off for this compile, which leaves the planner's behaviour
    /// byte-identical to before.
    /// </para>
    /// </summary>
    internal static IReadOnlySet<int> BuildPlateBearingSpanIndices(
        VideoAnalysisArtifact artifact,
        IReadOnlyList<ResolvedSpan> spans)
    {
        var plateSpans = new HashSet<int>();
        if (artifact.InsertRegions is not { Count: > 0 })
            return plateSpans;

        for (int i = 0; i < spans.Count; i++)
        {
            ResolvedSpan span = spans[i];
            foreach (VideoInsertRegionTrack region in artifact.InsertRegions)
            {
                if (region.SourceIndex != span.SourceIndex)
                    continue;

                // Half-open overlap on the span's own source clock, matching how every other
                // window in this executor is compared.
                if (region.EndSec <= span.SnappedStart || region.StartSec >= span.SnappedEnd)
                    continue;

                plateSpans.Add(i);
                break;
            }
        }

        return plateSpans;
    }

    /// <summary>
    /// Intersects a source-timeline <c>[startSec, endSec)</c> window (a placement's window,
    /// possibly duration-extended) with the kept spans and maps the surviving portion to the
    /// output timeline. Returns <c>null</c> if the window is entirely cut away; otherwise the
    /// (possibly-clipped) output-timeline window. A window straddling a cut boundary is clipped
    /// to only its kept portion(s) — specifically, to the FIRST kept portion it overlaps, since a
    /// single on-screen overlay cannot span a gap in the output video.
    /// </summary>
    /// <param name="sourceIndex">Multi-source addition — see <see cref="MapSourceToOutputSec"/>'s doc comment; defaults to 0.</param>
    internal static (double Start, double End)? MapSourceWindowToOutput(
        IReadOnlyList<ResolvedSpan> spans, double startSec, double endSec, int sourceIndex = 0) =>
        OutputTimeline.Build(spans, BuildHardCutSeamsForFallback(spans.Count)).MapWindowToOutput(startSec, endSec, sourceIndex);

    /// <summary>
    /// An all-<see cref="SeamTreatment.HardCut"/>, zero-overlap seam list for <paramref name="spanCount"/>
    /// spans — what <see cref="OutputTimeline.Build"/> needs when there is no real
    /// <see cref="SeamPlan"/> list to hand it (the pre-Cut-transitions
    /// <see cref="MapSourceToOutputSec"/>/<see cref="MapSourceWindowToOutput"/> static entry points,
    /// and the "transition planning failed unexpectedly" fallback in <see cref="ExecuteAsync"/>).
    /// Produces byte-identical output-timeline math to the pre-Cut-transitions implementation these
    /// two methods used to have inline — see <see cref="OutputTimeline.Build"/>'s own doc comment.
    /// </summary>
    internal static IReadOnlyList<SeamPlan> BuildHardCutSeamsForFallback(int spanCount)
    {
        int seamCount = Math.Max(0, spanCount - 1);
        var seams = new List<SeamPlan>(seamCount);
        for (int i = 0; i < seamCount; i++)
            seams.Add(new SeamPlan(i, SeamTreatment.HardCut, 0, 0, "", 0, "fallback:hardCut"));
        return seams;
    }

    /// <summary>The most silence-trim Mute ranges one run applies across all its sources, bounding the one audio expression.</summary>
    internal const int MaxSilenceMuteRanges = SilenceTrimmer.MaxGapsPerSource;

    /// <summary>Whether the run-wide Mute range count is over <see cref="MaxSilenceMuteRanges"/>.</summary>
    internal static bool SilenceTrimMuteRangesExceedRunLimit(int muteRangeCount) =>
        muteRangeCount > MaxSilenceMuteRanges;

    /// <summary>One analysis silence gap as the shared planner's <see cref="ISilenceGap"/>.</summary>
    private readonly record struct SourceGap(double StartSec, double EndSec) : ISilenceGap;

    /// <summary>A kept span with the source-time Remove ranges cut out of it, in order.</summary>
    private static IEnumerable<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> SubtractSilenceRanges(
        double start,
        double end,
        int sourceIndex,
        IReadOnlyList<string> originIds,
        IReadOnlyDictionary<int, List<(double Start, double End)>> removalsBySource)
    {
        if (!removalsBySource.TryGetValue(sourceIndex, out List<(double Start, double End)>? ranges))
        {
            yield return (start, end, sourceIndex, originIds);
            yield break;
        }

        double cursor = start;
        foreach ((double rangeStart, double rangeEnd) in ranges.OrderBy(r => r.Start))
        {
            if (rangeEnd <= cursor + AdjacencyEpsilonSec)
                continue;
            if (rangeStart >= end - AdjacencyEpsilonSec)
                break;
            double cutStart = Math.Max(rangeStart, cursor);
            if (cutStart > cursor + AdjacencyEpsilonSec)
                yield return (cursor, cutStart, sourceIndex, originIds);
            cursor = Math.Max(cursor, Math.Min(rangeEnd, end));
            if (cursor >= end - AdjacencyEpsilonSec)
                yield break;
        }

        if (cursor < end - AdjacencyEpsilonSec)
            yield return (cursor, end, sourceIndex, originIds);
    }

    // ---------------------------------------------------------------------
    // Generated seam bridges — real interleaving. A SeamBridge clip is spliced BETWEEN two beats
    // of the program, immediately before its anchor starts, rather than painted over picture the
    // way a cutaway is. That is what "interleave generated clips with the composition" means:
    // a cutaway over a designed scene hides the very product UI the scene exists to show.
    //
    // A bridge becomes a span of its own SYNTHETIC source (an extra VideoAnalysisSourceInfo past
    // every analysed source), so nothing downstream needs to know it exists: the output timeline,
    // seams, overlay/SFX anchoring, music length and the program fade all already work in terms of
    // source-indexed spans. Bridges are picture only — the generated clip's own audio never
    // plays — and fill the canvas (cover + centre-crop), never letterboxed.
    // ---------------------------------------------------------------------

    /// <summary>One seam bridge ready to splice: downloaded, normalized, probed, given its own source index.</summary>
    internal sealed record ResolvedSeamBridge(
        string ClipId,
        string AnchorId,
        int SourceIndex,
        string StorageKey,
        string LocalPath,
        double DurationSec,
        VideoAnalysisMedia Media);

    /// <summary>A bridge that resolved but could not be placed in the cut (its anchor was cut away).</summary>
    internal sealed record SeamBridgeDrop(string ClipId, string Reason);

    /// <summary>The bridges of one compile, plus every bridge that was not applied and why.</summary>
    internal sealed record SeamBridgeSplice(
        IReadOnlyList<ResolvedSeamBridge> Bridges,
        IReadOnlyList<DroppedGeneratedClip> Dropped)
    {
        public static readonly SeamBridgeSplice None = new([], []);

        public IReadOnlySet<int> SourceIndices { get; } = Bridges.Select(b => b.SourceIndex).ToHashSet();

        public IReadOnlyDictionary<int, string> LocalPathBySource { get; } =
            Bridges.ToDictionary(b => b.SourceIndex, b => b.LocalPath);

        /// <summary>This splice minus the bridges <see cref="SpliceSeamBridges"/> could not place.</summary>
        public SeamBridgeSplice WithoutUnplaced(IReadOnlyList<SeamBridgeDrop> unplaced)
        {
            if (unplaced.Count == 0)
                return this;

            HashSet<string> unplacedIds = unplaced.Select(u => u.ClipId).ToHashSet(StringComparer.Ordinal);
            return new SeamBridgeSplice(
                Bridges.Where(b => !unplacedIds.Contains(b.ClipId)).ToList(),
                Dropped.Concat(unplaced.Select(u => new DroppedGeneratedClip(u.ClipId, PurposeSeamBridge, u.Reason))).ToList());
        }
    }

    /// <summary>
    /// The source moments the compile's own event features already own: every event named by <c>EventMoves</c>, <c>FlashCues</c>
    /// or <c>SpeedRamps</c> that is a source event. Dynamics leaves a moment within its min gap of these alone
    /// (<c>event_move_owns_moment</c>); the features stay independent and are not rewritten. Pure.
    /// </summary>
    internal static IReadOnlyList<(int SourceIndex, double Sec)> EventOwnedMoments(RunTimelineStepConfig config, VideoAnalysisArtifact artifact)
    {
        IEnumerable<string> ids = (config.EventMoves ?? []).Select(m => m.EventId)
            .Concat((config.FlashCues ?? []).Select(f => f.EventId))
            .Concat((config.SpeedRamps ?? []).Select(r => r.EventId));
        var moments = new List<(int, double)>();
        foreach (string id in ids.Distinct(StringComparer.Ordinal))
            if (ReelBolt.WorkflowEngine.Services.Video.Events.VideoEventOffers.Find(artifact, id) is { SourceIndex: { } src } ev)
                moments.Add((src, ev.ContentSec));
        return moments;
    }

    /// <summary>
    /// Merges the story editor's dynamics entries with a DynamicsPlanner's: the plan's entries come first, and an editor entry on an
    /// identical anchor and effect (ids ordinal, the effect word case-insensitive) is dropped, so the plan wins. Pure; null lists read as empty.
    /// </summary>
    internal static List<DynamicsEntryOutput> MergeDynamicsEntries(IReadOnlyList<DynamicsEntryOutput>? editor, IReadOnlyList<DynamicsEntryOutput>? plan)
    {
        static (string Anchor, string Effect) Key(DynamicsEntryOutput e) =>
            ((e.AnchorId ?? string.Empty).Trim(), (e.Effect ?? string.Empty).Trim().ToLowerInvariant());

        List<DynamicsEntryOutput> planned = (plan ?? []).Where(e => e is not null).ToList();
        HashSet<(string, string)> taken = planned.Select(Key).ToHashSet();
        List<DynamicsEntryOutput> merged = [.. planned];
        merged.AddRange((editor ?? []).Where(e => e is not null && !taken.Contains(Key(e))));
        return merged;
    }

    /// <summary>Resolves the DynamicsPlan reference and merges it; the node records how it went (never throws for a bad plan).</summary>
    internal static (List<DynamicsEntryOutput> Merged, JsonObject Node) ApplyDynamicsPlan(
        StepExecutionContext context, ExtractInputRef planRef, List<DynamicsEntryOutput>? editorEntries, ILogger logger)
    {
        var node = new JsonObject { ["configured"] = true, ["applied"] = false };
        List<DynamicsEntryOutput> unchanged = editorEntries ?? [];
        (string? planJson, string? planError) = ResolveDecisionJson(context, planRef, "DynamicsPlan");
        if (planJson is null)
        {
            logger.LogInformation("Run timeline step {StepOrder}: DynamicsPlan unresolved: {Error}", context.Step.StepOrder, planError);
            node["reason"] = "plan_unresolved";
            return (unchanged, node);
        }

        DynamicsPlanOutput? plan = null;
        try
        {
            plan = DeserializeWithQuoteFallback<DynamicsPlanOutput>(planJson, DecisionJsonOptions);
        }
        catch (JsonException ex)
        {
            logger.LogInformation(ex, "Run timeline step {StepOrder}: DynamicsPlan is not valid JSON.", context.Step.StepOrder);
        }

        if (plan is null)
        {
            node["reason"] = "plan_invalid_json";
            return (unchanged, node);
        }

        List<DynamicsEntryOutput> merged = MergeDynamicsEntries(editorEntries, plan.Dynamics);
        node["applied"] = true;
        node["planEntries"] = plan.Dynamics?.Count ?? 0;
        node["editorEntries"] = unchanged.Count;
        node["mergedEntries"] = merged.Count;
        if (merged.Count == 0)
            node["reason"] = "empty_plan";
        return (merged, node);
    }

    /// <summary>
    /// The ids the agent named as the other side of a BeatAlternate/StrobeCut that are not offered shot ids (so they can only be
    /// generated clips), distinct, in the order named. Pure.
    /// </summary>
    internal static IReadOnlyList<string> AlternationClipIds(IReadOnlyList<DynamicsEntryOutput>? entries, Func<string, bool> isOfferedId)
    {
        var ids = new List<string>();
        foreach (DynamicsEntryOutput? e in entries ?? [])
        {
            string effect = (e?.Effect ?? "").Trim();
            if (!effect.Equals("BeatAlternate", StringComparison.OrdinalIgnoreCase) && !effect.Equals("StrobeCut", StringComparison.OrdinalIgnoreCase))
                continue;
            string id = (e!.OtherId ?? "").Trim();
            if (id.Length > 0 && !isOfferedId(id) && !ids.Contains(id, StringComparer.Ordinal))
                ids.Add(id);
        }

        return ids;
    }

    /// <summary>
    /// Resolves the generated clips (by clip id, after the take selection) named as an alternation side: downloaded, normalized,
    /// probed, one source index each from <paramref name="firstSourceIndex"/>. Soft: a clip that is not in the manifest, not selected,
    /// not delivered or unusable is simply not offered, and the entry naming it is dropped by the planner as an unknown id.
    /// </summary>
    private async Task<IReadOnlyList<ResolvedSeamBridge>> ResolveAlternationClipsAsync(
        StepExecutionContext context, RunTimelineStepConfig config, IMediaWorkspace workspace,
        IReadOnlyList<string> wantedClipIds, int firstSourceIndex, CancellationToken ct)
    {
        var resolved = new List<ResolvedSeamBridge>();
        JsonArray? clips = await TryLoadGeneratedClipManifestAsync(context, config, workspace, ct);
        if (clips is null)
            return resolved;

        TakeSelectionFilter? takeFilter = config.TakeSelection is null ? null : ResolveTakeSelectionFilter(context, config.TakeSelection).Filter;
        int ordinal = 0;
        foreach (JsonNode? node in clips)
        {
            ordinal++;
            if (node is not JsonObject clip || clip["clipId"]?.GetValue<string>() is not { Length: > 0 } clipId || !wantedClipIds.Contains(clipId, StringComparer.Ordinal))
                continue;
            // Only the picture purposes can be a side of an alternation, never more than MaxGeneratedClips of them, and only from the
            // generate step's own upload root: the same gates every other generated placement passes.
            string purpose = clip["purpose"]?.GetValue<string>()?.Trim().ToLowerInvariant() ?? string.Empty;
            if (purpose is not (PurposeCutaway or PurposeColdOpen or PurposeEndCard) || resolved.Count >= Math.Max(0, config.MaxGeneratedClips))
                continue;
            string? storageKey = clip["storageKey"]?.GetValue<string>()?.Trim();
            if (!string.Equals(clip["status"]?.GetValue<string>(), "succeeded", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(storageKey))
                continue;
            if (!storageKey.StartsWith(GeneratedClipKeyPrefix(context.Execution.ProjectId), StringComparison.Ordinal) ||
                storageKey.Contains("..", StringComparison.Ordinal) ||
                !AllowedGeneratedClipExtensions.Contains(Path.GetExtension(storageKey)))
                continue;
            if (takeFilter is not null && !takeFilter.Admits(clip, clipId, out _))
                continue;
            (string? local, string? virtualPath, _) = await DownloadAndNormalizeGeneratedClipAsync(context, workspace, clipId, ordinal, storageKey, ct);
            if (local is null)
                continue;
            try
            {
                MediaProbeResult probe = await _mediaProbe.ProbeAsync(workspace, virtualPath!, ct);
                if (probe.DurationSec <= 0 || probe.VideoCodec is null || probe.FpsNum <= 0 || probe.FpsDen <= 0)
                    continue;
                resolved.Add(new ResolvedSeamBridge(clipId, string.Empty, firstSourceIndex + resolved.Count, storageKey, local, probe.DurationSec,
                    new VideoAnalysisMedia(probe.DurationSec, probe.FpsNum, probe.FpsDen, probe.Width, probe.Height)));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Run timeline step {StepOrder}: alternation clip {ClipId} could not be probed.", context.Step.StepOrder, clipId);
            }
        }

        return resolved;
    }

    /// <summary>
    /// Resolves every <c>SeamBridge</c> clip in the generated-clip manifest: anchor offered and
    /// known, clip available, downloaded, normalized and probed. Soft-failure only, per clip —
    /// exactly like every other generated placement. Placement in the cut is
    /// <see cref="SpliceSeamBridges"/>'s job.
    /// </summary>
    private async Task<SeamBridgeSplice> ResolveSeamBridgesAsync(
        StepExecutionContext context,
        RunTimelineStepConfig config,
        VideoAnalysisArtifact artifact,
        IMediaWorkspace workspace,
        HashSet<string> offeredIdSet,
        Dictionary<string, (double Start, double End, int SourceIndex)> idTimes,
        CancellationToken ct)
    {
        JsonArray? clipsArray = await TryLoadGeneratedClipManifestAsync(context, config, workspace, ct);
        if (clipsArray is null)
            return SeamBridgeSplice.None;

        double maxBridgeSec = Math.Max(0.5, config.MaxSeamBridgeMs / 1000.0);
        int maxGeneratedClips = Math.Max(0, config.MaxGeneratedClips);
        int nextSourceIndex = Math.Max(
            artifact.Sources is { Count: > 0 } existing ? existing.Max(src => src.SourceIndex) : 0,
            artifact.Shots.Count > 0 ? artifact.Shots.Max(sh => sh.SourceIndex) : 0) + 1;

        var bridges = new List<ResolvedSeamBridge>();
        var dropped = new List<DroppedGeneratedClip>();
        int clipOrdinal = 0;

        foreach (JsonNode? clipNode in clipsArray)
        {
            clipOrdinal++;
            if (clipNode is not JsonObject clipObject ||
                clipObject["purpose"]?.GetValue<string>()?.Trim().ToLowerInvariant() != PurposeSeamBridge)
            {
                continue;
            }

            string clipId = clipObject["clipId"]?.GetValue<string>() is { Length: > 0 } id ? id : $"#{clipOrdinal}";

            if (bridges.Count >= maxGeneratedClips)
            {
                dropped.Add(new DroppedGeneratedClip(clipId, PurposeSeamBridge, "max_generated_clips_exceeded"));
                continue;
            }

            string? anchorId = clipObject["anchor"]?.GetValue<string>()?.Trim();
            if (string.IsNullOrEmpty(anchorId) || !offeredIdSet.Contains(anchorId) || !idTimes.ContainsKey(anchorId))
            {
                dropped.Add(new DroppedGeneratedClip(clipId, PurposeSeamBridge, "anchor_not_in_output"));
                continue;
            }

            string? status = clipObject["status"]?.GetValue<string>();
            string? storageKey = clipObject["storageKey"]?.GetValue<string>();
            if (!string.Equals(status, "succeeded", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(storageKey))
            {
                dropped.Add(new DroppedGeneratedClip(clipId, PurposeSeamBridge, "clip_not_available"));
                continue;
            }

            (string? localClipPath, string? clipVirtualPath, string? usableReason) =
                await DownloadAndNormalizeGeneratedClipAsync(context, workspace, clipId, clipOrdinal, storageKey, ct);
            if (localClipPath is null)
            {
                dropped.Add(new DroppedGeneratedClip(clipId, PurposeSeamBridge, usableReason!));
                continue;
            }

            MediaProbeResult probe;
            try
            {
                probe = await _mediaProbe.ProbeAsync(workspace, clipVirtualPath!, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex,
                    "Run timeline step {StepOrder}: seam bridge {ClipId} could not be probed; dropping it.",
                    context.Step.StepOrder, clipId);
                dropped.Add(new DroppedGeneratedClip(clipId, PurposeSeamBridge, "clip_unusable"));
                continue;
            }

            if (probe.DurationSec <= 0 || probe.VideoCodec is null || probe.FpsNum <= 0 || probe.FpsDen <= 0)
            {
                dropped.Add(new DroppedGeneratedClip(clipId, PurposeSeamBridge, "clip_unusable"));
                continue;
            }

            // A bridge is a beat of punctuation between two scenes, not a scene: at most
            // MaxSeamBridgeMs of it plays, from its first frame.
            double durationSec = Math.Min(probe.DurationSec, maxBridgeSec);
            bridges.Add(new ResolvedSeamBridge(
                clipId, anchorId, nextSourceIndex++, storageKey, localClipPath, durationSec,
                new VideoAnalysisMedia(probe.DurationSec, probe.FpsNum, probe.FpsDen, probe.Width, probe.Height)));
        }

        if (bridges.Count > 0 || dropped.Count > 0)
        {
            _logger.LogInformation(
                "Run timeline step {StepOrder}: {Bridges} seam bridge(s) resolved, {Dropped} dropped.",
                context.Step.StepOrder, bridges.Count, dropped.Count);
        }

        return new SeamBridgeSplice(bridges, dropped);
    }

    /// <summary>
    /// Splices each bridge into <paramref name="spans"/> immediately before the moment its anchor
    /// starts, splitting the kept span that contains that moment when the anchor falls inside it
    /// (a whole-source compile keeps the entire source as ONE span). Bridges sharing an anchor play
    /// in manifest order. A bridge whose anchor start was cut away is returned as unplaced. Pure.
    /// </summary>
    internal static (List<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> Spans, List<SeamBridgeDrop> Unplaced)
        SpliceSeamBridges(
            IReadOnlyList<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> spans,
            IReadOnlyList<ResolvedSeamBridge> bridges,
            IReadOnlyDictionary<string, (double Start, double End, int SourceIndex)> idTimes,
            double startToleranceSec = 0)
    {
        var result = spans.ToList();
        var unplaced = new List<SeamBridgeDrop>();

        foreach (ResolvedSeamBridge bridge in bridges)
        {
            (double anchorStart, _, int anchorSource) = idTimes[bridge.AnchorId];

            // A kept run that BEGINS at the anchor (allowing for cut padding) is the bridge's
            // place: it goes right before that run. Only when no run begins there is the run that
            // contains the anchor split — never a neighbouring run that merely reaches past it
            // because it was padded, which would leave a sliver of the anchor before the bridge.
            int hostIndex = result.FindIndex(sp =>
                sp.SourceIndex == anchorSource &&
                Math.Abs(sp.Start - anchorStart) <= Math.Max(startToleranceSec, AdjacencyEpsilonSec) &&
                !IsBridgeSpan(sp, bridges));
            if (hostIndex >= 0)
            {
                result.Insert(hostIndex, (0.0, bridge.DurationSec, bridge.SourceIndex, (IReadOnlyList<string>)new[] { bridge.ClipId }));
                continue;
            }

            hostIndex = result.FindIndex(sp =>
                sp.SourceIndex == anchorSource &&
                sp.Start - AdjacencyEpsilonSec <= anchorStart &&
                anchorStart < sp.End - AdjacencyEpsilonSec);
            if (hostIndex < 0)
            {
                unplaced.Add(new SeamBridgeDrop(bridge.ClipId, "anchor_not_in_output"));
                continue;
            }

            var host = result[hostIndex];
            var bridgeSpan = (Start: 0.0, End: bridge.DurationSec, bridge.SourceIndex, OriginIds: (IReadOnlyList<string>)new[] { bridge.ClipId });

            if (anchorStart <= host.Start + AdjacencyEpsilonSec)
            {
                result.Insert(hostIndex, bridgeSpan);
                continue;
            }

            // The anchor starts inside this kept span: split it there.
            result[hostIndex] = (host.Start, anchorStart, host.SourceIndex, host.OriginIds);
            result.Insert(hostIndex + 1, bridgeSpan);
            result.Insert(hostIndex + 2, (anchorStart, host.End, host.SourceIndex, (IReadOnlyList<string>)new[] { bridge.AnchorId }));
        }

        return (result, unplaced);
    }

    private static bool IsBridgeSpan(
        (double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds) span,
        IReadOnlyList<ResolvedSeamBridge> bridges) =>
        bridges.Any(b => b.SourceIndex == span.SourceIndex);
}
