using ReelBolt.Inference.Api.Services.Storage;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Inference;
using ReelBolt.Shared.Metering;
using ReelBolt.Shared.Workflows;

namespace ReelBolt.Inference.Api.Services.DeviceCloud;

public sealed record DeviceCloudImageSource(byte[] Bytes, string ContentType);

public static class DeviceCloudImages
{
    public const string GenerateMode = "generate";
    public const string EditMode = "edit";
    public const string PngType = "image/png";
    public const string JpegType = "image/jpeg";
    public const string WebpType = "image/webp";
    public const string SourceCategory = "agentFiles";

    public static readonly IReadOnlyList<string> AspectRatios = ["1:1", "16:9", "9:16", "4:3", "3:4"];

    private static readonly byte[] PngMagic = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private static readonly byte[] JpegMagic = [0xFF, 0xD8, 0xFF];

    public const string OctetType = "application/octet-stream";

    public static readonly IReadOnlyList<string> ResultTypes =
        [PngType, JpegType, WebpType, "image/gif", "image/bmp", "image/avif", "image/heic", "image/tiff", OctetType];

    public static string ResolveModel(bool editing, ResolvedImageProvider provider) =>
        ImageGenerateCreditPricing.ResolveModel(editing ? ImageGenerateMode.Edit : ImageGenerateMode.Generate, provider);

    public static long? ExpectedPixels(ResolvedImageProvider provider, string model, bool editing, DeviceCloudImageSource? source)
    {
        long? documented = OutputSizePricing.MaxOutputPixels(provider.Kind, model) is { } max and > 0 ? max : null;
        if (!editing) return documented;
        long sourcePixels = source is not null && ImageHeader.TryReadDimensions(source.Bytes, out int width, out int height)
            ? OutputSizePricing.GridPixels(width, height)
            : 0;
        long largest = Math.Max(sourcePixels, documented ?? 0);
        return largest > 0 ? largest : null;
    }

    public static string? Sniff(ReadOnlySpan<byte> bytes)
    {
        if (bytes.StartsWith(PngMagic)) return PngType;
        return bytes.StartsWith(JpegMagic) ? JpegType : null;
    }

    public static string SniffResult(ReadOnlySpan<byte> bytes)
    {
        if (Sniff(bytes) is { } known) return known;
        if (bytes.Length >= 12 && bytes[..4].SequenceEqual("RIFF"u8) && bytes.Slice(8, 4).SequenceEqual("WEBP"u8)) return WebpType;
        if (bytes.StartsWith("GIF87a"u8) || bytes.StartsWith("GIF89a"u8)) return "image/gif";
        if (bytes.StartsWith("BM"u8) && bytes.Length >= 26) return "image/bmp";
        if (bytes.StartsWith("II*\0"u8) || bytes.StartsWith("MM\0*"u8)) return "image/tiff";
        if (bytes.Length >= 12 && bytes.Slice(4, 4).SequenceEqual("ftyp"u8))
        {
            ReadOnlySpan<byte> brand = bytes.Slice(8, 4);
            if (brand.SequenceEqual("avif"u8) || brand.SequenceEqual("avis"u8)) return "image/avif";
            if (brand.SequenceEqual("heic"u8) || brand.SequenceEqual("heix"u8) || brand.SequenceEqual("mif1"u8)
                || brand.SequenceEqual("msf1"u8) || brand.SequenceEqual("heim"u8) || brand.SequenceEqual("heis"u8)) return "image/heic";
        }

        return OctetType;
    }

    public static string FileNameFor(string? contentType) => contentType switch
    {
        JpegType => "image.jpg",
        WebpType => "image.webp",
        "image/gif" => "image.gif",
        "image/bmp" => "image.bmp",
        "image/avif" => "image.avif",
        "image/heic" => "image.heic",
        "image/tiff" => "image.tif",
        OctetType => "image.bin",
        _ => "image.png"
    };

    public static DeviceCloudOutcome<DeviceCloudImageSource> DecodeSource(string encoded, DeviceCloudOptions limits)
    {
        int maxBytes = limits.MaxImageSourceBytes;
        string text = encoded.Trim();
        if (text.Length / 4 * 3 > maxBytes + 3)
            return DeviceCloudOutcome<DeviceCloudImageSource>.Refused(TooLarge(maxBytes));
        Span<byte> buffer = new byte[text.Length / 4 * 3 + 3];
        if (!Convert.TryFromBase64String(text, buffer, out int written))
            return DeviceCloudOutcome<DeviceCloudImageSource>.Refused(Invalid());
        if (written > maxBytes) return DeviceCloudOutcome<DeviceCloudImageSource>.Refused(TooLarge(maxBytes));
        byte[] bytes = buffer[..written].ToArray();
        if (Sniff(bytes) is not { } type || !ImageHeader.TryReadDimensions(bytes, out int width, out int height))
            return DeviceCloudOutcome<DeviceCloudImageSource>.Refused(Invalid());
        return width > limits.MaxImageSourceSide || height > limits.MaxImageSourceSide || (long)width * height > limits.MaxImageSourcePixels
            ? DeviceCloudOutcome<DeviceCloudImageSource>.Refused(TooBig(limits))
            : DeviceCloudOutcome<DeviceCloudImageSource>.Of(new DeviceCloudImageSource(bytes, type));
    }

    public static async Task<string> StageAsync(
        IFileStorageService storage, Guid jobId, DeviceCloudImageSource source, CancellationToken ct)
    {
        using MemoryStream content = new(source.Bytes);
        StoredFileObject stored = await storage.UploadAsync(
            jobId, Guid.NewGuid(), content, FileNameFor(source.ContentType), source.ContentType, null, ct, SourceCategory);
        return stored.StorageKey;
    }

    public static async Task<string?> ReadDataUriAsync(
        IFileStorageService storage, Guid jobId, string sourceKey, CancellationToken ct)
    {
        try
        {
            await using Stream stream = await storage.DownloadAsync(jobId, sourceKey, ct);
            using MemoryStream copy = new();
            await stream.CopyToAsync(copy, ct);
            byte[] bytes = copy.ToArray();
            return Sniff(bytes) is { } type ? $"data:{type};base64,{Convert.ToBase64String(bytes)}" : null;
        }
        catch (Exception ex) when (ex is FileNotFoundException || ex is Amazon.S3.AmazonS3Exception { StatusCode: System.Net.HttpStatusCode.NotFound })
        {
            return null;
        }
    }

    public static async Task DeleteSourceAsync(
        IFileStorageService? storage, DeviceCloudWork? work, Guid jobId, ILogger logger)
    {
        if (storage is null || work?.SourceKey is not { } key) return;
        try
        {
            await storage.DeleteAsync(jobId, key, CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not remove the source picture of device cloud job {JobId}", jobId);
        }
    }

    public static DeviceCloudRefusal Invalid() => new(
        StatusCodes.Status400BadRequest,
        DeviceCloudCodes.ImageSourceInvalid,
        "The source picture must be a PNG or JPEG sent as base64.");

    public static DeviceCloudRefusal TooBig(DeviceCloudOptions limits) => new(
        StatusCodes.Status400BadRequest,
        DeviceCloudCodes.ImageSourceTooLarge,
        $"The source picture is larger than {limits.MaxImageSourceSide} pixels on a side or {limits.MaxImageSourcePixels / 1_000_000} megapixels.");

    public static DeviceCloudRefusal TooLarge(int maxBytes) => new(
        StatusCodes.Status400BadRequest,
        DeviceCloudCodes.ImageSourceTooLarge,
        $"The source picture is larger than {maxBytes / 1024} KiB.");
}
