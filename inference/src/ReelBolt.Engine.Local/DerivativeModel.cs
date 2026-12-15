namespace ReelBolt.Engine.Local;

/// <summary>The states a derivative of one source can be in; every state but pending and running is final until the source or an explicit retry changes it.</summary>
public static class DerivativeStates
{
    public const string Idle = "idle";
    public const string Pending = "pending";
    public const string Running = "running";
    public const string Ready = "ready";
    public const string Failed = "failed";
    public const string NotNeeded = "not_needed";

    public static bool IsSettled(string state) => state is Ready or Failed or NotNeeded;
}

/// <summary>Named reasons a derivative failed or is not needed.</summary>
public static class DerivativeCodes
{
    public const string SourceMissing = "DERIVATIVE_SOURCE_MISSING";
    public const string SourceUnreadable = "DERIVATIVE_SOURCE_UNREADABLE";
    public const string ToolNotFound = "DERIVATIVE_TOOL_NOT_FOUND";
    public const string ToolFailed = "DERIVATIVE_TOOL_FAILED";
    public const string Timeout = "DERIVATIVE_TIMEOUT";
    public const string StoreFailed = "DERIVATIVE_STORE_FAILED";
    public const string NoOutput = "DERIVATIVE_NO_OUTPUT";
    public const string NoVideoStream = "NO_VIDEO_STREAM";
    public const string NoAudioStream = "NO_AUDIO_STREAM";
    public const string StillImage = "STILL_IMAGE";
    public const string NotMedia = "NOT_MEDIA";
    public const string SourceTooShort = "SOURCE_TOO_SHORT";
    public const string NotProducedLocally = "NOT_PRODUCED_LOCALLY";

    public static string MessageOf(string code) => code switch
    {
        SourceMissing => "The file is no longer in the project folder.",
        SourceUnreadable => "The file could not be read.",
        ToolNotFound => "The video tool of the engine could not be started.",
        ToolFailed => "The file could not be converted. It may be damaged or in a format the engine cannot read.",
        Timeout => "Making the lighter copy took longer than the engine allows.",
        StoreFailed => "The engine could not store the lighter copy on disk.",
        NoOutput => "The conversion finished without producing anything.",
        NoVideoStream => "The file has no picture, so there is no lighter copy to make.",
        NoAudioStream => "The file has no sound, so there is no waveform to draw.",
        StillImage => "A still image needs no lighter copy.",
        NotMedia => "The file is not audio, video or an image.",
        SourceTooShort => "The file is too short for a filmstrip.",
        NotProducedLocally => "The local engine does not make this kind of derivative.",
        LocalErrorCodes.PathOutsideProject => "The file is outside the project folder.",
        LocalErrorCodes.NotRegularFile => "The file is not a regular file.",
        LocalErrorCodes.ProjectFolderRefused => "The project folder is not accepted.",
        _ => "The lighter copy could not be made.",
    };
}

/// <summary>The request reasons the engine treats specially.</summary>
public static class DerivativeRequesters
{
    public const string ExplicitRetry = "preview-retry";
}

/// <summary>The derivative kinds the local engine produces, in the order they are made.</summary>
public static class ProducedDerivativeKinds
{
    public const string Proxy = "proxy";
    public const string WaveformPeaks = "waveformPeaks";
    public const string Filmstrip = "filmstrip";

    public static readonly IReadOnlyList<string> InOrder = [Proxy, WaveformPeaks, Filmstrip];

    public static bool Contains(string kind) => InOrder.Contains(kind);
}

/// <summary>One sprite sheet of a filmstrip density, stored in the derivative folder.</summary>
public sealed record DerivativeSheet(string FileName, int FirstThumbIndex, int ThumbCount, double FirstTimeSec);

/// <summary>One stored derivative file the editor lists: a proxy, one waveform detail level or one filmstrip density.</summary>
public sealed record DerivativeFileRow(
    string Id,
    string Kind,
    int Variant,
    string FileName,
    string MimeType,
    long SizeBytes,
    double? DurationSec,
    int? Width,
    int? Height,
    int? DensitySec = null,
    int? Cols = null,
    int? Rows = null,
    IReadOnlyList<DerivativeSheet>? Sheets = null);

/// <summary>The truthful state of one derivative kind of one source.</summary>
public sealed record DerivativeKindState(string State, string? Code, string? Message, DateTimeOffset UpdatedAt, IReadOnlyList<DerivativeFileRow> Rows)
{
    public static DerivativeKindState Of(string state) => new(state, null, null, DateTimeOffset.UtcNow, []);

    public static DerivativeKindState Ready(IReadOnlyList<DerivativeFileRow> rows) => new(DerivativeStates.Ready, null, null, DateTimeOffset.UtcNow, rows);

    public static DerivativeKindState Failed(string code) => new(DerivativeStates.Failed, code, DerivativeCodes.MessageOf(code), DateTimeOffset.UtcNow, []);

    public static DerivativeKindState NotNeeded(string code) => new(DerivativeStates.NotNeeded, code, DerivativeCodes.MessageOf(code), DateTimeOffset.UtcNow, []);
}

/// <summary>What is stored on disk for one source: the content it was made from and the settled state of each kind.</summary>
public sealed record DerivativeManifest(string Sha256, long Size, Dictionary<string, DerivativeKindState> Kinds);

/// <summary>One unit of work: a kind of derivative of one source, made from a private link to the file.</summary>
public sealed record DerivativeJob(FileRecord File, string Kind, string SourcePath, string OutputDirectory, string? FinishedProxyPath);

/// <summary>Makes one kind of derivative and writes its files into <see cref="DerivativeJob.OutputDirectory"/>.</summary>
public interface IDerivativeProducer
{
    Task<IReadOnlyList<DerivativeFileRow>> ProduceAsync(DerivativeJob job, CancellationToken cancellationToken);
}

/// <summary>A producer refusal that is not a failure: the source has nothing for this kind.</summary>
public sealed class DerivativeNotNeededException(string code) : Exception(DerivativeCodes.MessageOf(code))
{
    public string Code { get; } = code;
}

/// <summary>A producer failure with a named code.</summary>
public sealed class DerivativeFailedException(string code) : Exception(DerivativeCodes.MessageOf(code))
{
    public string Code { get; } = code;
}

/// <summary>Builds the id the editor addresses a derivative file by, and reads it back.</summary>
public static class DerivativeIds
{
    public static string Of(Guid fileId, string kind, int variant) => $"{fileId:N}.{kind}.{variant}";

    public static bool TryParse(string id, out Guid fileId, out string kind, out int variant)
    {
        fileId = Guid.Empty;
        kind = string.Empty;
        variant = 0;
        var parts = id.Split('.');
        if (parts.Length != 3 || parts[0].Length != 32 || !Guid.TryParseExact(parts[0], "N", out fileId)
            || !ProducedDerivativeKinds.Contains(parts[1]) || parts[2].Length is 0 or > 2
            || !int.TryParse(parts[2], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out variant))
        {
            return false;
        }

        kind = parts[1];
        return true;
    }
}
