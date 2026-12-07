using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Auth;
using ReelBolt.Inference.Api.Services.Moderation;
using ReelBolt.Inference.Api.Services.Outputs;
using ReelBolt.Inference.Api.Services.Storage;
using ReelBolt.Shared.Avatars;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Storage;

namespace ReelBolt.Inference.Api.Services.Assistant;

/// <summary>Reads a project file that holds a JSON object to be used as a tool's arguments.</summary>
public interface IPayloadFileReader
{
    Task<PayloadFileRead> ReadAsync(Guid fileId, CancellationToken ct);
}

/// <summary>
/// The outcome of reading a payload file: on success its text, digest and size; otherwise the tool-JSON
/// refusal that names the reason. A refusal is never an exception.
/// </summary>
public sealed record PayloadFileRead(bool Ok, string? Json, string? Sha256, int Bytes, string? RefusalJson);

/// <summary>
/// The one reader of a project-file payload. It answers only after the caller has <b>View</b> on the
/// file's project, and applies the same gates as every other stored-file read: quarantine, the output
/// hold, the publish-moderation verdict, the text policy, the 1 MiB bound and a JSON-object root.
/// </summary>
public sealed class PayloadFileReader : IPayloadFileReader
{
    public const int MaxPayloadBytes = 1024 * 1024;

    private readonly InferenceApiDbContext _db;
    private readonly IProjectAccessService _projectAccess;
    private readonly IFileStorageService _fileStorage;
    private readonly PublishModeration? _publishModeration;

    public PayloadFileReader(
        InferenceApiDbContext db,
        IProjectAccessService projectAccess,
        IFileStorageService fileStorage,
        PublishModeration? publishModeration = null)
    {
        _db = db;
        _projectAccess = projectAccess;
        _fileStorage = fileStorage;
        _publishModeration = publishModeration;
    }

    public async Task<PayloadFileRead> ReadAsync(Guid fileId, CancellationToken ct)
    {
        ProjectFile? file = await _db.ProjectFiles.AsNoTracking()
            .FirstOrDefaultAsync(f => f.Id == fileId, ct);

        if (file is null || !_projectAccess.Get(file.ProjectId, ProjectPermission.View).IsFound)
            return Refuse("The payload file was not found in a project you can view.", "PAYLOAD_FILE_NOT_FOUND");

        DateTime? contentQuarantinedAt = await _db.Projects.AsNoTracking()
            .Where(p => p.Id == file.ProjectId)
            .Select(p => p.ContentQuarantinedAt)
            .FirstOrDefaultAsync(ct);

        if (HeldFileRule.Reason(file, contentQuarantinedAt) is not null
            || await OutputGate.IsFileHeldAsync(_db, file, ct)
            || (_publishModeration is not null
                && await _publishModeration.GateStoredFileAsync(file.ProjectId, file.StorageKey, ct) is not null))
            return Refuse("This payload file is not available.", "PAYLOAD_FILE_UNAVAILABLE");

        if (!ProjectFileTextPolicy.IsLikelyText(file.MimeType, file.OriginalFileName))
            return Refuse("The payload file must be a text file.", "PAYLOAD_FILE_NOT_TEXT");

        if (file.SizeBytes > MaxPayloadBytes)
            return TooLarge();

        byte[] buffer = new byte[MaxPayloadBytes + 1];
        int read = 0;
        await using (Stream stream = await _fileStorage.DownloadAsync(file.ProjectId, file.StorageKey, ct))
        {
            while (read < buffer.Length)
            {
                int chunk = await stream.ReadAsync(buffer.AsMemory(read, buffer.Length - read), ct);
                if (chunk == 0)
                    break;

                read += chunk;
            }
        }

        if (read > MaxPayloadBytes)
            return TooLarge();

        byte[] bytes = buffer[..read];
        string json = Encoding.UTF8.GetString(bytes);

        try
        {
            using JsonDocument document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return Refuse("The payload file must contain a JSON object.", "PAYLOAD_FILE_INVALID_JSON");
        }
        catch (JsonException)
        {
            return Refuse("The payload file must contain a JSON object.", "PAYLOAD_FILE_INVALID_JSON");
        }

        return new PayloadFileRead(
            true,
            json,
            Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(),
            bytes.Length,
            null);
    }

    private static PayloadFileRead TooLarge() =>
        Refuse($"The payload file is larger than {MaxPayloadBytes} bytes.", "PAYLOAD_FILE_TOO_LARGE");

    private static PayloadFileRead Refuse(string message, string code) =>
        new(false, null, null, 0, JsonSerializer.Serialize(new { error = message, code }));
}
