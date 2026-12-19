using ReelBolt.Engine.Local.Bridge;
using ReelBolt.WorkflowEngine.Services.Video;
using Microsoft.Extensions.Logging.Abstractions;

namespace ReelBolt.Engine.Host.Rpc;

internal sealed class EngineRuntime : IDisposable
{
    private const string SeededScratchName = "analysis";
    private readonly object gate = new();
    private MediaAnalysisFootagePasses? passes;

    public EngineRuntime(InitializeParams parameters, ScratchRootClaim scratch, byte[]? grantPublicKey)
    {
        Parameters = parameters;
        GrantPublicKey = grantPublicKey;
        Scratch = scratch;
        Outputs = new OutputPathPolicy(scratch.Root, parameters.OutputRoot);
        Editing = new VideoEditingOptions
        {
            FfmpegThreads = Math.Max(1, parameters.Threads),
            MaxConcurrentJobs = Math.Max(1, parameters.Threads),
            DerivativeMaxConcurrentJobs = 1,
            ScratchPath = scratch.PrepareWorkDirectory(),
        };
        if (parameters.FfmpegPath is not null)
        {
            Editing.FfmpegPath = parameters.FfmpegPath;
        }

        if (parameters.FfprobePath is not null)
        {
            Editing.FfprobePath = parameters.FfprobePath;
        }

        SeededScratchRoot = Path.Combine(scratch.Root, SeededScratchName);
        CreatePrivate(SeededScratchRoot);
        SeededEditing = new VideoEditingOptions
        {
            FfmpegThreads = Editing.FfmpegThreads,
            MaxConcurrentJobs = Editing.MaxConcurrentJobs,
            DerivativeMaxConcurrentJobs = Editing.DerivativeMaxConcurrentJobs,
            ScratchPath = SeededScratchRoot,
            FfmpegPath = Editing.FfmpegPath,
            FfprobePath = Editing.FfprobePath,
        };

        Runner = new FfmpegVideoToolRunner(Editing, NullLogger<FfmpegVideoToolRunner>.Instance);
        Probe = new FfprobeMediaProbe(Runner, Editing, NullLogger<FfprobeMediaProbe>.Instance);
        GridSampler = new FfmpegFrameGridSampler(Runner, Editing, NullLogger<FfmpegFrameGridSampler>.Instance);
        KeyframeExtractor = new FfmpegKeyframeExtractor(Runner, Editing, NullLogger<FfmpegKeyframeExtractor>.Instance);
    }

    public InitializeParams Parameters { get; }

    /// <summary>The ECDSA P-256 public key a censor grant must verify with; null when the host set none.</summary>
    public byte[]? GrantPublicKey { get; }

    /// <summary>One replay cache for this engine's life.</summary>
    public ReelBolt.Shared.Workflows.RunTimeline.CensorGrantNonceCache GrantNonceCache { get; } = new();

    public ScratchRootClaim Scratch { get; }

    public OutputPathPolicy Outputs { get; }

    public VideoEditingOptions Editing { get; }

    /// <summary>The seeded analysis passes' own scratch options; its root is never cleared by <see cref="Passes"/>.</summary>
    public VideoEditingOptions SeededEditing { get; }

    public string SeededScratchRoot { get; }

    public IVideoToolRunner Runner { get; }

    public IMediaProbe Probe { get; }

    public FfmpegFrameGridSampler GridSampler { get; }

    public FfmpegKeyframeExtractor KeyframeExtractor { get; }

    public MediaAnalysisFootagePasses Passes
    {
        get
        {
            lock (gate)
            {
                Scratch.EnsureIntact();
                return passes ??= new MediaAnalysisFootagePasses(
                    new FootageToolPaths(Parameters.FfmpegPath, Parameters.FfprobePath),
                    Scratch.PrepareWorkDirectory(),
                    resetScratch: Scratch.BridgeClearsWork,
                    screeningEnabled: ReelBolt.Shared.Analysis.ScreeningOptions.EnabledInEnvironment());
            }
        }
    }

    public void Dispose() => Scratch.Dispose();

    private static void CreatePrivate(string directory)
    {
        if (OperatingSystem.IsWindows())
        {
            ReelBolt.Engine.Local.PrivateDirectory.CreateOwnerOnly(directory);
            return;
        }

        Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }
}
