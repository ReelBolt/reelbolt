using Microsoft.Extensions.Options;
using ReelBolt.Shared.Analysis;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Inference;
using ReelBolt.Shared.IntegrationEvents;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.VideoEvents;
using ReelBolt.WorkflowEngine.Services.Video.Events;

namespace ReelBolt.WorkflowEngine.Services.Video;

/// <summary>What a shot-captions run must prove before it asks a model anything: the request's organization, the organization the provider resolver is actually scoped to, and what the API priced.</summary>
public sealed record ShotCaptionRun(Guid OrganizationId, Guid? AmbientOrganizationId, ShotCaptionPricing? Pricing);

/// <summary>
/// R09.1: runs the analysis kinds on ONE local file. Silence, shots and motion are deterministic ffmpeg (no model call, no
/// credits); the transcript calls the default Transcription provider. Every failure becomes an outcome with a plain
/// sentence, never an exception (except a real cancellation), so one failing kind never costs the others.
/// </summary>
public sealed partial class MediaAnalysisService(
    IMediaProbe probe,
    ISilenceDetector silence,
    IShotDetector shots,
    IVideoToolRunner runner,
    IAudioExtractor audio,
    IInferenceProviderResolver providers,
    ITranscriptionClientFactory transcription,
    IOptions<VideoEditingOptions> options,
    ILogger<MediaAnalysisService> logger,
    IVideoEventDetector? events = null,
    IFrameGridSampler? grids = null,
    IShotCaptioner? captioner = null,
    IKeyframeExtractor? keyframes = null,
    IEnumerable<IScreeningProducer>? screeningProducers = null,
    IOptions<ScreeningOptions>? screening = null)
{
    /// <summary>The detector thresholds the VideoAnalyze defaults use (silence -34 dB / 350 ms, scene 0.30).</summary>
    public const double SilenceThresholdDb = -34.0;
    public const double MinSilenceSeconds = 0.35;
    public const double SceneThreshold = 0.30;

    /// <summary>The visual grid VideoAnalyze's defaults use (2 fps, 32x18, at most 4000 frames).</summary>
    public const double GridSampleFps = 2.0;
    public const int GridWidth = 32;
    public const int GridHeight = 18;
    public const int MaxGridFrames = 4000;

    /// <summary>The shot-caption limits VideoAnalyze's defaults use (<c>MaxCaptionedShots</c> 50, <c>MinCaptionShotSeconds</c> 1.0, <c>KeyframeMaxWidth</c> 512, <c>MaxCaptionChars</c> 320).</summary>
    public const int MaxCaptionedShots = ReelBolt.Shared.Analysis.ShotCaptionLimits.MaxCaptionedShots;
    public const double MinCaptionShotSeconds = ReelBolt.Shared.Analysis.ShotCaptionLimits.MinCaptionShotSeconds;
    public const int CaptionKeyframeWidth = ReelBolt.Shared.Analysis.ShotCaptionLimits.KeyframeMaxWidth;
    public const int MaxCaptionChars = ReelBolt.Shared.Analysis.ShotCaptionLimits.MaxCaptionChars;
    public const long MaxAsrChunkBytes = 5_000_000;
    private const int AsrMaxAttempts = 2;

    private readonly VideoEditingOptions _options = options.Value;

    /// <summary>Plain, user-facing sentences. Never an exception message, a path or a provider name.</summary>
    public const string CouldNotRead = "We couldn't read this file. It may be damaged or not a video or audio file.";
    public const string NoAudio = MediaAnalysisMessages.NoAudio;
    public const string NoVideo = MediaAnalysisMessages.NoVideo;
    public const string NoProvider = "Transcription isn't set up for this workspace yet.";
    public const string TranscriptionFailed = "The transcription service couldn't process this file. You were not charged.";
    public const string NoBeat = "No steady beat was found in this file.";
    public const string RefusedNotPriced = "Picture descriptions were not priced for this request, so nothing ran. You were not charged.";
    public const string RefusedNoOrganization = "Picture descriptions need a workspace, so nothing ran. You were not charged.";
    public const string RefusedNoTenancy = "Picture descriptions could not be tied to your workspace, so nothing ran. You were not charged.";
    public const string RefusedProviderChanged = "The picture description model changed since it was priced, so nothing ran. You were not charged.";
    public const string RefusedUnheld = "The picture description model is charged and no credits were held for it, so nothing ran. You were not charged.";
    public const string NoVisionProvider = "Picture descriptions aren't set up for this workspace yet.";
    public const string NoSubtitleTrack = "This file carries no subtitle track.";
    public const string Generic = "The analysis didn't finish. Try again in a moment.";

    /// <summary>Only the first 20 minutes of a music file are tracked: a full song's grid is far more than enough.</summary>
    public const double MaxBeatSeconds = 1200;

    public async Task<IReadOnlyList<MediaAnalysisKindOutcome>> AnalyseAsync(
        string localPath, IReadOnlyList<string> kinds, string? language, double? heldSeconds, Action<string, int>? progress, CancellationToken ct,
        int? heldCalls = null,
        ShotCaptionRun? captionRun = null)
    {
        MediaProbeResult? source;
        try
        {
            source = await probe.ProbeAsync(localPath, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not probe a file for analysis");
            return kinds.Select(k => Fail(k, CouldNotRead)).ToList();
        }

        using IDisposable timeoutScope = SourceTimeoutPolicy.Begin(
            source.DurationSec, source.Width, source.Height, SourceTimeoutPolicy.SafeLength(localPath),
            fps: SourceTimeoutPolicy.FpsOf(source.FpsNum, source.FpsDen));
        bool hasVideo = source.Width > 0 && source.Height > 0 && !string.IsNullOrWhiteSpace(source.VideoCodec);
        bool hasAudio = !string.IsNullOrWhiteSpace(source.AudioCodec);
        IReadOnlyList<(double StartSec, double EndSec)>? silenceSpans = null;

        List<MediaAnalysisKindOutcome> outcomes = [];
        foreach (string kind in kinds)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Invoke(kind, 0);
            MediaAnalysisKindOutcome outcome;
            try
            {
                switch (kind)
                {
                    case MediaAnalysisKinds.Silence when !hasAudio:
                    case MediaAnalysisKinds.Transcript when !hasAudio:
                    case MediaAnalysisKinds.Beats when !hasAudio:
                        outcome = NotApplicable(kind, NoAudio);
                        break;
                    case MediaAnalysisKinds.ShotLook when !hasVideo:
                    case MediaAnalysisKinds.ShotCaptions when !hasVideo:
                    case MediaAnalysisKinds.Shots when !hasVideo:
                    case MediaAnalysisKinds.Motion when !hasVideo:
                    case MediaAnalysisKinds.Events when !hasVideo:
                        outcome = NotApplicable(kind, NoVideo);
                        break;
                    case MediaAnalysisKinds.Silence:
                        silenceSpans = await silence.DetectAsync(localPath, SilenceThresholdDb, MinSilenceSeconds, source.DurationSec, ct).ConfigureAwait(false);
                        outcome = SilenceOutcome(silenceSpans, source.DurationSec);
                        break;
                    case MediaAnalysisKinds.Shots:
                        outcome = ShotsOutcome(await shots.DetectShotsAsync(localPath, SceneThreshold, source.DurationSec, ct).ConfigureAwait(false));
                        break;
                    case MediaAnalysisKinds.Motion:
                        outcome = await MotionAsync(localPath, ct).ConfigureAwait(false);
                        break;
                    case MediaAnalysisKinds.Events:
                        outcome = await EventsAsync(localPath, source, ct).ConfigureAwait(false);
                        break;
                    case MediaAnalysisKinds.ShotLook:
                        outcome = await ShotLookAsync(localPath, source, ct).ConfigureAwait(false);
                        break;
                    case MediaAnalysisKinds.ShotCaptions:
                        outcome = await ShotCaptionsAsync(localPath, source, heldCalls, captionRun, ct).ConfigureAwait(false);
                        break;
                    case MediaAnalysisKinds.SubtitleTrack:
                        outcome = await SubtitleTrackAsync(localPath, ct).ConfigureAwait(false);
                        break;
                    case MediaAnalysisKinds.Beats:
                        outcome = await BeatsAsync(localPath, source.DurationSec, ct).ConfigureAwait(false);
                        break;
                    case MediaAnalysisKinds.Transcript:
                        silenceSpans ??= await SilenceForChunkingAsync(localPath, source.DurationSec, ct).ConfigureAwait(false);
                        outcome = await TranscriptAsync(localPath, source.DurationSec, heldSeconds, silenceSpans, language, ct).ConfigureAwait(false);
                        break;
                    case var screeningKind when MediaAnalysisKinds.IsScreening(screeningKind):
                        outcome = await ScreeningAsync(screeningKind, localPath, source, ct).ConfigureAwait(false);
                        break;
                    default:
                        outcome = Fail(kind, Generic);
                        break;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Analysis kind {Kind} failed", kind);
                outcome = Fail(kind, Generic);
            }

            outcomes.Add(outcome);
            progress?.Invoke(kind, 100);
        }

        return outcomes;
    }

    private static MediaAnalysisKindOutcome Fail(string kind, string reason) =>
        new(kind, false, null, null, reason, null, false);

    private static MediaAnalysisKindOutcome NotApplicable(string kind, string reason) =>
        new(kind, false, null, null, reason, null, false, NotApplicable: true);

    private static MediaAnalysisKindOutcome SilenceOutcome(IReadOnlyList<(double StartSec, double EndSec)> spans, double durationSec)
    {
        bool truncated = spans.Count > MediaAnalysisJson.MaxItems;
        List<AnalysisRange> ranges = spans.Take(MediaAnalysisJson.MaxItems).Select(s => new AnalysisRange(Round(s.StartSec), Round(s.EndSec))).ToList();
        double total = Round(spans.Sum(s => Math.Max(0, s.EndSec - s.StartSec)));
        return new(MediaAnalysisKinds.Silence, true,
            MediaAnalysisJson.Serialize(new AnalysisSilenceResult(durationSec > 0 ? Round(durationSec) : null, ranges, truncated)),
            MediaAnalysisJson.Serialize(new { rangeCount = spans.Count, totalSeconds = total }), null, null, false);
    }

    private static MediaAnalysisKindOutcome ShotsOutcome(IReadOnlyList<(double StartSec, double EndSec)> spans)
    {
        bool truncated = spans.Count > MediaAnalysisJson.MaxItems;
        List<AnalysisRange> list = spans.Take(MediaAnalysisJson.MaxItems).Select(s => new AnalysisRange(Round(s.StartSec), Round(s.EndSec))).ToList();
        return new(MediaAnalysisKinds.Shots, true,
            MediaAnalysisJson.Serialize(new AnalysisShotsResult(list, truncated)),
            MediaAnalysisJson.Serialize(new { shotCount = spans.Count }), null, null, false);
    }

    private async Task<MediaAnalysisKindOutcome> MotionAsync(string localPath, CancellationToken ct)
    {
        VideoToolResult result = await runner.RunFfmpegAsync(
            FfmpegArgvBuilder.BuildMotionArgs(localPath, _options.FfmpegThreads),
            SourceTimeoutPolicy.Analyze(_options), ct).ConfigureAwait(false);
        if (!result.Succeeded) return Fail(MediaAnalysisKinds.Motion, Generic);

        IReadOnlyList<AnalysisMotionWindow> windows = MotionSignalParser.BuildWindows(MotionSignalParser.ParseSamples(result.StdOut));
        bool truncated = windows.Count > MediaAnalysisJson.MaxItems;
        double still = windows.Where(w => w.MotionClass == "still").Sum(w => w.EndSec - w.StartSec);
        return new(MediaAnalysisKinds.Motion, true,
            MediaAnalysisJson.Serialize(new AnalysisMotionResult(windows.Take(MediaAnalysisJson.MaxItems).ToList(), truncated)),
            MediaAnalysisJson.Serialize(new { windowCount = windows.Count, stillSeconds = Round(still) }), null, null, false);
    }

    /// <summary>
    /// Per-shot brightness and colour words, from the same grid pass and analyzer VideoAnalyze's visual phase uses, so the
    /// words equal the ones a run would store. Free: ffmpeg and pure code, no model.
    /// </summary>
    private async Task<MediaAnalysisKindOutcome> ShotLookAsync(string localPath, MediaProbeResult source, CancellationToken ct)
    {
        if (grids is null) return Fail(MediaAnalysisKinds.ShotLook, Generic);
        IReadOnlyList<(double StartSec, double EndSec)> spans =
            await shots.DetectShotsAsync(localPath, SceneThreshold, source.DurationSec, ct).ConfigureAwait(false);
        if (spans.Count == 0) spans = [(0, Math.Max(source.DurationSec, 0.001))];

        LocalMediaWorkspace workspace = LocalMediaWorkspace.ForLocalFile(localPath, runner, logger);
        string virtualPath = LocalMediaWorkspace.VirtualPathOf(localPath, workspace.RootPath);
        FrameGridResult grid = await grids.SampleAsync(
            workspace, virtualPath, GridSampleFps, GridWidth, GridHeight, source.DurationSec, MaxGridFrames, ct)
            .ConfigureAwait(false);
        if (grid.FrameCount <= 0) return Fail(MediaAnalysisKinds.ShotLook, Generic);

        FrameGridAnalyzer.Options analyzer = new();
        List<ReelBolt.Shared.Analysis.AnalysisShotLook> looks = [];
        foreach ((double startSec, double endSec) in spans.Take(MediaAnalysisJson.MaxItems))
        {
            List<byte[]> frames = FrameGridAnalyzer.SliceShotFrames(
                grid.PixelData, grid.FrameCount, grid.GridWidth, grid.GridHeight, grid.EffectiveFps, startSec, endSec, out int first);
            if (frames.Count == 0) continue;
            double offset = grid.EffectiveFps > 0 ? first / grid.EffectiveFps : startSec;
            (string? brightness, string? colour) = ReelBolt.Shared.Analysis.ShotLookWords.From(
                FrameGridAnalyzer.AnalyzeShot(frames, grid.GridWidth, grid.GridHeight, grid.EffectiveFps, analyzer, offset));
            looks.Add(new(Round(startSec), Round(endSec), brightness, colour));
        }

        return new(MediaAnalysisKinds.ShotLook, true,
            MediaAnalysisJson.Serialize(new ReelBolt.Shared.Analysis.AnalysisShotLookResult(looks, spans.Count > MediaAnalysisJson.MaxItems)),
            MediaAnalysisJson.Serialize(new { shotCount = looks.Count }), null, null, false);
    }

    /// <summary>
    /// What each shot shows, in words, from the same selection and captioner VideoAnalyze's vision phase uses. METERED: one
    /// small Vision call per captioned shot, counted by the consumer's usage scope like every other model call. The API starts
    /// this kind only with the person's agreement; a shot whose call fails is left out, never fatal to the others.
    /// </summary>
    private async Task<MediaAnalysisKindOutcome> ShotCaptionsAsync(string localPath, MediaProbeResult source, int? heldCalls, ShotCaptionRun? run, CancellationToken ct)
    {
        if (captioner is null || keyframes is null) return Fail(MediaAnalysisKinds.ShotCaptions, Generic);
        bool keepFull = screening?.Value.Enabled == true;
        // The calls were held (and priced) before the run: never make more, and with none held make none at all.
        int allowed = ReelBolt.Shared.Analysis.ShotCaptionLimits.CallsAllowed(heldCalls);
        if (allowed == 0) return Fail(MediaAnalysisKinds.ShotCaptions, Generic);

        // Nothing is asked of a model unless the run can prove what it is about to spend is what the API priced.
        if (run?.Pricing is not { } pricing) return Fail(MediaAnalysisKinds.ShotCaptions, RefusedNotPriced);
        if (run.OrganizationId == Guid.Empty) return Fail(MediaAnalysisKinds.ShotCaptions, RefusedNoOrganization);
        if (run.AmbientOrganizationId != run.OrganizationId) return Fail(MediaAnalysisKinds.ShotCaptions, RefusedNoTenancy);
        ResolvedInferenceProvider? provider;
        try
        {
            provider = await providers.ResolveVisionAsync(null, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Vision provider resolution failed");
            provider = null;
        }

        if (provider is null) return Fail(MediaAnalysisKinds.ShotCaptions, NoVisionProvider);
        if (provider.ProviderId != pricing.ProviderId || !string.Equals(provider.ModelName, pricing.ModelName, StringComparison.Ordinal))
            return Fail(MediaAnalysisKinds.ShotCaptions, RefusedProviderChanged);
        if (pricing.BillingEnabled && provider.IsPlatformManaged && !pricing.HoldTaken)
            return Fail(MediaAnalysisKinds.ShotCaptions, RefusedUnheld);

        IReadOnlyList<(double StartSec, double EndSec)> spans =
            await shots.DetectShotsAsync(localPath, SceneThreshold, source.DurationSec, ct).ConfigureAwait(false);
        if (spans.Count == 0) spans = [(0, Math.Max(source.DurationSec, 0.001))];
        List<ReelBolt.Shared.Workflows.VideoAnalysisShot> all = spans
            .Select((s, i) => new ReelBolt.Shared.Workflows.VideoAnalysisShot($"s{i}", s.StartSec, s.EndSec)).ToList();
        IReadOnlyList<string> picked = KeyframeSelector.SelectShotsToCaption(
            all, null, ReelBolt.Shared.Workflows.VideoCaptionSelection.EvenlySpaced, allowed, MinCaptionShotSeconds);

        LocalMediaWorkspace workspace = LocalMediaWorkspace.ForLocalFile(localPath, runner, logger);
        string virtualPath = LocalMediaWorkspace.VirtualPathOf(localPath, workspace.RootPath);
        List<ReelBolt.Shared.Analysis.AnalysisShotCaption> found = [];
        foreach (string id in picked)
        {
            ct.ThrowIfCancellationRequested();
            ReelBolt.Shared.Workflows.VideoAnalysisShot shot = all.First(x => x.Id == id);
            try
            {
                string jpg = $"caption-{id}.jpg";
                await keyframes.ExtractKeyframeAsync(workspace, virtualPath, jpg, KeyframeSelector.ChooseKeyframeSec(shot), CaptionKeyframeWidth, ct).ConfigureAwait(false);
                string path = await workspace.MaterializeAsync(jpg, ct).ConfigureAwait(false);
                ReelBolt.Shared.Workflows.VideoShotCaption caption = await captioner.CaptionAsync(
                    provider, new ShotCaptionRequest(id, path, 0), MaxCaptionChars, ct).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(caption.Summary))
                    found.Add(keepFull
                        ? new AnalysisShotCaption(Round(shot.StartSec), Round(shot.EndSec), caption.Summary.Trim(), caption.Subjects, caption.Mood,
                            Action: caption.Action, Setting: caption.Setting, ShotScale: caption.ShotScale, CameraAngle: caption.CameraAngle,
                            OnScreenText: caption.OnScreenText, Tags: caption.Tags, TimeOfDay: caption.TimeOfDay, Lighting: caption.Lighting,
                            VisualStyle: caption.VisualStyle, Framing: caption.Framing, TechnicalIssues: caption.TechnicalIssues)
                        : new AnalysisShotCaption(Round(shot.StartSec), Round(shot.EndSec), caption.Summary.Trim(), caption.Subjects, caption.Mood));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Captioning shot {ShotId} failed; leaving it out", id);
            }
        }

        if (found.Count == 0) return Fail(MediaAnalysisKinds.ShotCaptions, Generic);
        return new(MediaAnalysisKinds.ShotCaptions, true,
            MediaAnalysisJson.Serialize(new ReelBolt.Shared.Analysis.AnalysisShotCaptionsResult(found, false)),
            MediaAnalysisJson.Serialize(new { shotCount = found.Count }), null, null, false);
    }

    /// <summary>The file's own caption (subtitle) track as timed lines. Free. A file without one fails in plain words.</summary>
    private async Task<MediaAnalysisKindOutcome> SubtitleTrackAsync(string localPath, CancellationToken ct)
    {
        VideoToolResult result = await runner.RunFfmpegAsync(
            FfmpegArgvBuilder.BuildSubtitleTrackArgs(localPath, _options.FfmpegThreads),
            SourceTimeoutPolicy.Analyze(_options), ct).ConfigureAwait(false);
        IReadOnlyList<ReelBolt.Shared.Analysis.AnalysisCaptionLine> lines =
            result.Succeeded ? ReelBolt.Shared.Analysis.SrtLines.Parse(result.StdOut) : [];
        if (lines.Count == 0) return Fail(MediaAnalysisKinds.SubtitleTrack, NoSubtitleTrack);

        return new(MediaAnalysisKinds.SubtitleTrack, true,
            MediaAnalysisJson.Serialize(new ReelBolt.Shared.Analysis.AnalysisSubtitleTrackResult(
                lines.Take(MediaAnalysisJson.MaxItems).ToList(), lines.Count > MediaAnalysisJson.MaxItems)),
            MediaAnalysisJson.Serialize(new { lineCount = lines.Count }), null, null, false);
    }

    private async Task<MediaAnalysisKindOutcome> EventsAsync(string localPath, MediaProbeResult source, CancellationToken ct)
    {
        if (events is null) return Fail(MediaAnalysisKinds.Events, Generic);
        LocalMediaWorkspace workspace = LocalMediaWorkspace.ForLocalFile(localPath, runner, logger);
        string virtualPath = LocalMediaWorkspace.VirtualPathOf(localPath, workspace.RootPath);
        VideoEventSet set = await events.DetectAsync(workspace, virtualPath, source, ct: ct).ConfigureAwait(false);

        bool truncated = set.Events.Count > MediaAnalysisJson.MaxItems;
        double fps = set.Fps > 0 ? set.Fps : 30.0;
        List<AnalysisEvent> items = set.Events.Take(MediaAnalysisJson.MaxItems).Select((e, i) => new AnalysisEvent(
            $"e{i}", VideoEventOffers.TypeWord(e.Type), e.Frame, Math.Round(e.Frame / fps, 3), Math.Round(e.Strength, 3),
            e.Region is { } r ? new AnalysisEventRegion(Math.Round(r.X, 4), Math.Round(r.Y, 4), Math.Round(r.W, 4), Math.Round(r.H, 4)) : null,
            Math.Round(e.Confidence, 3),
            e.EndFrame, e.Direction, e.Speed, VideoEventKinds.Parse(e.Kind))).ToList();
        Dictionary<string, int> byType = set.Events.GroupBy(e => VideoEventOffers.TypeWord(e.Type)).ToDictionary(g => g.Key, g => g.Count());
        // The version rides in the result and in its summary: a row made by another version is served as outdated and is
        // replaced by the next run. A set the detector marked incomplete is stored with "degraded": true in both and is
        // treated the same way, so it is shown but never kept as the answer for this file.
        Dictionary<string, object> summary = new()
        {
            ["eventCount"] = set.Events.Count,
            ["byType"] = byType,
            ["suppressed"] = set.Suppressed,
            ["version"] = MediaAnalysisJson.EventsVersion,
        };
        if (set.Degraded) summary["degraded"] = true;
        return new(MediaAnalysisKinds.Events, true,
            MediaAnalysisJson.Serialize(new AnalysisEventsResult(Math.Round(fps, 3), set.FrameCount, items, set.Suppressed, truncated, MediaAnalysisJson.EventsVersion, set.Degraded)),
            MediaAnalysisJson.Serialize(summary), null, null, false);
    }

    private async Task<MediaAnalysisKindOutcome> BeatsAsync(string localPath, double fullDurationSec, CancellationToken ct)
    {
        bool durationCut = fullDurationSec > MaxBeatSeconds;
        string wav = Path.Combine(Path.GetDirectoryName(localPath)!, "analysis-beats.wav");
        // Always decode through the capped range: the probed length is a header claim and is never trusted as a
        // bound, so a file that reports a short length but runs for hours still decodes at most MaxBeatSeconds.
        await audio.ExtractWavRangeAsync(localPath, wav, 0, MaxBeatSeconds, ct).ConfigureAwait(false);

        float[]? samples = WavRmsSampler.ReadMonoSamples(await File.ReadAllBytesAsync(wav, ct).ConfigureAwait(false), out int sampleRate);
        MusicBeatTrack? track = samples is null ? null : MusicBeatTracker.Track(samples, sampleRate);
        if (track is null) return Fail(MediaAnalysisKinds.Beats, NoBeat);

        // Truncated when the probe says the file is longer than the cap, or when the decoded audio itself reached the cap.
        bool truncated = durationCut || track.DurationSec >= MaxBeatSeconds - 1 || track.BeatTimesSec.Count > MediaAnalysisJson.MaxItems;
        List<double> beatTimes = track.BeatTimesSec.Take(MediaAnalysisJson.MaxItems).Select(Round).ToList();
        double analysedSec = Round(track.DurationSec);
        double durationSec = fullDurationSec > 0 ? Round(fullDurationSec) : analysedSec;
        AnalysisBeatsResult result = new(
            Bpm: Round2(track.Bpm),
            BeatSec: Round(track.BeatSec),
            BeatPhaseSec: Round(track.BeatPhaseSec),
            BarPhaseSec: Round(track.BarPhaseSec),
            BeatsPerBar: track.BeatsPerBar,
            BeatTimesSec: beatTimes,
            FirstDownbeatIndex: track.FirstDownbeatIndex,
            DurationSec: durationSec,
            AnalysedSec: analysedSec,
            DropSec: track.DropSec is { } drop ? Round(drop) : null,
            OutroSec: track.OutroSec is { } outro ? Round(outro) : null,
            Confidence: Round(track.Confidence),
            Steady: track.Steady,
            TempoWord: track.TempoWord,
            HalfTempoScore: Round(track.HalfTempoScore),
            DoubleTempoScore: Round(track.DoubleTempoScore),
            Truncated: truncated);
        return new(MediaAnalysisKinds.Beats, true,
            MediaAnalysisJson.Serialize(result),
            MediaAnalysisJson.Serialize(new { bpm = Round2(track.Bpm), confidence = Round(track.Confidence), beatCount = track.BeatTimesSec.Count, tempoWord = track.TempoWord }),
            null, null, false);
    }

    private async Task<IReadOnlyList<(double StartSec, double EndSec)>> SilenceForChunkingAsync(string localPath, double durationSec, CancellationToken ct)
    {
        try
        {
            return await silence.DetectAsync(localPath, SilenceThresholdDb, MinSilenceSeconds, durationSec, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Silence for ASR chunking failed; chunks will be cut at fixed points");
            return [];
        }
    }

    private async Task<MediaAnalysisKindOutcome> TranscriptAsync(
        string localPath, double fullDurationSec, double? heldSeconds, IReadOnlyList<(double StartSec, double EndSec)> silenceSpans, string? language, CancellationToken ct)
    {
        // The charge was held for heldSeconds of audio: never transcribe (and so never bill) more than that.
        bool trimmed = heldSeconds is { } held && held > 0 && fullDurationSec > held + 1;
        double durationSec = trimmed ? heldSeconds!.Value : fullDurationSec;
        ResolvedTranscriptionProvider? provider;
        try
        {
            provider = await providers.ResolveTranscriptionAsync(null, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Transcription provider resolution failed");
            provider = null;
        }

        if (provider is null) return Fail(MediaAnalysisKinds.Transcript, NoProvider);

        string wav = Path.Combine(Path.GetDirectoryName(localPath)!, "analysis-audio.wav");
        try
        {
            // Always bound by the held seconds (-t), whatever the probed duration says: a header that
            // under-reports must not get extra audio transcribed unbilled.
            if (heldSeconds is { } cap && cap > 0)
                await audio.ExtractWavRangeAsync(localPath, wav, 0, cap, ct).ConfigureAwait(false);
            else
                await audio.ExtractWavAsync(localPath, wav, ct).ConfigureAwait(false);
            long wavBytes = new FileInfo(wav).Length;
            IReadOnlyList<(double StartSec, double EndSec)> chunks =
                TranscriptChunkPlanner.PlanChunks(durationSec, wavBytes, silenceSpans, MaxAsrChunkBytes);

            ITranscriptionClient client = transcription.Get(provider);
            bool speakersEnabled = screening?.Value.Enabled == true;
            List<TranscriptSegment> segments = [];
            List<TranscriptWord> words = [];
            List<TranscriptGap>? gaps = null;
            List<int>? segmentChunks = null;
            List<int>? wordChunks = null;
            if (chunks.Count <= 1)
            {
                TranscriptResult one = await TranscribeWithRetryAsync(client, wav, language, ct).ConfigureAwait(false);
                segments.AddRange(one.Segments);
                words.AddRange(one.Words);
                if (one.Gaps is not null) gaps = [.. one.Gaps];
            }
            else
            {
                segmentChunks = [];
                wordChunks = [];
                int chunkIndex = 0;
                foreach ((double startSec, double endSec) in chunks)
                {
                    string chunkPath = Path.Combine(Path.GetDirectoryName(localPath)!, $"analysis-chunk-{chunkIndex}.wav");
                    await audio.ExtractWavRangeAsync(wav, chunkPath, startSec, endSec, ct).ConfigureAwait(false);
                    TranscriptResult part = await TranscribeWithRetryAsync(client, chunkPath, language, ct).ConfigureAwait(false);
                    segmentChunks.AddRange(Enumerable.Repeat(chunkIndex, part.Segments.Count));
                    wordChunks.AddRange(Enumerable.Repeat(chunkIndex, part.Words.Count));
                    segments.AddRange(part.Segments.Select(s => s with { StartSec = s.StartSec + startSec, EndSec = s.EndSec + startSec }));
                    words.AddRange(part.Words.Select(w => w with { StartSec = w.StartSec + startSec, EndSec = w.EndSec + startSec }));
                    if (part.Gaps is not null)
                    {
                        gaps ??= [];
                        gaps.AddRange(part.Gaps.Select(g => g with { StartSec = g.StartSec + startSec, EndSec = g.EndSec + startSec }));
                    }
                    chunkIndex++;
                }
            }

            return TranscriptOutcome(segments, words, language, durationSec, gaps, speakersEnabled, segmentChunks, wordChunks);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Transcription failed");
            return Fail(MediaAnalysisKinds.Transcript, TranscriptionFailed);
        }
    }

    private static async Task<TranscriptResult> TranscribeWithRetryAsync(ITranscriptionClient client, string wavPath, string? language, CancellationToken ct)
    {
        Exception? last = null;
        for (int attempt = 1; attempt <= AsrMaxAttempts; attempt++)
        {
            try
            {
                // A fresh stream per attempt: the clients dispose what they are handed.
                await using FileStream stream = new(wavPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                return await client.TranscribeAsync(stream, "audio.wav", language, wordTimestamps: true, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (attempt < AsrMaxAttempts)
            {
                last = ex;
                await Task.Delay(TimeSpan.FromSeconds(attempt), ct).ConfigureAwait(false);
            }
        }

        throw last ?? new InvalidOperationException("Transcription failed.");
    }

    /// <summary>
    /// Measured words come straight from the recogniser, with their own confidence when it reported one. When it returned
    /// segments only, each segment's words are spread over the segment in proportion to their length and flagged
    /// <c>estimated</c> (the editor shows them as approximate), with no confidence. Measured gaps are stored as reported.
    /// When <paramref name="speakersEnabled"/> is set, each word keeps the recogniser's speaker label, normalized with
    /// <see cref="SpeakerIdNormalizer"/> and, across more than one recognition chunk, prefixed with its chunk so chunk-local
    /// labels are never read as global; the result then records whether any label was provided at all.
    /// </summary>
    public static MediaAnalysisKindOutcome TranscriptOutcome(
        IReadOnlyList<TranscriptSegment> segments, IReadOnlyList<TranscriptWord> measured, string? language, double durationSec,
        IReadOnlyList<TranscriptGap>? measuredGaps = null, bool speakersEnabled = false,
        IReadOnlyList<int>? segmentChunks = null, IReadOnlyList<int>? measuredChunks = null)
    {
        List<AnalysisWord> all = [];
        SpeakerIdNormalizer speakers = new();
        int maxChunk = -1;
        if (measuredChunks is { Count: > 0 }) maxChunk = Math.Max(maxChunk, measuredChunks.Max());
        if (segmentChunks is { Count: > 0 }) maxChunk = Math.Max(maxChunk, segmentChunks.Max());
        int chunkCount = maxChunk + 1;

        string? ResolveSpeaker(int chunk, string? raw)
        {
            if (!speakersEnabled || string.IsNullOrWhiteSpace(raw)) return null;
            string id = speakers.Normalize(chunk, raw);
            return chunkCount > 1 ? $"c{chunk + 1}:{id}" : id;
        }

        if (measured.Count > 0)
        {
            all.AddRange(measured
                .Select((w, i) => (w, i))
                .Where(t => !string.IsNullOrWhiteSpace(t.w.Text))
                .Select(t => new AnalysisWord(t.w.Text.Trim(), Round(t.w.StartSec), Round(Math.Max(t.w.EndSec, t.w.StartSec)), false, t.w.Confidence,
                    ResolveSpeaker(measuredChunks is null ? 0 : measuredChunks[t.i], t.w.Speaker))));
        }
        else
        {
            for (int si = 0; si < segments.Count; si++)
            {
                TranscriptSegment segment = segments[si];
                string? speaker = ResolveSpeaker(segmentChunks is null ? 0 : segmentChunks[si], segment.Speaker);
                string[] parts = (segment.Text ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                int totalChars = parts.Sum(p => p.Length);
                if (parts.Length == 0 || totalChars == 0) continue;
                double span = Math.Max(0, segment.EndSec - segment.StartSec);
                double cursor = segment.StartSec;
                foreach (string part in parts)
                {
                    double end = cursor + span * part.Length / totalChars;
                    all.Add(new AnalysisWord(part, Round(cursor), Round(end), true, null, speaker));
                    cursor = end;
                }
            }
        }

        bool truncated = all.Count > MediaAnalysisJson.MaxWords;
        int estimated = all.Count(w => w.Estimated);
        List<AnalysisGap>? gaps = measuredGaps?.Select(g => new AnalysisGap(Round(g.StartSec), Round(g.EndSec))).ToList();
        bool? speakerLabelsProvided = speakersEnabled ? all.Any(w => w.Speaker is not null) : null;
        return new(MediaAnalysisKinds.Transcript, true,
            MediaAnalysisJson.Serialize(new AnalysisTranscriptResult(language, all.Take(MediaAnalysisJson.MaxWords).ToList(), truncated, gaps, speakerLabelsProvided)),
            MediaAnalysisJson.Serialize(new { wordCount = all.Count, estimatedWordCount = estimated, measuredWordCount = all.Count - estimated, gapCount = gaps?.Count, language }),
            null, durationSec, false);
    }

    private static double Round(double value) => Math.Round(value, 3);

    private static double Round2(double value) => Math.Round(value, 2);
}
