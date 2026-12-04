using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ReelBolt.WorkflowEngine.Services.Review;
using ReelBolt.WorkflowEngine.Services.Video.Quality;

namespace ReelBolt.WorkflowEngine.Services.Video.Parity;

/// <summary>What the run's plan says: the SFX and music cues it planned (null = the plan was not read) and the declared approximations the edition accepts.</summary>
public sealed record CheckRunPlan(IReadOnlyList<CheckPlannedCue>? PlannedCues, IReadOnlyList<string>? AcceptedApproximations = null);

/// <summary>A planned cue: its id, the planned onset in the film, and the cue's own sound file (what the onset is measured against).</summary>
public sealed record CheckPlannedCue(string Id, double OnsetSec, string? SoundPath);

/// <summary>Everything read from the run's own outputs, never typed: drops, S46 quality findings and the set config members.</summary>
public sealed record CheckRunSources(
    IReadOnlyList<string>? NoParityDrops,
    int? CutInsideSentence,
    int? CutMidWord,
    IReadOnlyList<string>? ConfigMembersSet);

/// <summary>
/// Fills <see cref="ParityCheckInput"/> from two real film files (the VideoCompile film and the TimelineRender film of one run):
/// SSIM and PSNR with ffmpeg's own ssim and psnr filters on N sampled frames (both films aligned by frame index), exact frame count
/// and duration, and integrated loudness and true peak with the review ebur128 pass. Cue onsets are measured in both films (the cue's own sound correlated against each film's audio near the planned time) and paired by cue id against the run's plan.
/// Drops, quality counts and config come from <see cref="CheckRunSources"/>. Works on private copies in a temp directory.
/// </summary>
public sealed class ParityCheckMeasurer
{
    public const int DefaultSampleFrames = 30;
    /// <summary>PSNR of identical pictures is infinite; it is reported as this cap so it serialises.</summary>
    public const double PsnrCapDb = 100;

    private static readonly TimeSpan ToolTimeout = TimeSpan.FromMinutes(10);
    private static readonly Regex SsimAll = new(@"SSIM .*?All:(?<v>[0-9.]+|nan|-nan)", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex PsnrAvg = new(@"PSNR .*?average:(?<v>[0-9.]+|inf|nan)", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex FrameCount = new(@"frame=\s*(?<n>\d+)", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly IVideoToolRunner _runner;
    private readonly IMediaProbe _probe;

    public ParityCheckMeasurer(IVideoToolRunner runner, IMediaProbe probe)
    {
        _runner = runner;
        _probe = probe;
    }

    public static ParityCheckMeasurer CreateDefault(VideoEditingOptions? options = null)
    {
        var o = Options.Create(options ?? new VideoEditingOptions());
        var runner = new FfmpegVideoToolRunner(o, NullLogger<FfmpegVideoToolRunner>.Instance);
        return new ParityCheckMeasurer(runner, new FfprobeMediaProbe(runner, o, NullLogger<FfprobeMediaProbe>.Instance));
    }

    /// <summary>The ssim or psnr pass: both films sampled at every <paramref name="step"/>th frame, aligned by sample index.</summary>
    public static IReadOnlyList<string> CompareArgs(string compilePath, string renderPath, string filter, int step)
    {
        string pick = $"select=not(mod(n\\,{Math.Max(1, step).ToString(CultureInfo.InvariantCulture)})),setpts=N/FRAME_RATE/TB";
        return
        [
            "-hide_banner", "-nostdin", "-nostats", "-loglevel", "info",
            .. UserMediaInputFormats.InputOptions(), "-i", compilePath,
            .. UserMediaInputFormats.InputOptions(), "-i", renderPath,
            "-an", "-sn", "-dn",
            "-lavfi", $"[0:v:0]{pick}[a];[1:v:0]{pick}[b];[a][b]{filter}",
            "-f", "null", "-",
        ];
    }

    /// <summary>Counts the video frames by copying the stream to the null muxer; the last "frame=" the tool prints is the total.</summary>
    public static IReadOnlyList<string> CountArgs(string path) =>
    [
        "-hide_banner", "-nostdin", "-loglevel", "info", .. UserMediaInputFormats.InputOptions(), "-i", path,
        "-map", "0:v:0", "-c", "copy", "-f", "null", "-",
    ];

    public static double? ParseSsim(string? stderr) => ParseLast(SsimAll, stderr);

    public static double? ParsePsnr(string? stderr) => ParseLast(PsnrAvg, stderr, inf: PsnrCapDb);

    private static double? ParseLast(Regex re, string? text, double inf = double.NaN)
    {
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }
        var m = re.Matches(text);
        if (m.Count == 0)
        {
            return null;
        }
        string v = m[^1].Groups["v"].Value;
        if (v == "inf")
        {
            return inf;
        }
        return double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) && !double.IsNaN(d) ? d : null;
    }

    public static int? ParseFrameCount(string? stderr)
    {
        if (string.IsNullOrEmpty(stderr))
        {
            return null;
        }
        var m = FrameCount.Matches(stderr);
        return m.Count > 0 && int.TryParse(m[^1].Groups["n"].Value, out int n) ? n : null;
    }

    public async Task<ParityCheckInput> MeasureAsync(string edition, string compileFilm, string renderFilm, CheckRunPlan plan, CheckRunSources sources, int sampleFrames = DefaultSampleFrames, CancellationToken ct = default)
    {
        foreach (string f in new[] { compileFilm, renderFilm })
        {
            if (!File.Exists(f))
            {
                throw new FileNotFoundException("film not found", f);
            }
        }

        string dir = Directory.CreateTempSubdirectory("parity-report-").FullName;
        try
        {
            string a = Path.Combine(dir, "compile.mp4"), b = Path.Combine(dir, "render.mp4");
            File.Copy(compileFilm, a, true);
            File.Copy(renderFilm, b, true);
            IMediaWorkspace ws = LocalMediaWorkspace.CreateAt(dir, _runner);
            MediaProbeResult pa = await _probe.ProbeAsync(ws, "compile.mp4", ct).ConfigureAwait(false);
            MediaProbeResult pb = await _probe.ProbeAsync(ws, "render.mp4", ct).ConfigureAwait(false);
            double fps = pa.FpsDen > 0 && pa.FpsNum > 0 ? (double)pa.FpsNum / pa.FpsDen : 0;

            int? framesA = ParseFrameCount((await RunAsync(CountArgs(a), ct).ConfigureAwait(false)).StdErr);
            int? framesB = ParseFrameCount((await RunAsync(CountArgs(b), ct).ConfigureAwait(false)).StdErr);
            int common = Math.Min(framesA ?? 0, framesB ?? 0);
            int step = Math.Max(1, common / Math.Max(1, sampleFrames));
            // The select filter keeps every step-th frame (n = 0, step, 2*step ...), so that is the count that was compared.
            int sampled = common > 0 ? (common + step - 1) / step : 0;

            double? ssim = null, psnr = null;
            if (sampled > 0)
            {
                ssim = ParseSsim((await RunAsync(CompareArgs(a, b, "ssim", step), ct).ConfigureAwait(false)).StdErr);
                psnr = ParsePsnr((await RunAsync(CompareArgs(a, b, "psnr", step), ct).ConfigureAwait(false)).StdErr);
            }

            // A frame count that could not be read is a failed measurement: -1 never equals the other film's count.
            var picture = new CheckPicture(sampled, ssim, psnr, framesA ?? -1, framesB ?? -2, pa.DurationSec, pb.DurationSec, fps);
            int? expected = plan.PlannedCues?.Count;
            var sound = new CheckSound(
                await LoudnessAsync(a, pa, ct).ConfigureAwait(false),
                await LoudnessAsync(b, pb, ct).ConfigureAwait(false),
                expected,
                plan.PlannedCues is null ? null : await CueOnsetsAsync(dir, a, pa, plan.PlannedCues, ct).ConfigureAwait(false),
                plan.PlannedCues is null ? null : await CueOnsetsAsync(dir, b, pb, plan.PlannedCues, ct).ConfigureAwait(false));
            return new ParityCheckInput(edition, picture, sound, sources.NoParityDrops, sources.CutInsideSentence, sources.CutMidWord,
                sources.ConfigMembersSet, plan.AcceptedApproximations ?? []);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    /// <summary>Half-width (s) of the window searched around a planned cue.</summary>
    public const double CueWindowSec = 0.5;
    /// <summary>Sample rate of the cue correlation.</summary>
    public const int CueRate = 16000;
    /// <summary>At most this much of the cue's own sound is used as the template.</summary>
    public const double CueTemplateSec = 0.5;
    /// <summary>Normalised cross-correlation the cue's own sound must reach inside the film's window (speech alone scores far below it).</summary>
    public const double CueMinCorrelation = 0.3;
    /// <summary>UNCALIBRATED, like the picture bounds: 0.3 was chosen from synthetic tones and one speech clip. The report prints the cue check as uncalibrated until measured corpus pairs set it.</summary>
    public const bool CueCorrelationCalibrated = false;

    /// <summary>Decodes a window of a file to mono 16 kHz float PCM in <paramref name="outRaw"/>.</summary>
    public static IReadOnlyList<string> PcmArgs(string path, double startSec, double lengthSec, string outRaw) =>
    [
        "-hide_banner", "-nostdin", "-nostats", "-loglevel", "error", "-y",
        "-ss", startSec.ToString("0.###", CultureInfo.InvariantCulture), "-t", lengthSec.ToString("0.###", CultureInfo.InvariantCulture),
        .. UserMediaInputFormats.InputOptions(), "-i", path, "-map", "0:a:0", "-vn", "-ac", "1", "-ar", CueRate.ToString(CultureInfo.InvariantCulture), "-f", "f32le", outRaw,
    ];

    /// <summary>
    /// Finds where the cue's own sound sits in a signal: the lag with the highest normalised cross-correlation against the template.
    /// Returns (lag in samples, correlation), or null when the signal is shorter than the template.
    /// </summary>
    public static (int Lag, double Correlation)? Correlate(float[] signal, float[] template)
    {
        int m = template.Length, n = signal.Length;
        if (m == 0 || n < m)
        {
            return null;
        }
        double tEnergy = 0;
        foreach (float t in template)
        {
            tEnergy += (double)t * t;
        }
        if (tEnergy <= 1e-12)
        {
            return null;
        }
        var prefix = new double[n + 1];
        for (int i = 0; i < n; i++)
        {
            prefix[i + 1] = prefix[i] + (double)signal[i] * signal[i];
        }
        int bestLag = -1;
        double best = double.NegativeInfinity;
        for (int lag = 0; lag + m <= n; lag++)
        {
            double dot = 0;
            for (int k = 0; k < m; k++)
            {
                dot += (double)signal[lag + k] * template[k];
            }
            double sEnergy = prefix[lag + m] - prefix[lag];
            double ncc = sEnergy <= 1e-12 ? 0 : dot / Math.Sqrt(sEnergy * tEnergy);
            if (ncc > best)
            {
                best = ncc;
                bestLag = lag;
            }
        }
        return (bestLag, best);
    }

    private static float[] ReadPcm(string path)
    {
        if (!File.Exists(path))
        {
            return [];
        }
        byte[] bytes = File.ReadAllBytes(path);
        var f = new float[bytes.Length / 4];
        Buffer.BlockCopy(bytes, 0, f, 0, f.Length * 4);
        return f;
    }

    /// <summary>
    /// Measures each planned cue's onset in a film by correlating the film's audio near the planned time with the cue's own sound. A cue
    /// whose sound is not found there (or has no sound file) is left out, so the count then disagrees with the plan and the check fails.
    /// </summary>
    private async Task<IReadOnlyList<CheckCue>?> CueOnsetsAsync(string dir, string path, MediaProbeResult probe, IReadOnlyList<CheckPlannedCue> planned, CancellationToken ct)
    {
        if (planned.Count == 0)
        {
            return [];
        }
        if (string.IsNullOrEmpty(probe.AudioCodec))
        {
            return [];
        }
        var found = new List<CheckCue>();
        int index = 0;
        foreach (var cue in planned)
        {
            index++;
            if (string.IsNullOrWhiteSpace(cue.SoundPath) || !File.Exists(cue.SoundPath))
            {
                continue;
            }
            string ext = Path.GetExtension(cue.SoundPath);
            string sound = Path.Combine(dir, $"cue{index}{(ext.Length is > 0 and <= 5 ? ext : ".wav")}");
            File.Copy(cue.SoundPath, sound, true);
            string tRaw = Path.Combine(dir, $"cue{index}.template.raw"), wRaw = Path.Combine(dir, $"cue{index}.window.raw");
            double start = Math.Max(0, cue.OnsetSec - CueWindowSec);
            VideoToolResult t = await RunAsync(PcmArgs(sound, 0, CueTemplateSec, tRaw), ct).ConfigureAwait(false);
            VideoToolResult w = await RunAsync(PcmArgs(path, start, CueWindowSec * 2 + CueTemplateSec, wRaw), ct).ConfigureAwait(false);
            if (t.ExitCode != 0 || w.ExitCode != 0)
            {
                return null;
            }
            var hit = Correlate(ReadPcm(wRaw), ReadPcm(tRaw));
            if (hit is { } h && h.Correlation >= CueMinCorrelation)
            {
                found.Add(new CheckCue(cue.Id, start + (double)h.Lag / CueRate));
            }
        }
        return found;
    }

    private Task<VideoToolResult> RunAsync(IReadOnlyList<string> args, CancellationToken ct) => _runner.RunFfmpegAsync(args, ToolTimeout, ct);

    /// <summary>Loudness facts; null when the pass failed (the report then shows "not measured"). A film with no audio is a measured silence.</summary>
    private async Task<LoudnessFacts?> LoudnessAsync(string path, MediaProbeResult probe, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(probe.AudioCodec))
        {
            return new LoudnessFacts(null, null, null, Array.Empty<(double, double)>(), probe.DurationSec, false, false);
        }
        VideoToolResult r = await RunAsync(ReviewAudioFacts.MeasureArgs(path), ct).ConfigureAwait(false);
        ReviewAudioMeasurement? m = r.ExitCode == 0 && !r.TimedOut ? ReviewAudioFacts.Parse(r.StdErr) : null;
        return m?.IntegratedLufs is null
            ? null
            : new LoudnessFacts(m.IntegratedLufs, m.TruePeakDbtp, m.RangeLu, ReviewAudioFacts.Silences(m.Momentary), probe.DurationSec, true, false);
    }
}
