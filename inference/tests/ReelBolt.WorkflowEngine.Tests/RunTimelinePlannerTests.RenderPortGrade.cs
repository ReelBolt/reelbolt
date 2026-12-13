#nullable enable
using System.Linq;
using System.Text.Json;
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
    private static Task<PlanToRenderRun> RenderGradePlanAsync(object gradePlan)
    {
        VideoAnalysisArtifact artifact = WithSourceFile(BuildArtifact(shots: [("s0", 0.0, 10.0)], offeredIds: ["s0"]));
        StepExecutionContext context = CreateGradeContext(artifact, BuildDecisionJson(("s0", "s0", "keep")), out Mock<IProjectFileWorkspace> workspace, JsonSerializer.Serialize(gradePlan));
        return RenderPortAsync(artifact, context, workspace);
    }

    private static string AllRenderArgv(PlanToRenderRun run) => string.Join(" ", run.FfmpegCalls.Select(call => string.Join(" ", call)));

    [Fact]
    public async Task Render_port_EnableColorGrade_false_produces_no_colorGrade_key_and_no_grade_filter()
    {
        // Given a colorist plan configured but EnableColorGrade off
        VideoAnalysisArtifact artifact = BuildArtifact(shots: [("s0", 0.0, 10.0)], offeredIds: ["s0"]);

        // When the plan is rendered from its run timeline
        PlanToRenderRun run = await PlanAndRenderPortAsync(
            artifact, BuildDecisionJson(("s0", "s0", "keep")),
            cfg => cfg with { EnableColorGrade = false, ColorGradePlan = new ExtractInputRef(ExtractInputSource.Previous) });

        // Then the plan output has no colorGrade key and no grade filter reaches ffmpeg
        AssertRendered(run);
        run.PlanOutput.TryGetProperty("colorGrade", out _).Should().BeFalse();
        AllRenderArgv(run).Should().NotContain("colorbalance");
    }

    [Fact]
    public async Task Render_port_warm_grade_plan_reaches_the_render_as_the_first_party_chain_and_is_reported()
    {
        // Given a Warm, Subtle, Lifted grade plan
        // When the plan is rendered from its run timeline
        PlanToRenderRun run = await RenderGradePlanAsync(new { look = "Warm", strength = "Subtle", shadowTone = "Lifted", highlightTone = "Neutral", reason = "test", planRationale = "test" });

        // Then the plan reports the applied grade and the render's picture graph carries the same first-party chain
        AssertRendered(run);
        var grade = run.PlanOutput.GetProperty("colorGrade");
        grade.GetProperty("applied").GetBoolean().Should().BeTrue();
        grade.GetProperty("look").GetString().Should().Be("Warm");
        grade.GetProperty("strength").GetString().Should().Be("Subtle");
        grade.GetProperty("shadowTone").GetString().Should().Be("Lifted");
        string expectedChain = ColorGradeFilterBuilder.BuildFilterChain("Warm", "Subtle", "Lifted", "Neutral")!;
        grade.GetProperty("filterChain").GetString().Should().Be(expectedChain);
        AllRenderArgv(run).Should().Contain(expectedChain);
    }

    [Fact]
    public async Task Render_port_grade_plan_with_look_None_applies_no_filter_and_reports_look_none()
    {
        // Given a grade plan whose look is None
        // When the plan is rendered from its run timeline
        PlanToRenderRun run = await RenderGradePlanAsync(new { look = "None", strength = "Normal", shadowTone = "Lifted", highlightTone = "Softened", reason = "already consistent", planRationale = "no grade" });

        // Then the plan says look_none and no grade filter, tone words included, reaches ffmpeg
        AssertRendered(run);
        var grade = run.PlanOutput.GetProperty("colorGrade");
        grade.GetProperty("applied").GetBoolean().Should().BeFalse();
        grade.GetProperty("reason").GetString().Should().Be("look_none");
        AllRenderArgv(run).Should().NotContain("colorbalance");
        AllRenderArgv(run).Should().NotContain("colorlevels");
    }
}
