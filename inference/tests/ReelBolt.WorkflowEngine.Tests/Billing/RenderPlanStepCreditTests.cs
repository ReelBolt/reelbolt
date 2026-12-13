#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using AwesomeAssertions;
using ReelBolt.Inference.Api.Services.Billing;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Metering;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using Xunit;
using Xunit.Abstractions;

namespace ReelBolt.WorkflowEngine.Tests.Billing;

/// <summary>
/// Encode once after the review, in credits, on the single engine: the render plan step inside the review loop plans the film and encodes
/// nothing, so it holds and charges nothing; the one TimelineRender after the loop is the encode and is held and charged once.
/// </summary>
public sealed class RenderPlanStepCreditTests(ITestOutputHelper output)
{
    private static List<WorkflowStep> Steps()
    {
        Guid agent = Guid.NewGuid();
        WorkflowStep Step(int order, StepType type, string? plan = null, string? render = null) => new()
        {
            Id = Guid.NewGuid(),
            StepOrder = order,
            StepType = type,
            AgentDefinitionId = agent,
            PlanConfigJson = plan,
            TimelineRenderConfigJson = render
        };

        WorkflowStep review = Step(6, StepType.ReviewLoop);
        review.LoopTargetStepOrder = 2;
        review.MaxIterations = 3;
        review.MinScore = 8;
        return
        [
            Step(1, StepType.VideoAnalyze),
            Step(2, StepType.Agent),
            Step(3, StepType.Agent),
            Step(4, StepType.Agent),
            Step(5, StepType.ResolveRunTimeline, plan: """{"version":1,"decision":{"from":"Step","stepOrder":4},"analysisStepOrder":1,"shadowOnly":true,"shadowTimeline":true}"""),
            review,
            Step(7, StepType.TimelineRender, render: """{"useRunTimeline":true}""")
        ];
    }

    [Fact]
    public void Only_the_render_plan_step_encodes_nothing()
    {
        List<WorkflowStep> steps = Steps();

        steps.Where(CompileEncodeStages.EncodesNothing).Select(s => s.StepOrder).Should().Equal(5);
    }

    [Fact]
    public void The_plan_pass_holds_nothing_and_the_one_render_after_the_loop_is_held()
    {
        List<WorkflowStep> steps = Steps();

        RunHoldPlan plan = RunCreditHolds.Plan(steps, new StepCreditEstimator([]), null, ColdStartStepPricing.KnownAgentTypes(steps), SeedProfilePricer.Instance);
        output.WriteLine("holds: " + string.Join(", ", plan.HoldsMillis));

        plan.HoldsMillis[4].Should().Be(0, "a plan pass records no usage, so it reserves nothing");
        plan.HoldsMillis[6].Should().BeGreaterThan(0, "the one encode after the review is held");
    }

    [Fact]
    public void The_estimate_charges_the_plan_pass_nothing_and_the_render_once()
    {
        WorkflowCostEstimate estimate = WorkflowCostEstimator.EstimateFrom([], Steps());
        foreach (WorkflowStepCostEstimate s in estimate.Steps)
            output.WriteLine($"step {s.StepOrder} {s.StepType} basis={s.Basis} typical={s.TypicalMillis} hold={s.HoldMillis} expectedRuns={s.ExpectedRuns:0.##}");

        WorkflowStepCostEstimate plan = estimate.Steps.Single(s => s.StepOrder == 5);
        WorkflowStepCostEstimate render = estimate.Steps.Single(s => s.StepOrder == 7);
        plan.Basis.Should().Be(nameof(CreditEstimateBasis.NotCharged));
        plan.TypicalMillis.Should().Be(0);
        plan.HoldMillis.Should().Be(0);
        render.ExpectedRuns.Should().Be(1, "the render sits outside the review loop");
    }
}
