#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using AwesomeAssertions;
using Moq;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Tenancy;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Execution;
using ReelBolt.WorkflowEngine.Services.Storage;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

public partial class RunTimelinePlannerTests
{
    private static Task<PlanToRenderRun> RenderForOrganizationAsync(
        OrganizationEntitlementSet plan, Guid organizationId, Func<RunTimelineStepConfig, RunTimelineStepConfig>? configure = null, string watermarkAssetPath = "")
    {
        VideoAnalysisArtifact artifact = WithSourceFile(BuildArtifact(shots: [("s0", 0.0, 10.0)], offeredIds: ["s0"]));
        StepExecutionContext context = CreateContext(artifact, BuildDecisionJson(("s0", "s0", "keep")), out Mock<IProjectFileWorkspace> workspace, configure, organizationId);
        PlanToRenderHarness harness = new() { Entitlements = plan, WatermarkAssetPath = watermarkAssetPath };
        return RenderPortOwningHarnessAsync(artifact, context, workspace, harness, watermarkAssetPath);
    }

    private static async Task<PlanToRenderRun> RenderPortOwningHarnessAsync(
        VideoAnalysisArtifact artifact, StepExecutionContext context, Mock<IProjectFileWorkspace> workspace, PlanToRenderHarness harness, string watermarkAssetPath)
    {
        using (harness) return await RenderPortAsync(artifact, context, workspace, harness: harness, watermarkAssetPath: watermarkAssetPath);
    }

    [Fact]
    public async Task Render_port_output_policy_caps_the_render_at_the_plans_max_height()
    {
        // Given a Trial plan that caps output at 720p and a 1080p program
        // When the plan is rendered from its run timeline
        PlanToRenderRun run = await RenderForOrganizationAsync(TrialPlan(), PolicyOrgId);

        // Then the render records the plan cap as applied and delivers 720 pixels high
        AssertRendered(run);
        using JsonDocument report = JsonDocument.Parse(run.Render!.Output);
        var planCap = report.RootElement.GetProperty("planCap");
        planCap.GetProperty("maxOutputHeight").GetInt32().Should().Be(720);
        planCap.GetProperty("applied").GetBoolean().Should().BeTrue();
        report.RootElement.GetProperty("height").GetInt32().Should().Be(720);
    }

    [Fact]
    public async Task Render_port_output_policy_emits_no_cap_at_all_when_the_plan_caps_nothing()
    {
        // Given a plan with no output cap
        // When the plan is rendered from its run timeline
        PlanToRenderRun run = await RenderForOrganizationAsync(new OrganizationEntitlementSet { Tier = "pro", MaxOutputHeight = OrganizationEntitlementSet.UnlimitedInt }, PolicyOrgId);

        // Then the render records no plan cap and keeps the program's own height
        AssertRendered(run);
        using JsonDocument report = JsonDocument.Parse(run.Render!.Output);
        report.RootElement.TryGetProperty("planCap", out _).Should().BeFalse("an uncapped plan must never scale the picture");
        report.RootElement.GetProperty("height").GetInt32().Should().Be(1080);
    }

    [Fact]
    public async Task Render_port_no_organization_means_no_output_policy()
    {
        // Given a run with no organization even though a Trial plan is registered
        // When the plan is rendered from its run timeline
        PlanToRenderRun run = await RenderForOrganizationAsync(TrialPlan(), Guid.Empty);

        // Then no cap is applied
        AssertRendered(run);
        using JsonDocument report = JsonDocument.Parse(run.Render!.Output);
        report.RootElement.TryGetProperty("planCap", out _).Should().BeFalse("a run with no organization has no plan to cap by");
        report.RootElement.GetProperty("height").GetInt32().Should().Be(1080);
    }

    [Fact]
    public async Task Render_port_output_policy_composites_the_watermark_when_a_raster_is_configured_and_present()
    {
        // Given a Trial plan entitled to a watermark and a configured raster mark
        string asset = Path.Combine(Path.GetTempPath(), $"reelbolt-wm-{Guid.NewGuid():N}.png");
        File.WriteAllBytes(asset, [0x89, 0x50, 0x4E, 0x47]);
        try
        {
            // When the plan is rendered from its run timeline
            PlanToRenderRun run = await RenderForOrganizationAsync(TrialPlan(), PolicyOrgId, watermarkAssetPath: asset);

            // Then the render reads the mark as an input and overlays it bottom-right on the capped frame
            AssertRendered(run);
            run.FfmpegCalls.SelectMany(a => a).Should().Contain(asset);
            string graphs = string.Join(" ", run.FfmpegCalls.Select(GraphOf));
            graphs.Should().Contain("overlay=x='main_w-overlay_w-24':y='main_h-overlay_h-24'");
        }
        finally
        {
            File.Delete(asset);
        }
    }
}
