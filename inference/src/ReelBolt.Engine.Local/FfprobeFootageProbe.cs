using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

namespace ReelBolt.Engine.Local;

/// <summary>Settings for <see cref="FfprobeFootageProbe"/>.</summary>
public sealed class FfprobeOptions
{
    public string? FfprobePath { get; set; }

    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(30);

    public string FormatWhitelist { get; set; } =
        "mov,mp4,m4a,3gp,3g2,mj2,matroska,webm,avi,mpegts,mpeg,flv,asf,ogg,wav,flac,mp3,aac,ac3,aiff,image2,png_pipe,jpeg_pipe,webp_pipe,gif";
}

/// <summary>Runs <c>ffprobe</c> with a format whitelist and a timeout; a missing binary is a result, not a crash.</summary>
public sealed class FfprobeFootageProbe : IFootageProbe
{
    public const int MaxOutputChars = 1024 * 1024;

    private readonly FfprobeOptions _options;

    public FfprobeFootageProbe(FfprobeOptions? options = null)
    {
        _options = options ?? new FfprobeOptions();
    }

    public async Task<FootageProbeOutcome> ProbeAsync(string path, CancellationToken cancellationToken)
    {
        var info = new ProcessStartInfo(string.IsNullOrWhiteSpace(_options.FfprobePath) ? "ffprobe" : _options.FfprobePath)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in new[]
                 {
                     "-v", "error", "-print_format", "json", "-show_format", "-show_streams",
                     "-protocol_whitelist", "file", "-format_whitelist", _options.FormatWhitelist, "-i", path,
                 })
        {
            info.ArgumentList.Add(argument);
        }

        Process process;
        try
        {
            process = Process.Start(info) ?? throw new Win32Exception();
        }
        catch (Win32Exception)
        {
            return FootageProbeOutcome.Unavailable(LocalErrorCodes.FfprobeNotFound);
        }

        using (process)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(_options.Timeout);
            var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null, timeout.Token);
            try
            {
                var json = await ReadCappedAsync(process.StandardOutput, timeout.Token).ConfigureAwait(false);
                if (json is null)
                {
                    return FootageProbeOutcome.Unavailable(LocalErrorCodes.FfprobeFailed);
                }

                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                await errors.ConfigureAwait(false);
                return process.ExitCode == 0
                    ? Summarize(json)
                    : FootageProbeOutcome.Unavailable(LocalErrorCodes.FfprobeFailed);
            }
            catch (OperationCanceledException)
            {
                TryKill(process);
                if (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }

                return FootageProbeOutcome.Unavailable(LocalErrorCodes.FfprobeTimeout);
            }
            catch (JsonException)
            {
                return FootageProbeOutcome.Unavailable(LocalErrorCodes.FfprobeFailed);
            }
            finally
            {
                TryKill(process);
            }
        }
    }

    private static async Task<string?> ReadCappedAsync(StreamReader reader, CancellationToken cancellationToken)
    {
        var builder = new System.Text.StringBuilder();
        var buffer = new char[8192];
        int read;
        while ((read = await reader.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false)) > 0)
        {
            builder.Append(buffer, 0, read);
            if (builder.Length > MaxOutputChars)
            {
                return null;
            }
        }

        return builder.ToString();
    }

    private static FootageProbeOutcome Summarize(string ffprobeJson)
    {
        using var document = JsonDocument.Parse(ffprobeJson);
        var root = document.RootElement;
        var streams = root.TryGetProperty("streams", out var s) && s.ValueKind == JsonValueKind.Array
            ? s.EnumerateArray().ToList()
            : [];
        var video = streams.FirstOrDefault(x => Text(x, "codec_type") == "video" && Number(x, "disposition", "attached_pic") != 1);
        var audio = streams.FirstOrDefault(x => Text(x, "codec_type") == "audio");
        var hasVideo = video.ValueKind == JsonValueKind.Object;
        var hasAudio = audio.ValueKind == JsonValueKind.Object;
        var format = root.TryGetProperty("format", out var f) ? f : default;
        var (fpsNum, fpsDen) = hasVideo ? Fraction(Text(video, "avg_frame_rate") ?? Text(video, "r_frame_rate")) : (0, 1);

        var summary = new Dictionary<string, object?>
        {
            ["durationSec"] = ParseDouble(Text(format, "duration")) ?? 0d,
            ["fpsNum"] = fpsNum,
            ["fpsDen"] = fpsDen,
            ["width"] = hasVideo ? Integer(video, "width") ?? 0 : 0,
            ["height"] = hasVideo ? Integer(video, "height") ?? 0 : 0,
            ["videoCodec"] = hasVideo ? Text(video, "codec_name") : null,
            ["audioCodec"] = hasAudio ? Text(audio, "codec_name") : null,
            ["container"] = Text(format, "format_name"),
            ["audioChannels"] = hasAudio ? Integer(audio, "channels") : null,
            ["audioSampleRateHz"] = hasAudio ? ParseInt(Text(audio, "sample_rate")) : null,
            ["bitrateBps"] = ParseLong(Text(format, "bit_rate")),
            ["hasAudio"] = hasAudio,
        };
        return new FootageProbeOutcome(true, null, JsonSerializer.Serialize(summary), hasVideo, hasAudio);
    }

    private static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static int? Integer(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.TryGetInt32(out var number)
            ? number
            : null;

    private static int? Number(JsonElement element, string parent, string name) =>
        element.TryGetProperty(parent, out var inner) ? Integer(inner, name) : null;

    private static double? ParseDouble(string? value) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ? number : null;

    private static int? ParseInt(string? value) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) ? number : null;

    private static long? ParseLong(string? value) =>
        long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) ? number : null;

    private static (int Num, int Den) Fraction(string? value)
    {
        var parts = (value ?? string.Empty).Split('/');
        if (parts.Length == 2
            && int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var num)
            && int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var den)
            && den > 0)
        {
            return (num, den);
        }

        return (0, 1);
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
        }
    }
}
