using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.Shared;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Data;
using ReelBolt.WorkflowEngine.Services.Storage;

namespace ReelBolt.WorkflowEngine.Services.Voiceover;

/// <summary>One spoken line to register: its offered id, the object the Voiceover step stored it in, the vendor voice it was spoken in, and its number in the film.</summary>
public sealed record VoiceLineToRegister(string LineId, string SourceStorageKey, string? RemoteVoiceId, int Number, Guid? ProjectVoiceId = null, string? VoiceProject = null);

/// <summary>A line that may not be registered or played, with the step failure code and a plain sentence (a voice whose consent is withdrawn, a voice that cannot be checked).</summary>
public sealed class VoiceLineRefusedException(string code, string message) : InvalidOperationException(message)
{
    public string Code { get; } = code;
}

/// <summary>
/// Makes the spoken lines of a timeline film ordinary audio project files, each under the voice it was spoken in
/// (<see cref="VoiceLineStorage"/>), so the film can name them. A voice that may not be spoken now is refused
/// by name (never registered, never played). Withdrawing a voice stops new use only: lines already made stay; a line already registered for the same stored line is reused as it is.
/// </summary>
/// <summary>A registered line: its project file and the project voice it was spoken in (null for a library or other vendor voice that no project voice names).</summary>
public sealed record VoiceLineRegistration(Guid FileId, Guid? ProjectVoiceId);

public interface IVoiceLineFiles
{
    /// <summary>The project file of each line by line id. Throws <see cref="VoiceLineRefusedException"/> for a line whose voice is refused.</summary>
    Task<IReadOnlyDictionary<string, Guid>> RegisterAsync(Guid projectId, IReadOnlyList<VoiceLineToRegister> lines, CancellationToken ct, Guid? initiatedByUserId = null);

    /// <summary>
    /// <see cref="RegisterAsync"/> that also says which project voice each line was filed under. A registrar that does not match voices of its own files each line under
    /// the project voice the request named.
    /// </summary>
    async Task<IReadOnlyDictionary<string, VoiceLineRegistration>> RegisterWithVoicesAsync(
        Guid projectId, IReadOnlyList<VoiceLineToRegister> lines, CancellationToken ct, Guid? initiatedByUserId = null)
    {
        IReadOnlyDictionary<string, Guid> files = await RegisterAsync(projectId, lines, ct, initiatedByUserId);
        return files.ToDictionary(f => f.Key, f => new VoiceLineRegistration(f.Value, lines.First(l => l.LineId == f.Key).ProjectVoiceId), StringComparer.Ordinal);
    }
}

public sealed class VoiceLineFiles(IServiceScopeFactory scopes) : IVoiceLineFiles
{
    public const string ConsentCode = "VOICE_CONSENT_MISSING";
    public const string ResolverCode = "VOICE_RESOLVER_UNAVAILABLE";
    public const string NoAudioFileCode = "NARRATION_LINE_HAS_NO_FILE";
    public const string NoAudioFileMessage = "A narration line of this film has no audio file in the project, so the film cannot be made from it yet. Nothing you changed needs fixing; run it again.";

    public async Task<IReadOnlyDictionary<string, Guid>> RegisterAsync(Guid projectId, IReadOnlyList<VoiceLineToRegister> lines, CancellationToken ct, Guid? initiatedByUserId = null) =>
        (await RegisterWithVoicesAsync(projectId, lines, ct, initiatedByUserId)).ToDictionary(f => f.Key, f => f.Value.FileId, StringComparer.Ordinal);

    public async Task<IReadOnlyDictionary<string, VoiceLineRegistration>> RegisterWithVoicesAsync(
        Guid projectId, IReadOnlyList<VoiceLineToRegister> lines, CancellationToken ct, Guid? initiatedByUserId = null)
    {
        Dictionary<string, VoiceLineRegistration> files = new(StringComparer.Ordinal);
        if (lines.Count == 0) return files;

        using IServiceScope scope = scopes.CreateScope();
        IServiceProvider services = scope.ServiceProvider;
        // A line's voice must be known: one that cannot be identified is refused by name, never put where no consent routine looks.
        if (lines.FirstOrDefault(l => string.IsNullOrWhiteSpace(l.RemoteVoiceId)) is { } unknown)
            throw new VoiceLineRefusedException(ConsentCode, "The voice a spoken line was made in cannot be identified, so the film cannot be made from it. Speak the lines again with a voice you may use.");
        List<string> remoteIds = [.. lines.Select(l => l.RemoteVoiceId).Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v!).Distinct(StringComparer.Ordinal)];
        // A line spoken in a project voice (the Voiceover step's own record of it) needs that voice to be selectable now: a deleted, revoked or expired
        // voice is refused by name, never treated as a library voice.
        IProjectVoiceResolver? voices = services.GetService<IProjectVoiceResolver>();
        // The voice the Voiceover step recorded on a line itself (a project voice id, or "library") is the line's voice; without it, the step-level project voice.
        static Guid? RecordedProject(VoiceLineToRegister l) =>
            Guid.TryParse(l.VoiceProject, out Guid recorded) ? recorded : string.Equals(l.VoiceProject, RunTimelineVoiceMix.LibraryVoice, StringComparison.Ordinal) ? null : l.ProjectVoiceId;
        foreach (Guid projectVoice in lines.Select(RecordedProject).Where(v => v.HasValue).Select(v => v!.Value).Distinct())
        {
            if (voices is null)
                throw new VoiceLineRefusedException(ResolverCode, "This engine cannot check the voice the lines were spoken in, so the film cannot be made from them.");
            ResolvedProjectVoice resolved = await voices.ResolveAsync(projectId, projectVoice, ct);
            if (!resolved.Usable)
                throw new VoiceLineRefusedException(ConsentCode, "The voice a spoken line was made in may no longer be used, so the film cannot be made from it. Speak the lines again with a voice you may use.");
        }

        Dictionary<string, Guid> voiceByRemote = new(StringComparer.Ordinal);
        if (remoteIds.Count > 0)
        {
            IProjectVoiceResolver resolver = services.GetService<IProjectVoiceResolver>()
                ?? throw new VoiceLineRefusedException(ResolverCode, "This engine cannot check the voice the lines were spoken in, so the film cannot be made from them.");
            IReadOnlyList<string> refused = await resolver.FindRefusedVendorVoiceIdsAsync(projectId, remoteIds, ct);
            if (refused.Count > 0)
                throw new VoiceLineRefusedException(ConsentCode, "Project " + VendorVoiceIdRule.Message(refused[0]));
            foreach (ResolvedProjectVoice selectable in await resolver.ListSelectableAsync(projectId, ct))
                if (selectable.RemoteVoiceId is { Length: > 0 } remote) voiceByRemote.TryAdd(remote, selectable.Id);
        }

        IProjectFileWorkspace workspace = services.GetRequiredService<IProjectFileWorkspace>();
        WorkflowEngineDbContext db = services.GetRequiredService<WorkflowEngineDbContext>();
        // The folder and file names are in the language the run's initiator saved (English when none).
        string? locale = initiatedByUserId is { } user
            ? await db.ApplicationUsers.AsNoTracking().Where(u => u.Id == user).Select(u => u.Locale).FirstOrDefaultAsync(ct)
            : null;
        foreach (VoiceLineToRegister line in lines)
        {
            // The folder is the project voice the step recorded; a line the step names no project voice for is a plain vendor library voice (the consent rule above has refused any id of a clone that may not be spoken).
            // A line the step names no project voice for is matched by its vendor id against the project's voices that may be spoken (a revoked or expired voice's
            // id was refused above); only an id no project voice names is a plain library voice.
            Guid? voice = RecordedProject(line) ?? (voiceByRemote.TryGetValue(line.RemoteVoiceId!, out Guid byRemote) ? byRemote : null);
            // An output with no record of the line's project voice (older than the record) and no project voice that names its vendor id is refused,
            // never filed as a library voice: a voice deleted since cannot be told from a library one.
            // A record that is neither a project voice id nor "library" is no record at all.
            bool recordUsable = line.VoiceProject is null || Guid.TryParse(line.VoiceProject, out _) || string.Equals(line.VoiceProject, RunTimelineVoiceMix.LibraryVoice, StringComparison.Ordinal);
            if (!recordUsable || (line.VoiceProject is null && voice is null))
                throw new VoiceLineRefusedException(ConsentCode, "The voice a spoken line was made in cannot be confirmed, so the film cannot be made from it. Speak the lines again with a voice you may use.");
            bool pickup = line.LineId.StartsWith("pickup:", StringComparison.Ordinal);
            string relative = VoiceLineStorage.RelativePath(voice, Digest(line.SourceStorageKey));
            string targetKey = ProjectFilePath.BuildStorageKey(projectId, VoiceLineStorage.Category, directoryPath: null, storageFileName: relative);
            Guid? existing = await db.ProjectFiles.AsNoTracking()
                .Where(f => f.ProjectId == projectId && f.StorageKey == targetKey && (f.SourceKind == VoiceLineStorage.SourceKind || f.SourceKind == VoiceLineStorage.PickupSourceKind))
                .Select(f => (Guid?)f.Id).FirstOrDefaultAsync(ct);
            if (existing is { } known)
            {
                files[line.LineId] = new VoiceLineRegistration(known, voice);
                continue;
            }

            string scratch = Path.Combine(Path.GetTempPath(), "voice-line-" + Guid.NewGuid().ToString("N") + ".wav");
            try
            {
                await workspace.DownloadStorageKeyToFileAsync(projectId, line.SourceStorageKey, scratch, ct);
                string stored = await workspace.UploadArtifactAsync(projectId, scratch, relative, "audio/wav", ct, VoiceLineStorage.Category);
                ProjectWorkspaceFile file = await workspace.RegisterStoredObjectAsync(
                    projectId, stored, VoiceLineLabels.FileName(locale, line.Number, pickup), "audio/wav", 0, SummaryStatus.Done, FileIndexingStatus.NotIndexed, ct, VoiceLineStorage.Category);
                ProjectFile row = await db.ProjectFiles.FirstAsync(f => f.Id == file.Id, ct);
                row.SourceKind = pickup ? VoiceLineStorage.PickupSourceKind : VoiceLineStorage.SourceKind;
                row.DirectoryPath = VoiceLineLabels.Folder(locale);
                row.OriginalFileName = VoiceLineLabels.FileName(locale, line.Number, pickup);
                row.OriginalPath = row.DirectoryPath + "/" + row.OriginalFileName;
                await db.SaveChangesAsync(ct);
                files[line.LineId] = new VoiceLineRegistration(file.Id, voice);
            }
            finally
            {
                try { File.Delete(scratch); } catch (IOException) { }
            }
        }

        return files;
    }

    private static string Digest(string storageKey) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(storageKey)))[..32].ToLowerInvariant();
}
