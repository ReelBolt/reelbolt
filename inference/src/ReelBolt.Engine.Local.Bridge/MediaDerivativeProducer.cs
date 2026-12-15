using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ReelBolt.Engine.Local;
using ReelBolt.WorkflowEngine.Services.Video;

namespace ReelBolt.Engine.Local.Bridge;

/// <summary>Makes the editor's proxy, waveform peaks and filmstrip with the engine's own ffmpeg and ffprobe, at low priority, one tool run at a time.</summary>
public sealed class MediaDerivativeProducer : IDerivativeProducer
{
    private const string ProxyFileName = "proxy.mp4";
    private const string PeaksFilePrefix = "peaks-";
    private const string FilmstripPrefix = "filmstrip-";

    private readonly MediaDerivativeService _service;
    private readonly TimeoutNotingRunner _runner;
    private readonly string _scratchRoot;

    public MediaDerivativeProducer(FootageToolPaths tools, string scratchRoot)
    {
        _scratchRoot = Path.GetFullPath(scratchRoot);
        var editing = new VideoEditingOptions
        {
            ScratchPath = _scratchRoot,
            MaxConcurrentJobs = 1,
            DerivativeMaxConcurrentJobs = 1,
            FfmpegThreads = Math.Clamp(Environment.ProcessorCount / 2, 1, 4),
        };
        if (!string.IsNullOrWhiteSpace(tools.Ffmpeg))
        {
            editing.FfmpegPath = tools.Ffmpeg;
        }

        if (!string.IsNullOrWhiteSpace(tools.Ffprobe))
        {
            editing.FfprobePath = tools.Ffprobe;
        }

        _runner = new TimeoutNotingRunner(new FfmpegVideoToolRunner(editing, NullLogger<FfmpegVideoToolRunner>.Instance));
        var probe = new FfprobeMediaProbe(_runner, editing, NullLogger<FfprobeMediaProbe>.Instance);
        _service = new MediaDerivativeService(_runner, probe, Options.Create(editing), NullLogger<MediaDerivativeService>.Instance);
    }

    public async Task<IReadOnlyList<DerivativeFileRow>> ProduceAsync(DerivativeJob job, CancellationToken cancellationToken)
    {
        _runner.Reset();
        try
        {
            return await (job.Kind switch
            {
                ProducedDerivativeKinds.Proxy => ProduceProxyAsync(job, cancellationToken),
                ProducedDerivativeKinds.WaveformPeaks => ProducePeaksAsync(job, cancellationToken),
                ProducedDerivativeKinds.Filmstrip => ProduceFilmstripAsync(job, cancellationToken),
                _ => throw new DerivativeNotNeededException(DerivativeCodes.NotProducedLocally),
            }).ConfigureAwait(false);
        }
        catch (Exception ex) when (_runner.TimedOut && ex is not OperationCanceledException and not DerivativeFailedException and not DerivativeNotNeededException)
        {
            throw new DerivativeFailedException(DerivativeCodes.Timeout);
        }
        finally
        {
            DiscardWork();
        }
    }

    private async Task<IReadOnlyList<DerivativeFileRow>> ProduceProxyAsync(DerivativeJob job, CancellationToken ct)
    {
        var spec = await _service.ResolveSpecAsync(MediaDerivativeKindSlug.Proxy, 0, job.SourcePath, ct).ConfigureAwait(false);
        var result = await RunAsync(job, spec, null, ct).ConfigureAwait(false);
        var artifact = result.Artifacts.FirstOrDefault() ?? throw new DerivativeFailedException(DerivativeCodes.NoOutput);
        var size = Place(artifact.LocalPath, Path.Combine(job.OutputDirectory, ProxyFileName));
        return [new DerivativeFileRow(DerivativeIds.Of(job.File.Id, ProducedDerivativeKinds.Proxy, 0), ProducedDerivativeKinds.Proxy, 0, ProxyFileName, artifact.ContentType, size, result.DurationSec, result.Width, result.Height)];
    }

    private async Task<IReadOnlyList<DerivativeFileRow>> ProducePeaksAsync(DerivativeJob job, CancellationToken ct)
    {
        MediaDerivativeResult result;
        try
        {
            result = await RunAsync(job, MediaDerivativeSpec.ForWaveformPeaks(0), null, ct).ConfigureAwait(false);
        }
        catch (MediaDerivativeUnsupportedException)
        {
            throw new DerivativeNotNeededException(DerivativeCodes.NoAudioStream);
        }

        var levels = MediaDerivativeSpec.PeaksLodMs.Length;
        if (result.Artifacts.Count < levels)
        {
            throw new DerivativeFailedException(DerivativeCodes.NoOutput);
        }

        List<DerivativeFileRow> rows = [];
        for (var variant = 0; variant < levels; variant++)
        {
            var name = $"{PeaksFilePrefix}{MediaDerivativeSpec.PeaksLodMs[variant]}ms.bin";
            var size = Place(result.Artifacts[variant].LocalPath, Path.Combine(job.OutputDirectory, name));
            rows.Add(new DerivativeFileRow(DerivativeIds.Of(job.File.Id, ProducedDerivativeKinds.WaveformPeaks, variant), ProducedDerivativeKinds.WaveformPeaks, variant, name, "application/octet-stream", size, result.DurationSec, null, null));
        }

        return rows;
    }

    private async Task<IReadOnlyList<DerivativeFileRow>> ProduceFilmstripAsync(DerivativeJob job, CancellationToken ct)
    {
        List<DerivativeFileRow> rows = [];
        for (var variant = 0; variant < MediaDerivativeSpec.FilmstripDensitySeconds.Length; variant++)
        {
            MediaDerivativeResult result;
            try
            {
                result = await RunAsync(job, MediaDerivativeSpec.ForFilmstrip(variant), job.FinishedProxyPath, ct).ConfigureAwait(false);
            }
            catch (MediaDerivativeUnsupportedException)
            {
                continue;
            }

            rows.Add(PlaceFilmstrip(job, variant, result));
        }

        return rows.Count > 0 ? rows : throw new DerivativeNotNeededException(DerivativeCodes.SourceTooShort);
    }

    private static DerivativeFileRow PlaceFilmstrip(DerivativeJob job, int variant, MediaDerivativeResult result)
    {
        using var index = JsonDocument.Parse(result.SidecarJson ?? throw new DerivativeFailedException(DerivativeCodes.NoOutput));
        var sidecar = index.RootElement;
        var densitySec = sidecar.GetProperty("densitySec").GetInt32();
        List<DerivativeSheet> sheets = [];
        long total = 0;
        var position = 0;
        foreach (var entry in sidecar.GetProperty("sheets").EnumerateArray())
        {
            if (position >= result.Artifacts.Count)
            {
                throw new DerivativeFailedException(DerivativeCodes.NoOutput);
            }

            var name = $"{FilmstripPrefix}{densitySec}s-sheet-{position + 1:D3}.jpg";
            total += Place(result.Artifacts[position].LocalPath, Path.Combine(job.OutputDirectory, name));
            sheets.Add(new DerivativeSheet(name, entry.GetProperty("firstThumbIndex").GetInt32(), entry.GetProperty("thumbCount").GetInt32(), entry.GetProperty("firstTimeSec").GetDouble()));
            position++;
        }

        if (sheets.Count == 0)
        {
            throw new DerivativeFailedException(DerivativeCodes.NoOutput);
        }

        return new DerivativeFileRow(
            DerivativeIds.Of(job.File.Id, ProducedDerivativeKinds.Filmstrip, variant),
            ProducedDerivativeKinds.Filmstrip,
            variant,
            sheets[0].FileName,
            "image/jpeg",
            total,
            result.DurationSec,
            sidecar.GetProperty("thumbWidth").GetInt32(),
            sidecar.GetProperty("thumbHeight").GetInt32(),
            densitySec,
            sidecar.GetProperty("cols").GetInt32(),
            sidecar.GetProperty("rows").GetInt32(),
            sheets);
    }

    private Task<MediaDerivativeResult> RunAsync(DerivativeJob job, MediaDerivativeSpec spec, string? finishedProxyPath, CancellationToken ct) =>
        _service.ProduceAsync(job.File.ProjectId, job.File.Id.ToString("N"), job.File.Sha256, spec, job.SourcePath, null, ct, finishedProxyPath);

    private static long Place(string from, string to)
    {
        File.Move(from, to, overwrite: true);
        return new FileInfo(to).Length;
    }

    private void DiscardWork()
    {
        try
        {
            var work = Path.Combine(_scratchRoot, MediaDerivativeService.ScratchSubdirectory);
            if (Directory.Exists(work))
            {
                Directory.Delete(work, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
