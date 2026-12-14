namespace ReelBolt.Engine.Host;

/// <summary>A packaged install lacks one of the media tools it ships with.</summary>
internal sealed class PackagedToolMissingException(string code, string expectedPath)
    : Exception($"this install ships its own media tools, but '{expectedPath}' is missing; reinstall the app or name the program explicitly")
{
    /// <summary><c>PACKAGED_FFMPEG_MISSING</c> or <c>PACKAGED_FFPROBE_MISSING</c>.</summary>
    public string Code { get; } = code;
}

/// <summary>
/// Where the engine finds ffmpeg and ffprobe. An engine installed beside the desktop runner and its media tools (or their
/// notice) is a packaged install and only ever uses the programs beside it; any other engine looks them up on the PATH.
/// </summary>
internal sealed class PackagedTools(string? installDirectory, string? searchPath)
{
    private static readonly string[] AppPrograms = ["reelbolt-runner-desktop", "reelbolt-runner"];

    public static PackagedTools ForThisProcess() =>
        new(Path.GetDirectoryName(Environment.ProcessPath), Environment.GetEnvironmentVariable("PATH"));

    /// <summary>The packaged program; null outside a packaged install. Throws when the packaged install lacks it.</summary>
    public string? Bundled(string name)
    {
        if (installDirectory is null || !IsPackaged(installDirectory))
        {
            return null;
        }

        var path = Path.Combine(installDirectory, FileName(name));
        return File.Exists(path) ? path : throw new PackagedToolMissingException($"PACKAGED_{name.ToUpperInvariant()}_MISSING", path);
    }

    /// <summary>The program this engine runs for <paramref name="name"/>; null when there is none on the PATH.</summary>
    public string? Locate(string name) =>
        Bundled(name)
        ?? (searchPath ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(directory => Path.Combine(directory, FileName(name)))
            .FirstOrDefault(File.Exists);

    private static bool IsPackaged(string directory) =>
        AppPrograms.Any(program => File.Exists(Path.Combine(directory, FileName(program))))
        && new[] { "THIRD_PARTY_NOTICES.md", FileName("ffmpeg"), FileName("ffprobe") }.Any(file => File.Exists(Path.Combine(directory, file)));

    private static string FileName(string name) => OperatingSystem.IsWindows() ? name + ".exe" : name;
}
