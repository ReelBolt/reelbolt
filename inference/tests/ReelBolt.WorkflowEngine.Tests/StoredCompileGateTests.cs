using System;
using System.Collections.Generic;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows.Replay;
using ReelBolt.Shared.Workflows.RunTimeline;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>An old run's snapshot can still hold a stored compile beside its render: every gate that reads "the compile of the run" covers it.</summary>
public class StoredCompileGateTests
{
    private static List<WorkflowStep> OldRun(string compileConfig) =>
    [
        new() { Id = Guid.NewGuid(), StepOrder = 1, StepType = StepType.VideoAnalyze, VideoAnalyzeConfigJson = "{}" },
        new() { Id = Guid.NewGuid(), StepOrder = 2, StepType = StepType.VideoCompile, PlanConfigJson = compileConfig },
        new() { Id = Guid.NewGuid(), StepOrder = 3, StepType = StepType.TimelineRender, TimelineRenderConfigJson = """{"version":1,"useRunTimeline":true}""" },
    ];

    [Fact]
    public void The_censor_gate_finds_a_stored_censoring_compile()
    {
        List<WorkflowStep> run = OldRun("""{"version":1,"censorLabels":["face"]}""");

        CensorResolution resolution = RunTimelineCensorGuard.Resolve(run, _ => """{"censorWindows":[],"censorRegions":0}""");

        resolution.CompilesOrEmpty.Should().ContainSingle().Which.StepId.Should().Be(run[1].Id);
    }

    [Fact]
    public void The_censor_gate_refuses_a_stored_compile_whose_config_is_unreadable()
    {
        List<WorkflowStep> run = OldRun("{ not json");

        RunTimelineCensorGuard.Resolve(run, _ => """{"outputStorageKey":"x"}""").Refused.Should().BeTrue();
    }

    [Fact]
    public void A_scoped_render_leaves_out_a_stored_compile_outside_its_scope()
    {
        List<WorkflowStep> run = OldRun("""{"version":1}""");

        RunTimelineScope.LeftOut(run, [Guid.NewGuid()]).Should().Contain(run[1].Id);
    }

    [Fact]
    public void A_stored_compile_is_a_video_and_a_final_deliverable_for_replay()
    {
        List<WorkflowStep> run = OldRun("""{"version":1}""");

        WorkflowStepDependencyGraph.Build(run).FinalVideoStepOrders(null).Should().Contain(2);
    }
}
