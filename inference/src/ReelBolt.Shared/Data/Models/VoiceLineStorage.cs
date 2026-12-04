namespace ReelBolt.Shared.Data.Models;

/// <summary>
/// Where the spoken lines of a timeline film are kept as ordinary audio project files. A line spoken in a project voice lives in a folder named by that
/// voice's project voice id; a line in a library or other vendor voice lives under <see cref="LibraryFolder"/>. Revoking a voice stops its use in new
/// renders; the lines already made stay. The row's source is <see cref="SourceKind"/>; the voice a line was spoken in is recorded on the line itself.
/// </summary>
public static class VoiceLineStorage
{
    /// <summary>The storage category a line is written under.</summary>
    public const string Category = "agentFiles";

    /// <summary>The <c>project_files.SourceKind</c> of a registered voice line.</summary>
    public const string SourceKind = "voice_line";

    /// <summary>The <c>project_files.SourceKind</c> of a registered pickup line (a re-recorded line).</summary>
    public const string PickupSourceKind = "pickup_line";

    /// <summary>True for the source of either kind of line.</summary>
    public static bool IsLineKind(string? sourceKind) => sourceKind is SourceKind or PickupSourceKind;

    /// <summary>The folder (below <see cref="Category"/>) of the lines spoken in a library or other vendor voice.</summary>
    public const string LibraryFolder = "library";

    /// <summary>The path below <see cref="Category"/> of a voice's lines folder: <c>voice-lines/{projectVoiceId}</c>, or <c>voice-lines/library</c> for none.</summary>
    public static string RelativeDirectory(Guid? projectVoiceId) =>
        "voice-lines/" + (projectVoiceId is { } id ? id.ToString("D") : LibraryFolder);

    /// <summary>The category-relative path of a line (<c>voice-lines/{voice}/{digest}.wav</c>).</summary>
    public static string RelativePath(Guid? projectVoiceId, string digestHex) => RelativeDirectory(projectVoiceId) + "/" + digestHex + ".wav";

    /// <summary>The object-key prefix of a voice's lines: <c>projects/{projectId}/agentFiles/voice-lines/{voice}/</c>.</summary>
    public static string ObjectPrefix(Guid projectId, Guid? projectVoiceId) =>
        "projects/" + projectId.ToString("D") + "/" + Category + "/" + RelativeDirectory(projectVoiceId) + "/";

    /// <summary>The prefix every voice's lines of a project share.</summary>
    public static string ProjectPrefix(Guid projectId) => "projects/" + projectId.ToString("D") + "/" + Category + "/voice-lines/";

    /// <summary>The category the Voiceover step publishes each delivered line under, as an ordinary audio project file every later step can name.</summary>
    public const string NarrationCategory = "outputFiles";

    /// <summary>The file name of a published line: <c>{execution:N}-{lineId}-{contentKey}.wav</c>, preserved by both quarantine paths.</summary>
    public static string NarrationFileName(Guid executionId, string lineId, string sourceStorageKey) =>
        executionId.ToString("N") + "-" + lineId + "-" + System.IO.Path.GetFileNameWithoutExtension(sourceStorageKey) + ".wav";

    /// <summary>The category-relative path of a published line: <c>voiceover/{execution}/{fileName}</c>.</summary>
    public static string NarrationRelativePath(Guid executionId, string lineId, string sourceStorageKey) =>
        "voiceover/" + executionId.ToString("D") + "/" + NarrationFileName(executionId, lineId, sourceStorageKey);

    /// <summary>The project voice a line key belongs to, when <paramref name="storageKey"/> is exactly a cloned-voice line of <paramref name="projectId"/>; otherwise null (a library line is not a voice's).</summary>
    public static Guid? VoiceOf(Guid projectId, string storageKey)
    {
        string prefix = ProjectPrefix(projectId);
        if (string.IsNullOrEmpty(storageKey) || !storageKey.StartsWith(prefix, StringComparison.Ordinal)) return null;
        string[] rest = storageKey[prefix.Length..].Split('/');
        return rest.Length == 2 && rest[1].Length > 0 && !rest[1].Contains("..", StringComparison.Ordinal) && Guid.TryParseExact(rest[0], "D", out Guid id) ? id : null;
    }
}
