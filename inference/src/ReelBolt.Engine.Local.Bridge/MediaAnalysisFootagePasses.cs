using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.IntegrationEvents;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.Events;

namespace ReelBolt.Engine.Local.Bridge;

/// <summary>Where the ffmpeg and ffprobe binaries are; null means look them up on the PATH.</summary>
public sealed record FootageToolPaths(string? Ffmpeg = null, string? Ffprobe = null);

/// <summary>
/// The provider-free passes of the hosted media analysis, run on a local file. Only silence, shots, motion, events and
/// beats can be requested; no transcription or vision client is ever constructed.
/// </summary>
public sealed class MediaAnalysisFootagePasses : IFootagePasses
{
    private static readonly Dictionary<string, string> Versions = new(StringComparer.Ordinal)
    {
        [FootageKinds.Silence] = $"silence-{MediaAnalysisService.SilenceThresholdDb}db-{MediaAnalysisService.MinSilenceSeconds}s",
        [FootageKinds.Shots] = $"shots-scene-{MediaAnalysisService.SceneThreshold}",
        [FootageKinds.Motion] = "motion-1",
        [FootageKinds.Events] = MediaAnalysisJson.EventsVersion,
        [FootageKinds.Beats] = "beats-1",
    };

    private const string FrameGridVersion = "shot-look-1";

    private readonly MediaAnalysisService _service;
    private readonly Lazy<MediaAnalysisService> _frameGridService;
    private readonly string _scratchRoot;

    public MediaAnalysisFootagePasses(FootageToolPaths? tools, string scratchRoot, bool resetScratch = true)
    {
        _service = Compose(tools ?? new FootageToolPaths());
        _frameGridService = new Lazy<MediaAnalysisService>(() => Compose(tools ?? new FootageToolPaths(), withFrameGrid: true));
        _scratchRoot = scratchRoot;
        if (resetScratch)
        {
            ScratchLink.ResetRoot(_scratchRoot);
        }
    }

    public string VersionOf(string kind) => VersionOfKind(kind);

    /// <summary>The stored pass version of one local kind, without composing the ffmpeg service.</summary>
    public static string VersionOfKind(string kind) =>
        Versions.TryGetValue(kind, out var version) ? version : throw new ArgumentOutOfRangeException(nameof(kind), kind, "Not a local pass.");

    public Task<FootagePassOutcome> RunFrameGridAsync(string path, CancellationToken cancellationToken) =>
        RunWithAsync(_frameGridService.Value, path, MediaAnalysisKinds.ShotLook, FrameGridVersion, cancellationToken);

    public Task<FootagePassOutcome> RunAsync(string path, string probeJson, string kind, CancellationToken cancellationToken) =>
        RunWithAsync(_service, path, kind, VersionOf(kind), cancellationToken);

    private async Task<FootagePassOutcome> RunWithAsync(MediaAnalysisService service, string path, string kind, string version, CancellationToken cancellationToken)
    {
        using var scratch = ScratchLink.Create(path, _scratchRoot);
        if (scratch is null)
        {
            return new FootagePassOutcome(kind, version, null, FootageErrorCodes.ScratchUnavailable);
        }

        var outcomes = await service.AnalyseAsync(scratch.Path, [kind], null, null, null, cancellationToken).ConfigureAwait(false);
        var outcome = outcomes.Single();
        if (outcome.Ok && outcome.ResultJson is not null)
        {
            return new FootagePassOutcome(kind, version, outcome.ResultJson, null);
        }

        return new FootagePassOutcome(kind, version, null, outcome.NotApplicable ? FootageErrorCodes.NotApplicable : FootageErrorCodes.PassFailed);
    }

    private static MediaAnalysisService Compose(FootageToolPaths tools, bool withFrameGrid = false)
    {
        var editing = new VideoEditingOptions();
        if (!string.IsNullOrWhiteSpace(tools.Ffmpeg))
        {
            editing.FfmpegPath = tools.Ffmpeg;
        }

        if (!string.IsNullOrWhiteSpace(tools.Ffprobe))
        {
            editing.FfprobePath = tools.Ffprobe;
        }

        editing.MaxConcurrentJobs = 1;
        editing.DerivativeMaxConcurrentJobs = 1;
        var options = Options.Create(editing);
        var runner = new FfmpegVideoToolRunner(editing, NullLogger<FfmpegVideoToolRunner>.Instance);
        var silence = new FfmpegSilenceDetector(runner, editing, NullLogger<FfmpegSilenceDetector>.Instance);
        var events = new VideoEventDetector(new FrameSignalSampler(editing, NullLogger<FrameSignalSampler>.Instance), silence, editing, NullLogger<VideoEventDetector>.Instance);
        return new MediaAnalysisService(
            new FfprobeMediaProbe(runner, editing, NullLogger<FfprobeMediaProbe>.Instance),
            silence,
            new FfmpegShotDetector(runner, editing, NullLogger<FfmpegShotDetector>.Instance),
            runner,
            new FfmpegAudioExtractor(runner, editing, NullLogger<FfmpegAudioExtractor>.Instance),
            NullProviderResolverProxy.Create(),
            new NullTranscriptionClientFactory(),
            options,
            NullLogger<MediaAnalysisService>.Instance,
            events,
            withFrameGrid ? new FfmpegFrameGridSampler(runner, editing, NullLogger<FfmpegFrameGridSampler>.Instance) : null);
    }
}

internal sealed class ScratchLink : IDisposable
{
    private const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private readonly string _directory;

    private ScratchLink(string path, string directory)
    {
        Path = path;
        _directory = directory;
    }

    public string Path { get; }

    public static void ResetRoot(string root)
    {
        try
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }

            CreatePrivate(root);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    public static ScratchLink? Create(string source, string root)
    {
        var directory = System.IO.Path.Combine(root, Guid.NewGuid().ToString("N"));
        try
        {
            CreatePrivate(root);
            CreatePrivate(directory);
            var link = System.IO.Path.Combine(directory, System.IO.Path.GetFileName(source));
            File.CreateSymbolicLink(link, System.IO.Path.GetFullPath(source));
            return new ScratchLink(link, directory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            TryDelete(directory);
            return null;
        }
    }

    public void Dispose() => TryDelete(_directory);

    private static void CreatePrivate(string directory)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(directory);
        }
        else
        {
            Directory.CreateDirectory(directory, OwnerOnly);
        }
    }

    private static void TryDelete(string directory)
    {
        try
        {
            Directory.Delete(directory, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}
