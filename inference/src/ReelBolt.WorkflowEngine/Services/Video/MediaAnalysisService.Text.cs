using Microsoft.Extensions.Options;
using ReelBolt.Shared.Analysis;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Inference;
using ReelBolt.Shared.IntegrationEvents;

namespace ReelBolt.WorkflowEngine.Services.Video;

/// <summary>What a text run must prove before it asks a model anything: the run's organization and pricing, and how many calls were held.</summary>
public sealed record TextReadGrant(ShotCaptionRun? Run, int? HeldCalls);

/// <summary>One stretch of film in which one piece of text stays on screen, with its edges placed.</summary>
public sealed record TextSegment(
    int Index, TextTrack Track, int StartFrame, int EndFrame, int PrecisionFrames, OnScreenTextBox Box, int RepresentativeFrame);

/// <summary>
/// The <c>text</c> screening kind: the words burned into the picture of one file. A deterministic pass finds where text appears,
/// changes and disappears (one decode at 640 px on the long side and 4 samples a second, then the frames around each edge at full rate);
/// the crops of one frame per segment are tiled into numbered sheets and read by the Vision model, one call per sheet. METERED like the
/// shot captions: it asks nothing of a model unless the run proves what it is about to spend is what was priced and held.
/// </summary>
public sealed class OnScreenTextProducer : IScreeningProducer
{
    /// <summary>The longest source the pass takes: at 4 samples a second the coarse decode is 2400 pictures of at most 640 x 360 (about 550 MB of scratch).</summary>
    public const int MaxSourceSeconds = 600;

    /// <summary>The most segments read per file; the rest are reported as not read. At 8 crops a sheet it is at most 10 Vision calls.</summary>
    public const int MaxSegmentsRead = 80;

    public const string RefusedNotPriced = "Picture text was not priced for this request, so nothing ran. You were not charged.";
    public const string RefusedNoOrganization = "Picture text needs a workspace, so nothing ran. You were not charged.";
    public const string RefusedNoTenancy = "Picture text could not be tied to your workspace, so nothing ran. You were not charged.";
    public const string RefusedProviderChanged = "The picture text model changed since it was priced, so nothing ran. You were not charged.";
    public const string RefusedUnheld = "The picture text model is charged and no credits were held for it, so nothing ran. You were not charged.";
    public const string RefusedNoCalls = "No picture text calls were held for this request, so nothing ran. You were not charged.";
    public const string NoVisionProvider = "Picture text isn't set up for this workspace yet.";

    private const int CellBatch = 150;

    private readonly IVideoToolRunner _runner;
    private readonly IInferenceProviderResolver _providers;
    private readonly ITextSheetReader _reader;
    private readonly VideoEditingOptions _options;
    private readonly ILogger _logger;

    public OnScreenTextProducer(
        IVideoToolRunner runner, IInferenceProviderResolver providers, IChatClientFactory chatClients,
        IOptions<VideoEditingOptions> options, ILoggerFactory loggers)
        : this(runner, providers, new ChatTextSheetReader(chatClients, loggers.CreateLogger<ChatTextSheetReader>()), options.Value, loggers.CreateLogger<OnScreenTextProducer>())
    {
    }

    internal OnScreenTextProducer(
        IVideoToolRunner runner, IInferenceProviderResolver providers, ITextSheetReader reader, VideoEditingOptions options, ILogger logger)
    {
        _runner = runner;
        _providers = providers;
        _reader = reader;
        _options = options;
        _logger = logger;
    }

    public string Kind => MediaAnalysisKinds.Text;

    public Task<MediaAnalysisKindOutcome> RunAsync(ScreeningRun run, CancellationToken ct) =>
        RunAsync(run, new TextReadGrant(null, null), ct);

    internal async Task<MediaAnalysisKindOutcome> RunAsync(ScreeningRun run, TextReadGrant grant, CancellationToken ct)
    {
        MediaProbeResult source = run.Source;
        if (source.Width <= 0 || source.Height <= 0 || string.IsNullOrWhiteSpace(source.VideoCodec))
            return new(Kind, false, null, null, MediaAnalysisService.NoVideo, null, false, NotApplicable: true);
        if (!double.IsFinite(source.DurationSec) || source.DurationSec <= 0 || source.DurationSec > MaxSourceSeconds)
            return Fail(OnScreenTextCodes.SourceTooLong);
        double fps = source.FpsDen > 0 ? source.FpsNum / (double)source.FpsDen : 0;
        if (!(fps > 0))
            return Fail(MediaAnalysisService.Generic);

        if (grant.Run?.Pricing is not { } pricing) return Fail(RefusedNotPriced);
        if (grant.Run.OrganizationId == Guid.Empty) return Fail(RefusedNoOrganization);
        if (grant.Run.AmbientOrganizationId != grant.Run.OrganizationId) return Fail(RefusedNoTenancy);
        int allowedCalls = ShotCaptionLimits.CallsAllowed(grant.HeldCalls);
        if (allowedCalls == 0) return Fail(RefusedNoCalls);
        ResolvedInferenceProvider? provider = await ResolveAsync(ct).ConfigureAwait(false);
        if (provider is null) return Fail(NoVisionProvider);
        if (provider.ProviderId != pricing.ProviderId || !string.Equals(provider.ModelName, pricing.ModelName, StringComparison.Ordinal))
            return Fail(RefusedProviderChanged);
        if (pricing.BillingEnabled && provider.IsPlatformManaged && !pricing.HoldTaken)
            return Fail(RefusedUnheld);

        string scratch = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(run.LocalPath))!, "analysis-text-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(scratch);
        try
        {
            return await MeasureAndReadAsync(run, fps, provider, allowedCalls, scratch, ct).ConfigureAwait(false);
        }
        finally
        {
            try
            {
                Directory.Delete(scratch, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Could not remove the scratch folder of a picture text pass");
            }
        }
    }

    private MediaAnalysisKindOutcome Fail(string reason) => new(Kind, false, null, null, reason, null, false);

    private async Task<ResolvedInferenceProvider?> ResolveAsync(CancellationToken ct)
    {
        try
        {
            return await _providers.ResolveVisionAsync(null, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Vision provider resolution failed");
            return null;
        }
    }

    private async Task<MediaAnalysisKindOutcome> MeasureAndReadAsync(
        ScreeningRun run, double fps, ResolvedInferenceProvider provider, int allowedCalls, string scratch, CancellationToken ct)
    {
        MediaProbeResult source = run.Source;
        TextMeasure measure = await MeasureAsync(run.LocalPath, source, scratch, ct).ConfigureAwait(false);
        if (measure.Samples == 0)
            return Fail(OnScreenTextCodes.NoFrames);
        IReadOnlyList<TextSegment> segments = measure.Segments;
        int step = measure.Step;

        List<AnalysisTextItem> read = [];
        HashSet<int> answered = [];
        if (segments.Count > 0)
            await ReadSegmentsAsync(run, segments, fps, provider, allowedCalls, scratch, read, answered, ct).ConfigureAwait(false);
        if (segments.Count > 0 && answered.Count == 0)
            return Fail(OnScreenTextCodes.NoReading);

        IReadOnlyList<AnalysisTextItem> items = OnScreenTextResultBuilder.MergeIdenticalNeighbours(read);
        IReadOnlyList<AnalysisTextNotRead> notRead = NotReadRanges(segments, answered, fps);
        AnalysisTextSummary summary = OnScreenTextResultBuilder.Summarise(
            items, segments.Count, answered.Count, notRead, source.DurationSec, fps / step, OnScreenTextTuning.MinSegmentSec(fps, step), step);
        return new(
            Kind, true, MediaAnalysisJson.Serialize(new AnalysisTextResult(items, summary)), MediaAnalysisJson.Serialize(summary), null, null, false);
    }

    internal sealed record TextMeasure(IReadOnlyList<TextSegment> Segments, int Samples, int Step, double Fps, int Width, int Height);

    internal async Task<TextMeasure> MeasureAsync(string input, MediaProbeResult source, string scratch, CancellationToken ct)
    {
        double fps = source.FpsNum / (double)source.FpsDen;
        (int width, int height) = OnScreenTextTuning.DecodedSize(source.Width, source.Height);
        int step = OnScreenTextTuning.StepFrames(fps);
        (IReadOnlyList<TextTrack> tracks, int samples) = await FindTracksAsync(input, scratch, source.DurationSec, fps, step, width, height, ct).ConfigureAwait(false);
        IReadOnlyList<TextSegment> segments = samples == 0
            ? []
            : await PlaceEdgesAsync(input, scratch, tracks, samples, step, width, height, ct).ConfigureAwait(false);
        return new TextMeasure(segments, samples, step, fps, width, height);
    }

    private async Task<(IReadOnlyList<TextTrack> Tracks, int Samples)> FindTracksAsync(
        string input, string scratch, double durationSec, double fps, int step, int width, int height, CancellationToken ct)
    {
        string raw = Path.Combine(scratch, "coarse.gray");
        long maxSamples = (long)Math.Ceiling(durationSec * fps / step) + 2;
        VideoToolResult result = await _runner.RunFfmpegAsync(
            TextFfmpegArgs.CoarseSamples(input, raw, step, width, height, maxSamples, _options.FfmpegThreads),
            SourceTimeoutPolicy.Analyze(_options), ct).ConfigureAwait(false);
        if (!result.Succeeded || !File.Exists(raw))
            return ([], 0);

        OnScreenTextTracker tracker = new(width, height);
        using RawFrameReader frames = new(raw, width * height);
        while (frames.Next() is { } frame)
        {
            ct.ThrowIfCancellationRequested();
            tracker.Push(frame);
        }

        return (tracker.Finish(), tracker.Samples);
    }

    private async Task<IReadOnlyList<TextSegment>> PlaceEdgesAsync(
        string input, string scratch, IReadOnlyList<TextTrack> tracks, int samples, int step, int width, int height, CancellationToken ct)
    {
        int[] starts = new int[tracks.Count];
        int[] ends = new int[tracks.Count];
        int[] startPrecision = new int[tracks.Count];
        int[] endPrecision = new int[tracks.Count];
        List<(FrameWindow Window, int Track, bool IsStart)> edges = [];
        for (int t = 0; t < tracks.Count; t++)
        {
            TextTrack track = tracks[t];
            starts[t] = track.StartSample * step;
            ends[t] = track.EndSample * step;
            startPrecision[t] = track.StartSample == 0 || step == 1 ? 1 : step;
            endPrecision[t] = step == 1 && track.EndSample < samples - 1 ? 1 : step;
            (FrameWindow? start, FrameWindow? end) = OnScreenTextRefiner.WindowsOf(track, step, samples);
            if (start is not null)
                edges.Add((start, t, true));
            if (end is not null)
                edges.Add((end, t, false));
        }

        IReadOnlyList<FrameWindow> windows = OnScreenTextRefiner.Merge(edges.Select(e => e.Window));
        for (int offset = 0; offset < windows.Count; offset += CellBatch)
        {
            List<FrameWindow> batch = windows.Skip(offset).Take(CellBatch).ToList();
            string raw = Path.Combine(scratch, $"edges-{offset}.gray");
            long maxFrames = batch.Sum(w => w.Last is { } last ? last - w.First + 1L : step);
            VideoToolResult result = await _runner.RunFfmpegAsync(
                TextFfmpegArgs.Windows(input, raw, OnScreenTextRefiner.SelectExpression(batch), width, height, maxFrames, _options.FfmpegThreads),
                SourceTimeoutPolicy.Analyze(_options), ct).ConfigureAwait(false);
            if (!result.Succeeded || !File.Exists(raw))
            {
                _logger.LogWarning("The full-rate frames around the text edges could not be decoded; those edges keep the coarse precision");
                continue;
            }

            using RawFrameReader frames = new(raw, width * height);
            Dictionary<int, byte[]> decoded = [];
            foreach (FrameWindow window in batch)
            {
                ct.ThrowIfCancellationRequested();
                decoded.Clear();
                int frame = window.First;
                while ((window.Last is null || frame <= window.Last) && frames.Next() is { } picture)
                    decoded[frame++] = picture;
                bool complete = window.Last is null || decoded.Count == window.Last - window.First + 1;
                if (!complete)
                    continue;
                foreach ((FrameWindow edge, int t, bool isStart) in edges.Where(e => Inside(e.Window, window)))
                {
                    TextTrack track = tracks[t];
                    if (isStart)
                    {
                        starts[t] = OnScreenTextRefiner.StartFrame(track.StartSample * step, decoded, step, width, height, track.FirstStrokes);
                        startPrecision[t] = 1;
                    }
                    else
                    {
                        ends[t] = OnScreenTextRefiner.EndFrame(track.EndSample * step, decoded, step, width, height, track.LastStrokes, edge.Last is null);
                        endPrecision[t] = 1;
                    }
                }
            }
        }

        List<TextSegment> segments = [];
        for (int t = 0; t < tracks.Count; t++)
        {
            TextTrack track = tracks[t];
            OnScreenTextBox box = OnScreenTextResultBuilder.Rounded(new OnScreenTextBox(
                track.X / (double)width, track.Y / (double)height, track.Width / (double)width, track.Height / (double)height));
            segments.Add(new TextSegment(0, track, starts[t], Math.Max(starts[t], ends[t]), Math.Max(startPrecision[t], endPrecision[t]), box, track.RepresentativeSample * step));
        }

        return segments.OrderBy(s => s.StartFrame).ThenBy(s => s.Box.Y).ThenBy(s => s.Box.X).Select((s, i) => s with { Index = i }).ToList();
    }

    private static bool Inside(FrameWindow edge, FrameWindow merged) =>
        edge.First >= merged.First && (merged.Last is null || (edge.Last is { } last && last <= merged.Last));

    private async Task ReadSegmentsAsync(
        ScreeningRun run, IReadOnlyList<TextSegment> segments, double fps, ResolvedInferenceProvider provider,
        int allowedCalls, string scratch, List<AnalysisTextItem> read, HashSet<int> answered, CancellationToken ct)
    {
        MediaProbeResult source = run.Source;
        List<TextCropSpec> crops = segments.Take(MaxSegmentsRead).Select(s => new TextCropSpec(s.Index, s.RepresentativeFrame, s.Box)).ToList();
        IReadOnlyList<TextSheet> sheets = OnScreenTextSheets.Plan(crops, source.Width, source.Height);
        foreach (TextSheet sheet in sheets.Take(allowedCalls))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                byte[]? jpeg = await RenderSheetAsync(run.LocalPath, scratch, sheet, fps, ct).ConfigureAwait(false);
                if (jpeg is null)
                    continue;
                string raw = await _reader.ReadAsync(provider, jpeg, OnScreenTextAnswers.Prompt(sheet), ct).ConfigureAwait(false);
                IReadOnlyDictionary<int, TextReading> readings = OnScreenTextAnswers.Parse(raw, sheet.Cells.Select(c => c.Number).ToList());
                foreach (TextSheetCell cell in sheet.Cells.Where(c => readings.ContainsKey(c.Number)))
                {
                    TextSegment segment = segments[cell.SegmentIndex];
                    TextReading reading = readings[cell.Number];
                    answered.Add(segment.Index);
                    read.Add(new AnalysisTextItem(
                        string.Empty, Math.Round(segment.StartFrame / fps, 3), Math.Round((segment.EndFrame + 1) / fps, 3), segment.StartFrame, segment.EndFrame,
                        segment.PrecisionFrames, reading.Text, reading.Role, segment.Box, reading.Confidence, OnScreenTextCodes.ReadFromVision));
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Reading picture text sheet {Sheet} failed; its crops are reported as not read", sheet.Index);
            }
        }
    }

    internal async Task<byte[]?> RenderSheetAsync(string input, string scratch, TextSheet sheet, double fps, CancellationToken ct)
    {
        Dictionary<int, byte[]> cells = [];
        foreach (TextSheetCell cell in sheet.Cells)
        {
            string raw = Path.Combine(scratch, $"cell-{cell.Number}.rgb");
            VideoToolResult result = await _runner.RunFfmpegAsync(
                TextFfmpegArgs.Crop(input, raw, (cell.Frame - 0.25) / fps, cell, _options.FfmpegThreads),
                SourceTimeoutPolicy.Analyze(_options), ct).ConfigureAwait(false);
            if (!result.Succeeded || !File.Exists(raw))
                return null;
            byte[] rgb = await File.ReadAllBytesAsync(raw, ct).ConfigureAwait(false);
            File.Delete(raw);
            if (rgb.Length != cell.CellW * cell.CellH * 3)
                return null;
            cells[cell.Number] = rgb;
        }

        string sheetRaw = Path.Combine(scratch, $"sheet-{sheet.Index}.rgb");
        string sheetJpeg = Path.Combine(scratch, $"sheet-{sheet.Index}.jpg");
        await File.WriteAllBytesAsync(sheetRaw, OnScreenTextSheets.Compose(sheet, c => cells[c.Number]), ct).ConfigureAwait(false);
        VideoToolResult encoded = await _runner.RunFfmpegAsync(
            TextFfmpegArgs.Jpeg(sheetRaw, sheetJpeg, sheet.Width, sheet.Height), SourceTimeoutPolicy.Analyze(_options), ct).ConfigureAwait(false);
        return encoded.Succeeded && File.Exists(sheetJpeg) ? await File.ReadAllBytesAsync(sheetJpeg, ct).ConfigureAwait(false) : null;
    }

    private static IReadOnlyList<AnalysisTextNotRead> NotReadRanges(IReadOnlyList<TextSegment> segments, HashSet<int> answered, double fps)
    {
        List<AnalysisTextNotRead> ranges = [];
        List<TextSegment> run = [];
        foreach (TextSegment segment in segments)
        {
            if (answered.Contains(segment.Index))
            {
                Flush(ranges, run, fps);
                run = [];
            }
            else
            {
                run.Add(segment);
            }
        }

        Flush(ranges, run, fps);
        return ranges;
    }

    private static void Flush(List<AnalysisTextNotRead> ranges, List<TextSegment> run, double fps)
    {
        if (run.Count == 0)
            return;
        int start = run.Min(s => s.StartFrame);
        int end = run.Max(s => s.EndFrame);
        ranges.Add(new AnalysisTextNotRead(Math.Round(start / fps, 3), Math.Round((end + 1) / fps, 3), start, end, run.Count));
    }
}
