#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Moq;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Execution;
using ReelBolt.WorkflowEngine.Services.Storage;
using ReelBolt.WorkflowEngine.Services.Video;

namespace ReelBolt.WorkflowEngine.Tests;

public partial class RunTimelinePlannerTests
{
    private static readonly MediaProbeResult SilentSourceProbe = new(10, 30, 1, 1920, 1080, "h264", null, null);

    private static void ProbeSilentSource(Mock<IMediaProbe> probe) =>
        probe.Setup(p => p.ProbeAsync(It.IsAny<IMediaWorkspace>(), It.IsAny<string>(), It.IsAny<System.Threading.CancellationToken>())).ReturnsAsync(SilentSourceProbe);

    private static async Task<PlanToRenderRun> RenderPortAsync(
        VideoAnalysisArtifact artifact, StepExecutionContext context, Mock<IProjectFileWorkspace> workspace,
        Action<Mock<IMediaProbe>>? configureMediaProbe = null, PlanToRenderHarness? harness = null, string watermarkAssetPath = "")
    {
        bool ownsHarness = harness is null;
        harness ??= new PlanToRenderHarness { WatermarkAssetPath = watermarkAssetPath };
        try
        {
            return await harness.RunAsync(artifact, context, workspace, scopes => CreateExecutor(workspace, scopeFactory: scopes, configureMediaProbe: configureMediaProbe, watermarkAssetPath: watermarkAssetPath));
        }
        finally
        {
            if (ownsHarness) harness.Dispose();
        }
    }

    private static Task<PlanToRenderRun> PlanAndRenderPortAsync(
        VideoAnalysisArtifact artifact, string decisionJson, Func<RunTimelineStepConfig, RunTimelineStepConfig>? configOverride = null,
        Action<Mock<IMediaProbe>>? configureMediaProbe = null, PlanToRenderHarness? harness = null)
    {
        artifact = WithSourceFile(artifact);
        StepExecutionContext context = CreateContext(artifact, decisionJson, out Mock<IProjectFileWorkspace> workspace, configOverride);
        return RenderPortAsync(artifact, context, workspace, configureMediaProbe, harness);
    }

    private static VideoAnalysisArtifact WithMusicRegisteredAsProjectFile(VideoAnalysisArtifact artifact)
    {
        artifact = WithSourceFile(artifact);
        return artifact with { Sources = [.. artifact.Sources!, new VideoAnalysisSourceInfo(artifact.Sources!.Count, "music-key", artifact.Media, ProjectFileId: MusicProjectFileId)] };
    }

    private static List<MediaClip> TrackClips(PlanToRenderRun run, TrackKind kind) =>
        [.. run.Document!.Tracks.Where(t => t.Kind == kind).SelectMany(t => t.Items).OfType<MediaClip>().OrderBy(c => c.RecordIn)];

    private static List<MediaClip> VideoClips(PlanToRenderRun run) => TrackClips(run, TrackKind.Video);

    private static double FrameSec(PlanToRenderRun run, long frames) => frames * run.Document!.Settings.Rate.Den / (double)run.Document.Settings.Rate.Num;

    private static Task<PlanToRenderRun> RenderMusicPlanAsync(
        Func<RunTimelineStepConfig, RunTimelineStepConfig>? configOverride = null, string fit = "LoopToFit", string ducking = "Normal",
        Func<VideoAnalysisArtifact, VideoAnalysisArtifact>? artifactShape = null, Action<Mock<IMediaProbe>>? configureMediaProbe = null,
        PlanToRenderHarness? harness = null)
    {
        VideoAnalysisArtifact artifact = WithMusicCandidates(BuildArtifact(shots: [("s0", 0.0, 10.0)], offeredIds: ["s0"]));
        if (artifactShape is not null) artifact = artifactShape(artifact);
        artifact = WithMusicRegisteredAsProjectFile(artifact);
        StepExecutionContext context = CreateMusicContext(
            artifact, BuildDecisionJson(("s0", "s0", "keep")), out Mock<IProjectFileWorkspace> workspace,
            cfg => (configOverride?.Invoke(cfg) ?? cfg) with
            {
                Decision = new ExtractInputRef(ExtractInputSource.Step, StepOrder: 2),
                MusicPlan = new ExtractInputRef(ExtractInputSource.Step, StepOrder: 3)
            },
            musicPlanJson: BuildMusicPlanJson("m0", "Balanced", ducking, fit));
        return RenderPortAsync(artifact, context, workspace, configureMediaProbe, harness);
    }

    private static IReadOnlyList<string> AudioMixCall(PlanToRenderRun run) =>
        run.FfmpegCalls.First(a => a.Count > 0 && a[^1].EndsWith("program-mix.wav", StringComparison.Ordinal));

    private static string AudioMixGraph(PlanToRenderRun run)
    {
        IReadOnlyList<string> call = AudioMixCall(run);
        int at = call.ToList().IndexOf("-filter_complex");
        return at >= 0 ? call[at + 1] : string.Empty;
    }

    private static int AudioMixInputCount(PlanToRenderRun run) => AudioMixCall(run).Count(a => a == "-i");
}
