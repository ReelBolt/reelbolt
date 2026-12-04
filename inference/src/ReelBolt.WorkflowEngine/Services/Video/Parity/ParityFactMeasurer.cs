using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ReelBolt.WorkflowEngine.Services.Review;
using ReelBolt.WorkflowEngine.Services.Video.Quality;

namespace ReelBolt.WorkflowEngine.Services.Video.Parity;

/// <summary>
/// Measures the <see cref="ParityFacts"/> of one rendered video file with the engine's own first-party helpers:
/// ffprobe for duration and frame rate, the review ebur128 pass for loudness, the shot detector for cut positions, and
/// one sampled frame grid for frozen runs (<see cref="FrozenFrameDetector"/>) and the median frame-wide contrast spread (not text contrast)
/// (<see cref="ContrastMath"/> on the 5th and 95th luma percentiles of each frame, <see cref="FrameGridStats"/>).
/// Works on a private copy in a temp directory, so the input file's folder is never written to.
/// </summary>
public sealed class ParityFactMeasurer
{
    public const double SampleFps = 2;
    public const int GridWidth = 64;
    public const int GridHeight = 36;
    public const int MaxSampleFrames = 4000;
    public const double SceneThreshold = 0.30;

    private const string CopyName = "film.mp4";
    private static readonly TimeSpan ToolTimeout = TimeSpan.FromMinutes(10);

    private readonly IVideoToolRunner _runner;
    private readonly IMediaProbe _probe;
    private readonly IShotDetector _shots;
    private readonly IFrameGridSampler _sampler;

    public ParityFactMeasurer(IVideoToolRunner runner, IMediaProbe probe, IShotDetector shots, IFrameGridSampler sampler)
    {
        _runner = runner;
        _probe = probe;
        _shots = shots;
        _sampler = sampler;
    }

    /// <summary>The measurer on the real ffmpeg and ffprobe of this host.</summary>
    public static ParityFactMeasurer CreateDefault(VideoEditingOptions? options = null)
    {
        var o = Options.Create(options ?? new VideoEditingOptions());
        var runner = new FfmpegVideoToolRunner(o, NullLogger<FfmpegVideoToolRunner>.Instance);
        return new ParityFactMeasurer(
            runner,
            new FfprobeMediaProbe(runner, o, NullLogger<FfprobeMediaProbe>.Instance),
            new FfmpegShotDetector(runner, o, NullLogger<FfmpegShotDetector>.Instance),
            new FfmpegFrameGridSampler(runner, o, NullLogger<FfmpegFrameGridSampler>.Instance));
    }

    public async Task<ParityFacts> MeasureAsync(string videoPath, CancellationToken ct = default)
    {
        if (!File.Exists(videoPath))
        {
            throw new FileNotFoundException("rendered film not found", videoPath);
        }

        string dir = Directory.CreateTempSubdirectory("parity-measure-").FullName;
        try
        {
            File.Copy(videoPath, Path.Combine(dir, CopyName), overwrite: true);
            IMediaWorkspace ws = LocalMediaWorkspace.CreateAt(dir, _runner);

            MediaProbeResult probe = await _probe.ProbeAsync(ws, CopyName, ct).ConfigureAwait(false);
            // An unknown frame rate stays 0 and grades Missing; it is never replaced by a guess.
            double fps = probe.FpsDen > 0 && probe.FpsNum > 0 ? (double)probe.FpsNum / probe.FpsDen : 0;

            var unmeasured = new Dictionary<string, string>(StringComparer.Ordinal);
            (LoudnessFacts? loudness, string? loudnessFailure) = await MeasureLoudnessAsync(ws, probe, ct).ConfigureAwait(false);
            if (loudnessFailure is not null)
            {
                unmeasured[ParityComparer.FactLoudness] = loudnessFailure;
            }

            var spans = await _shots.DetectShotsAsync(ws, CopyName, SceneThreshold, probe.DurationSec, ct).ConfigureAwait(false);
            double[] cuts = spans.Select(s => s.StartSec).Where(t => t > 0.05).OrderBy(t => t).ToArray();

            FrameGridResult grid = await _sampler
                .SampleAsync(ws, CopyName, SampleFps, GridWidth, GridHeight, probe.DurationSec, MaxSampleFrames, ct)
                .ConfigureAwait(false);

            return new ParityFacts(probe.DurationSec, fps, loudness, FrozenFrameDetector.Find(grid), MedianFrameContrastSpread(grid), cuts,
                unmeasured.Count == 0 ? null : unmeasured);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    /// <summary>Loudness facts, or null with the reason when the measurement failed. A film with no audio stream is a measured fact.</summary>
    private async Task<(LoudnessFacts? Facts, string? Failure)> MeasureLoudnessAsync(IMediaWorkspace ws, MediaProbeResult probe, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(probe.AudioCodec))
        {
            return (new LoudnessFacts(null, null, null, Array.Empty<(double, double)>(), probe.DurationSec, false, false), null);
        }

        string path = await ws.MaterializeAsync(CopyName, ct).ConfigureAwait(false);
        VideoToolResult result = await _runner.RunFfmpegAsync(ReviewAudioFacts.MeasureArgs(path), ToolTimeout, ct).ConfigureAwait(false);
        if (result.TimedOut)
        {
            return (null, "ffmpeg ebur128 timed out");
        }
        if (result.ExitCode != 0)
        {
            return (null, $"ffmpeg ebur128 exited with code {result.ExitCode}");
        }
        ReviewAudioMeasurement? m = ReviewAudioFacts.Parse(result.StdErr);
        if (m is null || m.IntegratedLufs is null)
        {
            return (null, "ffmpeg ebur128 output carried no integrated loudness");
        }
        return (new LoudnessFacts(m.IntegratedLufs, m.TruePeakDbtp, m.RangeLu, ReviewAudioFacts.Silences(m.Momentary), probe.DurationSec, true, false), null);
    }

    /// <summary>
    /// The median over sampled frames of each frame's luma spread: the 95th over the 5th luma percentile as a contrast ratio.
    /// This is a frame-wide spread, not text contrast. The median keeps one dark or fading frame from pinning the figure to
    /// 1:1; null for an empty grid.
    /// </summary>
    public static double? MedianFrameContrastSpread(FrameGridResult grid)
    {
        var ratios = new List<double>();
        for (int i = 0; i < grid.FrameCount; i++)
        {
            double[]? p = FrameGridStats.RegionLumaPercentiles(grid, i, 0, 0, 1, 1, 5, 95);
            if (p is null || p.Length < 2)
            {
                continue;
            }
            // The percentiles are relative luminance (0..1), which is what the contrast ratio takes.
            ratios.Add(ContrastMath.Ratio(p[1], p[0]));
        }
        if (ratios.Count == 0)
        {
            return null;
        }
        ratios.Sort();
        int mid = ratios.Count / 2;
        return ratios.Count % 2 == 1 ? ratios[mid] : (ratios[mid - 1] + ratios[mid]) / 2;
    }
}
