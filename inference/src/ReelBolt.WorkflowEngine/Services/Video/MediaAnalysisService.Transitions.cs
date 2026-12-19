using System.Diagnostics;
using System.Globalization;
using Microsoft.Extensions.Options;
using ReelBolt.Shared.Analysis;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.IntegrationEvents;

namespace ReelBolt.WorkflowEngine.Services.Video;

/// <summary>
/// The <c>transitions</c> screening kind: every boundary of one file, frame exact and typed. One ffmpeg pass decodes every frame
/// as a 32x18 grey thumbnail (<c>-fps_mode passthrough</c>, so frame N is the Nth decoded frame), and
/// <see cref="TransitionTyper"/> finds and types the boundaries from them.
/// </summary>
public sealed class TransitionsScreeningProducer(IVideoToolRunner runner, IOptions<VideoEditingOptions> options) : IScreeningProducer
{
    /// <summary>
    /// Two hours at 30 fps; past it the kind is refused by name instead of degrading. The decode is 124 MB of thumbnails at most,
    /// and the producer holds two such copies in memory at peak — the read buffer and the typer's signal copy — plus the per-frame
    /// arrays, so about 264 MB.
    /// </summary>
    public const int MaxFrames = 216_000;

    public string Kind => MediaAnalysisKinds.Transitions;

    public async Task<MediaAnalysisKindOutcome> RunAsync(ScreeningRun run, CancellationToken ct)
    {
        Stopwatch clock = Stopwatch.StartNew();
        MediaProbeResult source = run.Source;
        if (source.Width <= 0 || source.Height <= 0)
        {
            return new MediaAnalysisKindOutcome(Kind, false, null, null, TransitionsFormat.NoPicture, null, false, NotApplicable: true);
        }

        if (source.FpsNum <= 0 || source.FpsDen <= 0)
        {
            return Fail(TransitionsFormat.NoFrameRate);
        }

        if (source.DurationSec * source.FpsNum / source.FpsDen > MaxFrames)
        {
            return Fail(TransitionsFormat.SourceTooLong);
        }

        VideoEditingOptions o = options.Value;
        string scratch = Path.Combine(string.IsNullOrWhiteSpace(o.ScratchPath) ? Path.GetTempPath() : o.ScratchPath, $"transitions-{Guid.NewGuid():N}.gray");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(scratch)!);
            double? startTime = await StartTimeAsync(run.LocalPath, ct).ConfigureAwait(false);
            VideoToolResult decoded = await runner
                .RunFfmpegAsync(BuildArgs(run.LocalPath, o.FfmpegThreads, scratch), SourceTimeoutPolicy.Analyze(o), ct)
                .ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (!decoded.Succeeded || !File.Exists(scratch))
            {
                return Fail(TransitionsFormat.DecodeFailed);
            }

            long length = new FileInfo(scratch).Length;
            if (length > (long)MaxFrames * TransitionTyper.ThumbPixels)
            {
                return Fail(TransitionsFormat.SourceTooLong);
            }

            byte[] thumbs = await File.ReadAllBytesAsync(scratch, ct).ConfigureAwait(false);
            double fps = source.FpsNum / (double)source.FpsDen;
            TransitionAnalysis analysis = TransitionTyper.Analyse(thumbs, fps);
            TransitionsResult result = TransitionsResultBuilder.Build(analysis, source.FpsNum, source.FpsDen, startTime ?? 0, startTime is null ? ["streamStartTime"] : []);
            return new MediaAnalysisKindOutcome(
                Kind,
                true,
                TransitionsResultBuilder.Serialize(result),
                System.Text.Json.JsonSerializer.Serialize(
                    new
                    {
                        boundaryCount = result.Boundaries.Count,
                        shotCount = result.Shots.Count,
                        frameCount = result.FrameCount,
                    },
                    TransitionsFormat.Json),
                null,
                clock.Elapsed.TotalSeconds,
                false);
        }
        finally
        {
            TryDelete(scratch);
        }
    }

    public static string[] BuildArgs(string inputPath, int threads, string outputPath) =>
    [
        "-nostdin", "-hide_banner", "-y", "-loglevel", "error",
        .. UserMediaInputFormats.InputOptions(),
        "-threads", threads.ToString(CultureInfo.InvariantCulture),
        "-i", inputPath,
        "-an", "-sn",
        "-map", "0:v:0",
        "-vf", $"scale={TransitionTyper.ThumbWidth}:{TransitionTyper.ThumbHeight}:flags=area,format=gray",
        "-fps_mode", "passthrough",
        "-frames:v", (MaxFrames + 1).ToString(CultureInfo.InvariantCulture),
        "-f", "rawvideo",
        outputPath,
    ];

    private async Task<double?> StartTimeAsync(string path, CancellationToken ct)
    {
        VideoToolResult probed = await runner
            .RunFfprobeAsync(
                ["-v", "error", "-select_streams", "v:0", "-protocol_whitelist", "file", "-format_whitelist", UserMediaInputFormats.Whitelist, "-show_entries", "stream=start_time", "-of", "default=noprint_wrappers=1:nokey=1", path],
                TimeSpan.FromSeconds(60),
                ct)
            .ConfigureAwait(false);
        return probed.Succeeded
            && double.TryParse(probed.StdOut.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double start)
            && double.IsFinite(start)
                ? start
                : null;
    }

    private MediaAnalysisKindOutcome Fail(string code) => new(Kind, false, null, null, code, null, false);

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
