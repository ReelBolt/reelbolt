using Microsoft.AspNetCore.StaticFiles;
using ReelBolt.Shared.Storage;

namespace ReelBolt.Engine.Host.Local;

internal readonly record struct ServedMedia(string ContentType, bool Inline);

internal static class MediaTypes
{
    public const string Fallback = "application/octet-stream";

    private static readonly FileExtensionContentTypeProvider Provider = new();

    private static readonly HashSet<string> PassiveImages = new(StringComparer.OrdinalIgnoreCase)
    {
        "image/png", "image/jpeg", "image/gif", "image/webp", "image/avif", "image/bmp",
    };

    public static string For(string relPath) =>
        Provider.TryGetContentType(relPath, out var type) ? type : Path.GetExtension(relPath).ToLowerInvariant() switch
        {
            ".flac" => "audio/flac",
            ".opus" => "audio/ogg",
            _ => Fallback,
        };

    public static ServedMedia Serve(string relPath, FileStream stream)
    {
        if (TransportStreamMimeSniffer.IsAmbiguousName(relPath) || Path.GetExtension(relPath).Equals(".m2ts", StringComparison.OrdinalIgnoreCase))
        {
            return MediaSignatures.IsTransportStream(stream) ? new ServedMedia(TransportStreamMimeSniffer.TransportStreamMimeType, true) : new ServedMedia(Fallback, false);
        }

        var type = For(relPath);
        return IsPassive(type) && MediaSignatures.Matches(type, stream) ? new ServedMedia(type, true) : new ServedMedia(Fallback, false);
    }

    public static bool IsPassive(string contentType) =>
        contentType.StartsWith("video/", StringComparison.OrdinalIgnoreCase)
        || contentType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase)
        || PassiveImages.Contains(contentType);
}
