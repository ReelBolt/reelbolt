using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using ReelBolt.Shared.Analysis;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.IntegrationEvents;
using ReelBolt.Shared.Metering;
using ReelBolt.WorkflowEngine.Data;
using ReelBolt.WorkflowEngine.Services.Video.Events;

namespace ReelBolt.WorkflowEngine.Services.Video;

/// <summary>
/// The <c>audio</c> screening kind's producer: one decode of the file's 16 kHz mono PCM, then the loudness curve, the
/// music / speech / quiet spans, the section, rise, drop and hit landmarks, and the tempo with its confidence. The same
/// decode that the events kind uses, so nothing is re-decoded per kind.
/// </summary>
public sealed class AudioScreeningProducer : IScreeningProducer
{
    /// <summary>How long of the file's audio one pass analyses; the result says when a longer file was cut.</summary>
    internal const double MaxSeconds = 3600;

    private readonly IAudioExtractor _audio;
    private readonly ILogger<AudioScreeningProducer> _logger;
    private readonly IDbContextFactory<WorkflowEngineDbContext>? _dbFactory;

    public AudioScreeningProducer(IAudioExtractor audio, ILogger<AudioScreeningProducer> logger, IDbContextFactory<WorkflowEngineDbContext>? dbFactory = null)
    {
        _audio = audio;
        _logger = logger;
        _dbFactory = dbFactory;
    }

    public string Kind => MediaAnalysisKinds.Audio;

    public async Task<MediaAnalysisKindOutcome> RunAsync(ScreeningRun run, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(run.Source.AudioCodec))
            return new(MediaAnalysisKinds.Audio, false, null, null, MediaAnalysisMessages.NoAudio, null, false, NotApplicable: true);

        string wavPath = Path.Combine(Path.GetDirectoryName(run.LocalPath) ?? ".", "analysis-audio-screening.wav");
        double end = Math.Min(run.Source.DurationSec, MaxSeconds);
        bool truncated = run.Source.DurationSec > MaxSeconds + 1e-9;

        if (!await ExtractWavAsync(run.LocalPath, wavPath, end, ct).ConfigureAwait(false))
            return Fail(Generic);

        byte[] wavBytes = await File.ReadAllBytesAsync(wavPath, ct).ConfigureAwait(false);
        try
        {
            using Stream? pcm = RiffDataChunk(wavBytes);
            if (pcm is null)
                return Fail(Generic);

            SpectralFluxBeatDetector.Features features = SpectralFluxBeatDetector.ComputeFeatures(pcm);
            double[] cells = SpectralFluxBeatDetector.MusicCells(features);
            IReadOnlyList<(double TimeSec, double Strength)> peaks = SpectralFluxBeatDetector.PickPeaks(features.Flux);
            IReadOnlyList<WavRmsSampler.RmsWindow> windows = WavRmsSampler.Sample(wavBytes, AudioTimelineAnalysis.BinMs);

            float[]? samples = WavRmsSampler.ReadMonoSamples(wavBytes, out int sampleRate);
            AudioTimelineTempo tempo = MeasureTempo(samples, sampleRate);
            IReadOnlyList<AudioWordTime>? words = await LoadWordTimesAsync(run.LocalPath, ct).ConfigureAwait(false);
            AudioSpanInput? spanInput = samples is null ? null : new AudioSpanInput(samples, sampleRate, words);
            double[] cellFlux = MeanPerSecond(features.Flux, cells.Length);
            int binCount = Math.Min(windows.Count, (int)Math.Ceiling(end / AudioTimelineAnalysis.BinSec));
            var bins = new List<AudioTimelineBin>(binCount);
            for (int i = 0; i < binCount; i++)
                bins.Add(new(windows[i].RmsDbfs, windows[i].ZeroCrossingRate));

            AudioTimelineResult result = AudioTimelineAnalysis.Build(new AudioTimelineInput(
                bins,
                cells,
                cellFlux,
                peaks,
                run.Source.DurationSec,
                Math.Min(run.Source.DurationSec, end),
                truncated,
                QuietFloorDbfs,
                tempo,
                spanInput));

            return new MediaAnalysisKindOutcome(
                MediaAnalysisKinds.Audio,
                true,
                MediaAnalysisJson.Serialize(result),
                MediaAnalysisJson.Serialize(new
                {
                    spanCount = result.Spans.Count,
                    eventCount = result.Events.Count,
                    binCount,
                    bpm = result.Tempo.Measured ? result.Tempo.Bpm : null,
                    tempoConfidence = result.Tempo.Measured ? result.Tempo.Confidence : 0
                }),
                null,
                null,
                false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Audio screening failed for {LocalPath}", run.LocalPath);
            return Fail(Generic);
        }
        finally
        {
            TryDeleteFile(wavPath);
        }
    }

    private async Task<bool> ExtractWavAsync(string localPath, string wavPath, double endSec, CancellationToken ct)
    {
        try
        {
            await _audio.ExtractWavRangeAsync(localPath, wavPath, 0, endSec, ct).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Audio extraction failed for {LocalPath}", localPath);
            return false;
        }
    }

    private async Task<IReadOnlyList<AudioWordTime>?> LoadWordTimesAsync(string localPath, CancellationToken ct)
    {
        Guid? organizationId = UsageScope.Current?.OrganizationId;
        if (_dbFactory is null || organizationId is null)
            return null;
        try
        {
            string digest;
            await using (FileStream stream = new(localPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, useAsync: true))
                digest = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false));
            await using WorkflowEngineDbContext db = await _dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
            string? json = await db.MediaAnalysisResults.AsNoTracking()
                .Where(r => r.OrganizationId == organizationId && r.Digest == digest && r.Kind == MediaAnalysisKinds.Transcript)
                .OrderByDescending(r => r.CreatedAt)
                .Select(r => r.ResultJson)
                .FirstOrDefaultAsync(ct).ConfigureAwait(false);
            return json is null ? null : ParseWordTimes(json);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Stored transcript could not be read for {LocalPath}", localPath);
            return null;
        }
    }

    internal static IReadOnlyList<AudioWordTime>? ParseWordTimes(string json)
    {
        try
        {
            JsonElement root = StoredRowShape.Root(json);
            if (!root.TryGetProperty("words", out JsonElement array) || array.ValueKind != JsonValueKind.Array)
                return null;
            List<AudioWordTime> words = [];
            foreach (JsonElement w in array.EnumerateArray())
            {
                if (w.ValueKind == JsonValueKind.Object && w.TryGetProperty("startSec", out JsonElement a) && a.TryGetDouble(out double start)
                    && w.TryGetProperty("endSec", out JsonElement b) && b.TryGetDouble(out double end))
                    words.Add(new(start, end));
            }

            return words;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static AudioTimelineTempo MeasureTempo(float[]? samples, int sampleRate)
    {
        if (samples is null || samples.Length < sampleRate * 2)
            return new(false, null, 0, false, null, "No tempo could be measured: the decoded audio was too short for a tempo pass.");

        MusicBeatTrack? track = MusicBeatTracker.Track(samples, sampleRate);
        if (track is not null)
            return new(true, track.Bpm, track.Confidence, track.Steady, track.TempoWord,
                track.Steady ? null : "The tempo drifts across the file, so the estimate is the strongest steady part, not the whole file.");

        MusicBeatAnalysis? analysis = MusicBeatAnalyzer.Analyze(samples, sampleRate);
        if (analysis is not null)
            return new(true, analysis.Bpm, analysis.Confidence, false, analysis.TempoWord,
                "The beats are not steady, so the tempo is the best local estimate, not a grid.");

        return new(false, null, 0, false, null, "No tempo could be measured: the audio carries no repeating onsets strong enough to tempo.");
    }

    private static double[] MeanPerSecond(IReadOnlyList<float> flux, int seconds)
    {
        double[] perSecond = new double[seconds];
        for (int s = 0; s < seconds; s++)
        {
            double sum = 0;
            int count = 0;
            for (int i = s * 100; i < Math.Min(flux.Count, (s + 1) * 100); i++)
            {
                sum += flux[i];
                count++;
            }

            perSecond[s] = count > 0 ? sum / count : 0;
        }

        return perSecond;
    }

    private static readonly double QuietFloorDbfs = 10 * Math.Log10(SpectralFluxBeatDetector.SilenceRms * SpectralFluxBeatDetector.SilenceRms);

    private const string Generic = MediaAnalysisService.Generic;

    private static MediaAnalysisKindOutcome Fail(string reason) =>
        new(MediaAnalysisKinds.Audio, false, null, null, reason, null, false);

    private static void TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch
        {
        }
    }

    private static Stream? RiffDataChunk(byte[] wav)
    {
        if (wav.Length < 44 || !StartsWith(wav, 0, "RIFF") || !StartsWith(wav, 8, "WAVE"))
            return null;

        long offset = 12;
        while (offset + 8 <= wav.Length)
        {
            string id = FourCc(wav, offset);
            long size = BitConverter.ToInt32(wav, (int)(offset + 4));
            if (size < 0)
                return null;
            if (id == "data")
                return new MemoryStream(wav, (int)(offset + 8), (int)Math.Min(size, wav.Length - offset - 8), writable: false);
            offset += 8 + size + (size % 2);
        }

        return null;
    }

    private static bool StartsWith(byte[] bytes, long at, string text)
    {
        if (at + text.Length > bytes.Length)
            return false;
        for (int i = 0; i < text.Length; i++)
        {
            if (bytes[at + i] != (byte)text[i])
                return false;
        }

        return true;
    }

    private static string FourCc(byte[] bytes, long at) =>
        System.Text.Encoding.ASCII.GetString(bytes, (int)at, 4);
}
