using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace ReelBolt.Engine.Local.Bridge;

/// <summary>What an image request asks for, once it has been read and checked.</summary>
internal sealed record AiImageRequest(string Mode, string Prompt, string? AspectRatio, string? SourceBase64)
{
    public bool IsEdit => Mode == AiImageParameters.EditMode;
}

internal static partial class AiImageParameters
{
    public const string GenerateMode = "generate";
    public const string EditMode = "edit";
    public const string SourceName = "sourceImage";
    public const int MaxPromptChars = 4000;

    public static readonly IReadOnlyList<string> HostedRatios = ["1:1", "16:9", "9:16", "4:3", "3:4"];

    public static AiImageRequest Read(JsonObject parameters, IReadOnlyList<string>? allowedRatios, long maxSourceBytes = AiImageLimits.OwnKeySourceBytes)
    {
        var mode = AiParameters.Token(parameters, "mode", 16)?.ToLowerInvariant();
        if (mode is not (GenerateMode or EditMode))
        {
            throw new AiParameterException("'mode' must be generate or edit.");
        }

        var prompt = AiParameters.RequiredText(parameters, "prompt", MaxPromptChars, $"Describe the picture, up to {MaxPromptChars} characters.");
        var ratio = AiParameters.Token(parameters, "aspectRatio", 8);
        if (ratio is not null && !(allowedRatios is null ? RatioPattern().IsMatch(ratio) : allowedRatios.Contains(ratio)))
        {
            throw new AiParameterException(allowedRatios is null ? "'aspectRatio' must look like 16:9." : $"The aspect ratio must be one of {string.Join(", ", allowedRatios)}.");
        }

        var source = AiParameters.Optional(parameters, SourceName);
        if (mode == EditMode)
        {
            source = ValidSource(source, maxSourceBytes);
        }
        else
        {
            source = null;
        }

        return new AiImageRequest(mode, prompt, ratio, source);
    }

    public static string ContentTypeOf(ReadOnlySpan<byte> bytes) =>
        bytes.Length >= 8 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47 ? "image/png"
        : bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF ? "image/jpeg"
        : "application/octet-stream";

    public static string ExtensionOf(ReadOnlySpan<byte> bytes) =>
        IsWebp(bytes) ? ".webp" : SniffedExtension(bytes) ?? (ContentTypeOf(bytes) switch { "image/jpeg" => ".jpg", "image/png" => ".png", _ => AiJobs.UnrecognisedExtension });

    private static bool IsWebp(ReadOnlySpan<byte> bytes) =>
        bytes.Length >= 12 && bytes[..4].SequenceEqual("RIFF"u8) && bytes.Slice(8, 4).SequenceEqual("WEBP"u8);

    private static string? SniffedExtension(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length >= 6 && bytes[..4].SequenceEqual("GIF8"u8))
        {
            return ".gif";
        }

        if (bytes.Length >= 4 && (bytes[..4].SequenceEqual(new byte[] { 0x49, 0x49, 0x2A, 0x00 }) || bytes[..4].SequenceEqual(new byte[] { 0x4D, 0x4D, 0x00, 0x2A })))
        {
            return ".tif";
        }

        if (bytes.Length >= 2 && bytes[0] == (byte)'B' && bytes[1] == (byte)'M')
        {
            return ".bmp";
        }

        if (bytes.Length >= 12 && bytes.Slice(4, 4).SequenceEqual("ftyp"u8))
        {
            var brand = bytes.Slice(8, 4);
            return brand.SequenceEqual("avif"u8) || brand.SequenceEqual("avis"u8) ? ".avif" : ".heic";
        }

        return null;
    }

    private static string ValidSource(string? base64, long maxBytes)
    {
        if (string.IsNullOrWhiteSpace(base64))
        {
            throw new AiParameterException(AiImageLimits.SourceInvalidMessage, AiImageLimits.SourceInvalidCode);
        }

        if (base64.Length / 4L * 3 > maxBytes + 3)
        {
            throw TooLarge(maxBytes);
        }

        var buffer = new byte[base64.Length];
        if (!Convert.TryFromBase64String(base64, buffer, out var written) || ContentTypeOf(buffer.AsSpan(0, written)) == "application/octet-stream")
        {
            throw new AiParameterException(AiImageLimits.SourceInvalidMessage, AiImageLimits.SourceInvalidCode);
        }

        if (written > maxBytes)
        {
            throw TooLarge(maxBytes);
        }

        return base64;
    }

    private static AiParameterException TooLarge(long maxBytes) =>
        new(AiImageLimits.TooLargeMessage(maxBytes), AiImageLimits.SourceTooLargeCode);

    [GeneratedRegex(@"^\d{1,2}:\d{1,2}$", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex RatioPattern();
}
