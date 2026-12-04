using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace ReelBolt.Shared.Inference;

/// <summary>
/// Adapts the URL-based <see cref="FalAiScribeTranscriptionClient"/> to <see cref="ITranscriptionClient"/> for the
/// stream-based transcription pipeline: it uploads the WAV to fal's CDN, then asks Scribe to transcribe the CDN URL.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why an upload at all.</b> Scribe takes an <c>audio_url</c> its servers fetch, while the pipeline hands an
/// <see cref="ITranscriptionClient"/> a WAV stream and has no object key to presign. The vendor's own SDK path for a
/// local file is its CDN: one <c>POST https://rest.fal.ai/storage/upload/initiate?storage_type=fal-cdn-v3</c> with the
/// file's content type, then a <c>PUT</c> of the bytes to the returned <c>upload_url</c>, whose <c>file_url</c> is what
/// Scribe receives (<c>@fal-ai/client</c> storage client, read 2026-11-29). The bytes therefore go to the same vendor
/// that transcribes them, never to a third party.
/// </para>
/// <para>
/// <b>Security.</b> The initiate call carries the fal key; the PUT does not, so the key never reaches the CDN host.
/// Both vendor-supplied URLs pass <see cref="GeneratedClipUrlGuard.EnsureAllowed"/> (https, public host, no
/// credentials) and are then pinned to fal's own storage/CDN hosts (<c>rest.fal.ai</c>, <c>fal.media</c> or a
/// <c>*.fal.media</c> subdomain), so a tampered response cannot send the audio to any other public host either; the
/// upload client does not follow redirects. The WAV size is bounded by
/// <see cref="MaxUploadBytes"/>, which sits above the pipeline's chunk ceiling. The upload asks fal to expire the file
/// after <see cref="UploadLifetimeSeconds"/>.
/// </para>
/// </remarks>
internal sealed class FalScribeStreamTranscriptionClient : ITranscriptionClient
{
    /// <summary>The ceiling on one uploaded WAV; the chunk planner aims at 5 MB.</summary>
    public const int MaxUploadBytes = 32 * 1024 * 1024;

    /// <summary>How long fal is asked to keep the uploaded file.</summary>
    public const int UploadLifetimeSeconds = 3600;

    private const string InitiatePath = "storage/upload/initiate?storage_type=fal-cdn-v3";
    private const string AudioContentType = "audio/wav";

    private readonly FalAiScribeTranscriptionClient _scribe;
    private readonly HttpClient _uploadClient;
    private readonly string _apiKey;

    public FalScribeStreamTranscriptionClient(
        FalAiScribeTranscriptionClient scribe,
        HttpClient uploadClient,
        string apiKey)
    {
        _scribe = scribe ?? throw new ArgumentNullException(nameof(scribe));
        _uploadClient = uploadClient ?? throw new ArgumentNullException(nameof(uploadClient));
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new ArgumentException("A fal.ai key is required to upload audio for Scribe.", nameof(apiKey));
        }

        _apiKey = apiKey.Trim();
    }

    public async Task<TranscriptResult> TranscribeAsync(
        Stream wav,
        string fileName,
        string? language,
        bool wordTimestamps,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(wav);

        byte[] audio = await ReadBoundedAsync(wav, ct);
        if (audio.Length == 0)
        {
            throw new InvalidOperationException("The transcription request carried no audio bytes.");
        }

        string fileUrl = await UploadAsync(audio, ct);
        return await _scribe.TranscribeAsync(fileUrl, language, ct);
    }

    private async Task<string> UploadAsync(byte[] audio, CancellationToken ct)
    {
        using HttpRequestMessage initiate = new(HttpMethod.Post, InitiatePath)
        {
            Content = new StringContent(
                "{\"content_type\":\"" + AudioContentType + "\",\"file_name\":\"audio.wav\"}",
                Encoding.UTF8,
                "application/json")
        };
        initiate.Headers.TryAddWithoutValidation("Authorization", "Key " + _apiKey);
        initiate.Headers.TryAddWithoutValidation(
            "X-Fal-Object-Lifecycle",
            "{\"expiration_duration_seconds\":" + UploadLifetimeSeconds + "}");

        string document;
        using (HttpResponseMessage initiated = await _uploadClient.SendAsync(
                   initiate, HttpCompletionOption.ResponseHeadersRead, ct))
        {
            if (!initiated.IsSuccessStatusCode)
            {
                string error = await BoundedBody.ReadErrorAsync(initiated.Content, ct);
                throw new HttpRequestException(
                    "fal.ai returned HTTP " + (int)initiated.StatusCode + " starting the audio upload: " +
                    FalQueueClient.CleanVendorText(FalQueueClient.VendorMessage(error)),
                    inner: null,
                    statusCode: initiated.StatusCode);
            }

            document = await BoundedBody.ReadDocumentAsync(initiated.Content, ct);
        }

        string uploadUrl;
        string fileUrl;
        using (JsonDocument parsed = JsonDocument.Parse(document))
        {
            uploadUrl = FalQueueClient.ReadString(parsed.RootElement, "upload_url") ?? string.Empty;
            fileUrl = FalQueueClient.ReadString(parsed.RootElement, "file_url") ?? string.Empty;
        }

        if (uploadUrl.Length == 0 || fileUrl.Length == 0)
        {
            throw new InvalidOperationException(
                "fal.ai accepted the audio upload but returned no upload_url/file_url, so it cannot be transcribed.");
        }

        RequireFalStorageUrl(uploadUrl);
        RequireFalStorageUrl(fileUrl);

        using ByteArrayContent content = new(audio);
        content.Headers.ContentType = new MediaTypeHeaderValue(AudioContentType);
        using HttpRequestMessage put = new(HttpMethod.Put, uploadUrl) { Content = content };
        using HttpResponseMessage uploaded = await _uploadClient.SendAsync(
            put, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!uploaded.IsSuccessStatusCode)
        {
            throw new HttpRequestException(
                "fal.ai returned HTTP " + (int)uploaded.StatusCode + " uploading the audio for Scribe.",
                inner: null,
                statusCode: uploaded.StatusCode);
        }

        return fileUrl;
    }

    private static void RequireFalStorageUrl(string url)
    {
        try
        {
            GeneratedClipUrlGuard.EnsureAllowed(url);
        }
        catch (InvalidOperationException ex)
        {
            throw new InvalidOperationException(
                "fal.ai returned an upload URL that is not safe to use: " + ex.Message, ex);
        }

        string host = new Uri(url).Host.TrimEnd('.');
        bool falCdn = host.Equals("fal.media", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".fal.media", StringComparison.OrdinalIgnoreCase)
            || host.Equals("rest.fal.ai", StringComparison.OrdinalIgnoreCase);
        if (!falCdn)
        {
            throw new InvalidOperationException(
                "fal.ai returned an upload URL outside its own storage/CDN hosts, so it was not followed.");
        }
    }

    private static async Task<byte[]> ReadBoundedAsync(Stream source, CancellationToken ct)
    {
        using MemoryStream buffer = new();
        byte[] chunk = new byte[81920];
        int read;
        while ((read = await source.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > MaxUploadBytes)
            {
                throw new InvalidOperationException(
                    "The audio chunk exceeds the " + MaxUploadBytes + "-byte ceiling a Scribe upload accepts; " +
                    "it was refused rather than buffered whole.");
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }
}
