using System.Globalization;
using ReelBolt.Shared.Analysis;

namespace ReelBolt.WorkflowEngine.Services.Video;

/// <summary>The ffmpeg argument lists of the text pass. Every input is a customer's file, so each carries the file-only protocol and demuxer whitelist.</summary>
internal static class TextFfmpegArgs
{
    private static readonly string[] Base = ["-nostdin", "-hide_banner", "-y", "-loglevel", "error"];

    private static string N(double value) => value.ToString(CultureInfo.InvariantCulture);

    public static string[] CoarseSamples(string input, string outputRaw, int step, int width, int height, long maxSamples, int threads) =>
        [
            .. Base, .. UserMediaInputFormats.InputOptions(), "-threads", N(threads), "-i", input, "-an", "-sn",
            "-vf", $"select='not(mod(n,{step}))',scale={width}:{height}:flags=area,format=gray",
            "-fps_mode", "passthrough", "-frames:v", N(maxSamples), "-fs", N(maxSamples * width * height),
            "-f", "rawvideo", "-pix_fmt", "gray", outputRaw
        ];

    public static string[] Windows(string input, string outputRaw, string selectExpression, int width, int height, long maxFrames, int threads) =>
        [
            .. Base, .. UserMediaInputFormats.InputOptions(), "-threads", N(threads), "-i", input, "-an", "-sn",
            "-vf", $"{selectExpression},scale={width}:{height}:flags=area,format=gray",
            "-fps_mode", "passthrough", "-frames:v", N(maxFrames), "-fs", N(maxFrames * width * height),
            "-f", "rawvideo", "-pix_fmt", "gray", outputRaw
        ];

    public static string[] Crop(string input, string outputRaw, double atSec, TextSheetCell cell, int threads) =>
        [
            .. Base, .. UserMediaInputFormats.InputOptions(), "-threads", N(threads), "-ss", N(Math.Max(0, atSec)), "-i", input, "-an", "-sn",
            "-frames:v", "1",
            "-vf", $"crop={cell.CropW}:{cell.CropH}:{cell.CropX}:{cell.CropY},scale={cell.CellW}:{cell.CellH}:flags=lanczos,format=rgb24",
            "-f", "rawvideo", "-pix_fmt", "rgb24", outputRaw
        ];

    public static string[] Jpeg(string inputRaw, string outputJpeg, int width, int height) =>
        [
            .. Base, "-protocol_whitelist", "file", "-format_whitelist", "rawvideo", "-f", "rawvideo", "-pix_fmt", "rgb24", "-video_size", $"{width}x{height}", "-i", inputRaw,
            "-frames:v", "1", "-q:v", "3", outputJpeg
        ];
}

/// <summary>Reads equal-sized raw pictures one at a time from a file, so a long file is never held whole.</summary>
internal sealed class RawFrameReader(string path, int frameBytes) : IDisposable
{
    private readonly FileStream _stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan);

    public long FrameCount => _stream.Length / frameBytes;

    public byte[]? Next()
    {
        byte[] frame = new byte[frameBytes];
        int read = 0;
        while (read < frameBytes)
        {
            int got = _stream.Read(frame, read, frameBytes - read);
            if (got == 0)
                return null;
            read += got;
        }

        return frame;
    }

    public void Dispose() => _stream.Dispose();
}
