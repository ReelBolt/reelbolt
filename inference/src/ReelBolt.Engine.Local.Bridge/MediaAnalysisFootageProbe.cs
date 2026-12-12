using System.ComponentModel;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ReelBolt.WorkflowEngine.Services.Video;

namespace ReelBolt.Engine.Local.Bridge;

/// <summary>An <see cref="IFootageProbe"/> over the hosted <see cref="FfprobeMediaProbe"/>.</summary>
public sealed class MediaAnalysisFootageProbe : IFootageProbe
{
    private readonly IMediaProbe _probe;

    public MediaAnalysisFootageProbe(FootageToolPaths? tools = null)
    {
        var editing = new VideoEditingOptions();
        if (!string.IsNullOrWhiteSpace(tools?.Ffmpeg))
        {
            editing.FfmpegPath = tools.Ffmpeg;
        }

        if (!string.IsNullOrWhiteSpace(tools?.Ffprobe))
        {
            editing.FfprobePath = tools.Ffprobe;
        }

        _probe = new FfprobeMediaProbe(new FfmpegVideoToolRunner(editing, NullLogger<FfmpegVideoToolRunner>.Instance), editing, NullLogger<FfprobeMediaProbe>.Instance);
    }

    public async Task<FootageProbeOutcome> ProbeAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            var result = await _probe.ProbeAsync(path, cancellationToken).ConfigureAwait(false);
            var hasVideo = result.Width > 0 && result.Height > 0 && !string.IsNullOrWhiteSpace(result.VideoCodec);
            var hasAudio = !string.IsNullOrWhiteSpace(result.AudioCodec);
            var json = JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["durationSec"] = result.DurationSec,
                ["fpsNum"] = result.FpsNum,
                ["fpsDen"] = result.FpsDen,
                ["width"] = result.Width,
                ["height"] = result.Height,
                ["videoCodec"] = result.VideoCodec,
                ["audioCodec"] = result.AudioCodec,
                ["container"] = result.Container,
                ["audioChannels"] = result.AudioChannels,
                ["audioSampleRateHz"] = result.AudioSampleRate,
                ["bitrateBps"] = result.BitrateBps,
                ["hasAudio"] = hasAudio,
            });
            return new FootageProbeOutcome(true, null, json, hasVideo, hasAudio);
        }
        catch (Win32Exception)
        {
            return FootageProbeOutcome.Unavailable(LocalErrorCodes.FfprobeNotFound);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return FootageProbeOutcome.Unavailable(LocalErrorCodes.FfprobeFailed);
        }
    }
}
