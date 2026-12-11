using System.Collections.Frozen;

namespace ReelBolt.WorkflowEngine.Services.Video;

public static class SafeMediaExtensions
{
    /// <summary>
    /// The scratch copy's extension: the storage key's own when it is a known media container (so
    /// ffmpeg's demuxer selection has a hint), the neutral <c>.bin</c> for any other extension, and
    /// none when the key has none. Never a path fragment, and never a playlist or list extension
    /// (<c>.m3u8</c>, <c>.ffconcat</c>, <c>.txt</c>, ...): those name the demuxers that open other
    /// files (security MI-2). ffmpeg identifies the real container from the content regardless, and
    /// the demuxer whitelist refuses anything that is not a media container.
    /// </summary>
    public static string SafeExtension(string? storageKey)
    {
        if (string.IsNullOrWhiteSpace(storageKey))
            return string.Empty;

        string extension = Path.GetExtension(storageKey);
        if (extension.Length == 0)
            return string.Empty;

        return MediaExtensions.Contains(extension) ? extension : NeutralExtension;
    }

    public const string NeutralExtension = ".bin";

    public static IReadOnlySet<string> MediaExtensions { get; } = new[]
    {
        ".mp4", ".m4v", ".mov", ".m4a", ".3gp", ".3g2", ".mkv", ".webm", ".mp3", ".wav", ".aac",
        ".flac", ".ogg", ".oga", ".opus", ".avi", ".ts", ".mts", ".m2ts", ".mpg", ".mpeg", ".flv",
        ".wmv", ".wma", ".asf", ".aif", ".aiff", ".caf", ".mxf"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);
}
