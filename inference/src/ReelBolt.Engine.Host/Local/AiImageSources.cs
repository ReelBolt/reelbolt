using System.Text.Json.Nodes;
using ReelBolt.Engine.Local;

namespace ReelBolt.Engine.Host.Local;

internal static class AiImageSources
{
    private const string MediaRefPrefix = "file:";
    private const string SourceName = "sourceImage";

    public static async Task<IResult?> AttachAsync(
        LocalStore store, Guid projectId, string capability, JsonObject parameters, string mode, IPictureConverter? converter, CancellationToken cancellationToken)
    {
        if (capability != AiCapabilityIds.Image)
        {
            return null;
        }

        parameters.Remove(SourceName);
        if (!(parameters["mode"] is JsonValue chosen && chosen.TryGetValue<string>(out var name) && string.Equals(name?.Trim(), "edit", StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        if (!(parameters["sourceFileId"] is JsonValue id && id.TryGetValue<string>(out var text) && Guid.TryParse(text.StartsWith(MediaRefPrefix, StringComparison.Ordinal) ? text[MediaRefPrefix.Length..] : text, out var fileId))
            || MediaRoutes.FindProject(store, projectId) is not { } project
            || store.ListFiles(projectId).FirstOrDefault(file => file.Id == fileId) is not { } record)
        {
            return Invalid();
        }

        var opened = ProjectFileOpener.Open(store, project, record);
        if (opened.Stream is null)
        {
            return Invalid();
        }

        var limit = AiImageLimits.SourceBytesFor(mode);
        byte[] bytes;
        using (var stream = opened.Stream)
        {
            if (stream.Length > AiImageLimits.OwnKeySourceBytes)
            {
                return TooLarge(limit);
            }

            bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
        }

        if (IsWebp(bytes))
        {
            if (converter is null)
            {
                return Invalid();
            }

            var converted = await converter.FromWebpAsync(bytes, limit, cancellationToken).ConfigureAwait(false);
            if (converted.Bytes is null)
            {
                return converted.Failure switch
                {
                    PictureConversionFailure.TooManyPixels => ApiResults.Flat(StatusCodes.Status400BadRequest, AiImageLimits.TooManyPixelsCode, AiImageLimits.TooManyPixelsMessage),
                    PictureConversionFailure.TooLarge => TooLarge(limit),
                    PictureConversionFailure.Busy => ApiResults.Flat(StatusCodes.Status409Conflict, AiImageLimits.ConverterBusyCode, AiImageLimits.ConverterBusyMessage),
                    _ => Invalid(),
                };
            }

            bytes = converted.Bytes;
        }

        if (!IsPngOrJpeg(bytes))
        {
            return Invalid();
        }

        if (bytes.Length > limit)
        {
            return TooLarge(limit);
        }

        parameters[SourceName] = Convert.ToBase64String(bytes);
        return null;
    }

    private static bool IsPngOrJpeg(byte[] bytes) =>
        bytes.Length >= 8 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47
        || bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF;

    private static bool IsWebp(byte[] bytes) =>
        bytes.Length >= 12 && bytes.AsSpan(0, 4).SequenceEqual("RIFF"u8) && bytes.AsSpan(8, 4).SequenceEqual("WEBP"u8);

    private static IResult TooLarge(long limit) =>
        ApiResults.Flat(StatusCodes.Status400BadRequest, AiImageLimits.SourceTooLargeCode, AiImageLimits.TooLargeMessage(limit));

    private static IResult Invalid() => ApiResults.Flat(StatusCodes.Status400BadRequest, AiImageLimits.SourceInvalidCode, AiImageLimits.SourceInvalidMessage);
}
