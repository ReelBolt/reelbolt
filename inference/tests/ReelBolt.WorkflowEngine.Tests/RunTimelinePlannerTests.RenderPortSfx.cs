#nullable enable
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Moq;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Execution;
using ReelBolt.WorkflowEngine.Services.Storage;
using ReelBolt.WorkflowEngine.Services.Video;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

public partial class RunTimelinePlannerTests
{
    private static VideoAnalysisArtifact WithSfxRegisteredAsProjectFile(VideoAnalysisArtifact artifact)
    {
        artifact = WithSourceFile(artifact);
        return artifact with { Sources = [.. artifact.Sources!, new VideoAnalysisSourceInfo(artifact.Sources!.Count, "sfx-key", artifact.Media, ProjectFileId: SfxProjectFileId)] };
    }

    [Fact]
    public async Task Render_port_planned_cue_is_resolved_delayed_to_the_output_timeline_and_recorded_in_the_sfx_block()
    {
        // Given two shots kept as one span and a Strong cue on the second shot, which starts at 4 s
        VideoAnalysisArtifact artifact = WithSfxRegisteredAsProjectFile(WithSfxCandidates(BuildArtifact(shots: [("s0", 0.0, 4.0), ("s1", 4.0, 10.0)], offeredIds: ["s0", "s1"])));
        StepExecutionContext context = CreateSfxContext(
            artifact, BuildDecisionJson(("s0", "s1", "keep all")), BuildSfxPlanJson(("x0", "s1", "OnCut", "Strong")), out Mock<IProjectFileWorkspace> workspace, NoPaddingConfig);

        // When the plan is rendered from its run timeline
        PlanToRenderRun run = await RenderPortAsync(artifact, context, workspace);

        // Then the plan records the cue at 4 s with the Strong gain, and the program mix delays the cue's own input to 4 s on top of the base
        AssertRendered(run);
        var sfx = run.PlanOutput.GetProperty("sfx");
        sfx.GetProperty("enabled").GetBoolean().Should().BeTrue();
        sfx.GetProperty("applied").GetBoolean().Should().BeTrue();
        sfx.GetProperty("appliedCueCount").GetInt32().Should().Be(1);
        var cue = sfx.GetProperty("cues")[0];
        cue.GetProperty("sfxId").GetString().Should().Be("x0");
        cue.GetProperty("anchorId").GetString().Should().Be("s1");
        cue.GetProperty("timing").GetString().Should().Be("OnCut");
        cue.GetProperty("volume").GetString().Should().Be("Strong");
        cue.GetProperty("gainDb").GetInt32().Should().Be(-4);
        cue.GetProperty("outputStartSec").GetDouble().Should().BeApproximately(4.0, 0.01);
        sfx.GetProperty("dropped").GetArrayLength().Should().Be(0);
        AudioMixInputCount(run).Should().Be(2, "the main source input plus the one cue input");
        string graph = AudioMixGraph(run);
        graph.Should().Contain("adelay=4000|4000");
        graph.Should().Contain("[1:a]atrim=");
        graph.Should().Contain("amix=inputs=2:normalize=0");
    }

    [Fact]
    public async Task Render_port_source_with_no_audio_stream_and_no_music_mixes_the_cue_over_a_synthesized_silent_base()
    {
        // Given a source with no audio stream and a cue
        VideoAnalysisArtifact artifact = WithSfxRegisteredAsProjectFile(WithSfxCandidates(BuildArtifact(shots: [("s0", 0.0, 10.0)], offeredIds: ["s0"])));
        StepExecutionContext context = CreateSfxContext(artifact, BuildDecisionJson(("s0", "s0", "keep")), BuildSfxPlanJson(("x0", "s0", "OnCut", "Normal")), out Mock<IProjectFileWorkspace> workspace);
        using PlanToRenderHarness harness = new() { ArgvProbe = SilentSourceProbe };

        // When the plan is rendered from its run timeline
        PlanToRenderRun run = await RenderPortAsync(
            artifact, context, workspace,
            probe => probe.Setup(p => p.ProbeAsync(It.IsAny<IMediaWorkspace>(), It.Is<string>(path => !path.Contains("sfx-")), It.IsAny<CancellationToken>())).ReturnsAsync(SilentSourceProbe),
            harness);

        // Then the cue still applies, the plan says the base is silent, and the render reads no source audio
        AssertRendered(run);
        run.PlanOutput.GetProperty("sfx").GetProperty("applied").GetBoolean().Should().BeTrue();
        run.PlanOutput.GetProperty("audio").GetProperty("silentBase").GetBoolean().Should().BeTrue();
        string graph = AudioMixGraph(run);
        graph.Should().Contain("anullsrc=r=48000:cl=stereo");
        graph.Should().NotContain("[0:a]", "the source has no audio stream to read");
    }
}
