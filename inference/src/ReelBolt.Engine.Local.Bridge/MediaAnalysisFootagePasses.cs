using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ReelBolt.Shared.Analysis;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Inference;
using ReelBolt.Shared.IntegrationEvents;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.Events;

namespace ReelBolt.Engine.Local.Bridge;

/// <summary>Where the ffmpeg and ffprobe binaries are; null means look them up on the PATH.</summary>
public sealed record FootageToolPaths(string? Ffmpeg = null, string? Ffprobe = null);

/// <summary>
/// The passes of the hosted media analysis, run on a local file: silence, shots, motion, events and beats, and the transcript
/// when a transcription provider was configured. No vision client is ever constructed.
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
        [FootageKinds.Transcript] = "transcript-1",
    };

    private const string ScreeningVersion = "screening-0";
    private const string FrameGridVersion = "shot-look-1";
    private const int TranscriptionTimeoutSeconds = 300;

    private readonly MediaAnalysisService _service;
    private readonly Lazy<MediaAnalysisService> _frameGridService;
    private readonly string _scratchRoot;
    private readonly bool _transcribes;
    private readonly bool _screeningEnabled;

    public MediaAnalysisFootagePasses(FootageToolPaths? tools, string scratchRoot, bool resetScratch = true, TranscriptionSettings? transcription = null, bool screeningEnabled = false)
    {
        _transcribes = transcription is not null;
        _screeningEnabled = screeningEnabled;
        _service = Compose(tools ?? new FootageToolPaths(), transcription: transcription);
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
        MediaAnalysisKinds.IsScreening(kind)
            ? Task.FromResult(ScreeningOutcome(kind))
            : RunWithAsync(_service, path, kind, VersionOf(kind), cancellationToken);

    private FootagePassOutcome ScreeningOutcome(string kind) => new(
        kind, ScreeningVersion, null, (ScreeningGate.RefuseWhenOff(kind, _screeningEnabled) ?? ScreeningGate.RefuseStart(kind, true, false))!.Code);

    private async Task<FootagePassOutcome> RunWithAsync(MediaAnalysisService service, string path, string kind, string version, CancellationToken cancellationToken)
    {
        if (kind == FootageKinds.Transcript && !_transcribes)
        {
            return new FootagePassOutcome(kind, version, null, FootageErrorCodes.TranscriptionNotConfigured);
        }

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

    private static MediaAnalysisService Compose(FootageToolPaths tools, bool withFrameGrid = false, TranscriptionSettings? transcription = null)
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
            NullProviderResolverProxy.Create(transcription is null ? null : TranscriptionProvider(transcription)),
            transcription is null ? new NoTranscriptionClientFactory() : new OwnKeyTranscriptionClientFactory(transcription),
            options,
            NullLogger<MediaAnalysisService>.Instance,
            events,
            withFrameGrid ? new FfmpegFrameGridSampler(runner, editing, NullLogger<FfmpegFrameGridSampler>.Instance) : null);
    }

    private static ResolvedTranscriptionProvider TranscriptionProvider(TranscriptionSettings settings) => new(
        null, settings.ProviderHost, InferenceProviderKind.OpenAICompatible, settings.Endpoint.AbsoluteUri, settings.Model, settings.ApiKey, TranscriptionTimeoutSeconds);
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
            ScratchSource.Place(source, link);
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
            PrivateDirectory.CreateOwnerOnly(directory);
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
