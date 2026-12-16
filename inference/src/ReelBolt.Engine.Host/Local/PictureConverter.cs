using ReelBolt.Engine.Local;
using ReelBolt.Shared.Moderation;

namespace ReelBolt.Engine.Host.Local;

/// <summary>Why a picture could not be converted.</summary>
public enum PictureConversionFailure
{
    None,
    Invalid,
    TooManyPixels,
    TooLarge,
    Busy,
}

/// <summary>A converted picture, or the reason there is none.</summary>
public sealed record PictureConversion(byte[]? Bytes, PictureConversionFailure Failure)
{
    public static PictureConversion Of(byte[] bytes) => new(bytes, PictureConversionFailure.None);

    public static PictureConversion Refused(PictureConversionFailure failure) => new(null, failure);
}

/// <summary>Turns a WebP picture into a PNG (when it has transparency) or a JPEG of at most the given size, for providers that take only PNG or JPEG.</summary>
public interface IPictureConverter
{
    Task<PictureConversion> FromWebpAsync(byte[] webp, long maxBytes, CancellationToken cancellationToken);
}

/// <summary>Converts with the engine's own ffmpeg: a fixed WebP demuxer, one frame, bounded decoded dimensions, a bounded run time, and an output that is never read past the size allowed, in a private scratch folder.</summary>
public sealed class FfmpegPictureConverter(string ffmpegPath, string scratchRoot, IProcessRunner runner, int maxConcurrent = FfmpegPictureConverter.DefaultConcurrency, TimeSpan? slotWait = null) : IPictureConverter
{
    /// <summary>The most pixels a WebP source may hold, read from its header before ffmpeg is started.</summary>
    public const long MaxSourcePixels = 40_000_000;
    /// <summary>The decoder's own pixel limit, a backstop for a header that lies. It sits above <see cref="MaxSourcePixels"/> because a decoder may count a picture at its block-aligned size.</summary>
    public const long DecoderMaxPixels = 42_000_000;
    public const int DefaultConcurrency = 2;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);
    private static readonly string[] JpegQualitySteps = ["3", "7", "14", "31"];
    private readonly SemaphoreSlim _slots = new(maxConcurrent, maxConcurrent);

    public static (int Width, int Height)? DimensionsOf(byte[] webp)
    {
        if (webp.Length < 30)
        {
            return null;
        }

        var chunk = System.Text.Encoding.ASCII.GetString(webp, 12, 4);
        switch (chunk)
        {
            case "VP8X":
                return (ThreeByteLe(webp, 24) + 1, ThreeByteLe(webp, 27) + 1);
            case "VP8L" when webp[20] == 0x2F:
                var bits = BitConverter.ToUInt32(webp, 21);
                return ((int)(bits & 0x3FFF) + 1, (int)((bits >> 14) & 0x3FFF) + 1);
            case "VP8 " when webp[23] == 0x9D && webp[24] == 0x01 && webp[25] == 0x2A:
                return (BitConverter.ToUInt16(webp, 26) & 0x3FFF, BitConverter.ToUInt16(webp, 28) & 0x3FFF);
            default:
                return null;
        }
    }

    public async Task<PictureConversion> FromWebpAsync(byte[] webp, long maxBytes, CancellationToken cancellationToken)
    {
        if (DimensionsOf(webp) is not { } size || size.Width < 1 || size.Height < 1)
        {
            return PictureConversion.Refused(PictureConversionFailure.Invalid);
        }

        if ((long)size.Width * size.Height > MaxSourcePixels)
        {
            return PictureConversion.Refused(PictureConversionFailure.TooManyPixels);
        }

        if (!await _slots.WaitAsync(slotWait ?? Timeout, cancellationToken).ConfigureAwait(false))
        {
            return PictureConversion.Refused(PictureConversionFailure.Busy);
        }

        try
        {
            return await ConvertAsync(webp, maxBytes, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _slots.Release();
        }
    }

    private static int ThreeByteLe(byte[] bytes, int offset) => bytes[offset] | (bytes[offset + 1] << 8) | (bytes[offset + 2] << 16);

    private static bool HasAlpha(byte[] webp) => System.Text.Encoding.ASCII.GetString(webp, 12, 4) switch
    {
        "VP8X" => (webp[20] & 0x10) != 0,
        "VP8L" => (BitConverter.ToUInt32(webp, 21) & (1u << 28)) != 0,
        _ => false,
    };

    private static IReadOnlyList<(string FileName, IReadOnlyList<string> Encoding)> Attempts(byte[] webp) =>
        HasAlpha(webp)
            ? [("out.png", ["-c:v", "png"])]
            : JpegQualitySteps.Select(quality => ("out.jpg", (IReadOnlyList<string>)["-c:v", "mjpeg", "-pix_fmt", "yuvj420p", "-q:v", quality])).ToList();

    private async Task<PictureConversion> ConvertAsync(byte[] webp, long maxBytes, CancellationToken cancellationToken)
    {
        var folder = Path.Combine(scratchRoot, "pic-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(folder);
            var input = Path.Combine(folder, "in.webp");
            await File.WriteAllBytesAsync(input, webp, cancellationToken).ConfigureAwait(false);
            var started = System.Diagnostics.Stopwatch.StartNew();
            foreach (var (fileName, encoding) in Attempts(webp))
            {
                var remaining = Timeout - started.Elapsed;
                if (remaining <= TimeSpan.Zero)
                {
                    break;
                }

                var output = Path.Combine(folder, fileName);
                var result = await runner.RunAsync(
                    string.IsNullOrWhiteSpace(ffmpegPath) ? "ffmpeg" : ffmpegPath,
                    ["-nostdin", "-hide_banner", "-v", "error", "-protocol_whitelist", "file", "-max_pixels", DecoderMaxPixels.ToString(System.Globalization.CultureInfo.InvariantCulture), "-f", "webp_pipe", "-i", input, "-frames:v", "1", .. encoding, "-y", output],
                    remaining, cancellationToken).ConfigureAwait(false);
                if (!result.Succeeded)
                {
                    return PictureConversion.Refused(FailureOf(result));
                }

                if (!File.Exists(output))
                {
                    return PictureConversion.Refused(PictureConversionFailure.Invalid);
                }

                var picture = await ReadWithinAsync(output, maxBytes, cancellationToken).ConfigureAwait(false);
                File.Delete(output);
                if (picture is { Length: 0 })
                {
                    return PictureConversion.Refused(PictureConversionFailure.Invalid);
                }

                if (picture is not null)
                {
                    return PictureConversion.Of(picture);
                }
            }

            return PictureConversion.Refused(started.Elapsed < Timeout ? PictureConversionFailure.TooLarge : PictureConversionFailure.Busy);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            return PictureConversion.Refused(PictureConversionFailure.Invalid);
        }
        finally
        {
            try
            {
                Directory.Delete(folder, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    private static PictureConversionFailure FailureOf(ProcessRunResult result)
    {
        if (result.Transient)
        {
            return PictureConversionFailure.Busy;
        }

        var overPixelLimit = (result.StdErr ?? string.Empty).Split('\n')
            .Any(line => line.Length > 0 && !char.IsWhiteSpace(line[0]) && line.Contains("exceeds specified max pixel count", StringComparison.Ordinal));
        return overPixelLimit ? PictureConversionFailure.TooManyPixels : PictureConversionFailure.Invalid;
    }

    private static async Task<byte[]?> ReadWithinAsync(string path, long maxBytes, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var kept = new MemoryStream();
        var buffer = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (kept.Length + read > maxBytes)
            {
                return null;
            }

            kept.Write(buffer, 0, read);
        }

        return kept.ToArray();
    }
}
