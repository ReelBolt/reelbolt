namespace ReelBolt.Engine.Local;

/// <summary>Outcome of probing one file. <see cref="ProbeJson"/> uses the hosted <c>MediaProbeResponse</c> field names in camelCase.</summary>
public sealed record FootageProbeOutcome(
    bool Available,
    string? ErrorCode,
    string? ProbeJson,
    bool HasVideo,
    bool HasAudio)
{
    public static FootageProbeOutcome Unavailable(string errorCode) => new(false, errorCode, null, false, false);
}

/// <summary>Seam for reading container and stream facts from a media file.</summary>
public interface IFootageProbe
{
    Task<FootageProbeOutcome> ProbeAsync(string path, CancellationToken cancellationToken);
}

/// <summary>Stable error codes surfaced by the local engine.</summary>
public static class LocalErrorCodes
{
    public const string FfprobeNotFound = "FFPROBE_NOT_FOUND";
    public const string FfprobeFailed = "FFPROBE_FAILED";
    public const string FfprobeTimeout = "FFPROBE_TIMEOUT";
    public const string PathOutsideProject = "PATH_OUTSIDE_PROJECT";
    public const string NotRegularFile = "NOT_REGULAR_FILE";
    public const string PathCaseDuplicate = "PATH_CASE_DUPLICATE";
    public const string ScanFailed = "SCAN_FAILED";
    public const string ProjectFolderRefused = "PROJECT_FOLDER_REFUSED";
    public const string SegmentationMaskUnverified = "SEGMENTATION_MASK_UNVERIFIED";
}

/// <summary>Values of <c>files.state</c>.</summary>
public static class FileStates
{
    public const string New = "new";
    public const string Changed = "changed";
    public const string Indexed = "indexed";
    public const string ProbeUnavailable = "probe_unavailable";
    public const string ProbeFailed = "probe_failed";
}

/// <summary>Values of <c>files.kind</c>.</summary>
public static class FileKinds
{
    public const string Video = "video";
    public const string Audio = "audio";
    public const string Image = "image";
    public const string Other = "other";
}
