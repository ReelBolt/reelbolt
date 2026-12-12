using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>A render names its scope by step order in an authored template and by step id in stored data; ids win when both are set.</summary>
public class TimelineRenderScopeOrdersTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static List<WorkflowStep> Steps() =>
        [.. Enumerable.Range(1, 6).Select(order => new WorkflowStep { Id = Guid.NewGuid(), StepOrder = order, StepType = StepType.Agent })];

    [Fact]
    public void Orders_resolve_to_the_ids_of_the_steps_at_those_orders()
    {
        List<WorkflowStep> steps = Steps();
        TimelineRenderStepConfig config = JsonSerializer.Deserialize<TimelineRenderStepConfig>("""{"version":1,"scopeStepOrders":[2,3]}""", Web)!;

        config.IsScoped.Should().BeTrue();
        config.ResolveScope(steps).Should().Equal(steps[1].Id, steps[2].Id);
    }

    [Fact]
    public void Stored_ids_win_over_orders_and_read_unchanged()
    {
        List<WorkflowStep> steps = Steps();
        Guid stored = Guid.NewGuid();
        TimelineRenderStepConfig config = JsonSerializer.Deserialize<TimelineRenderStepConfig>(
            $$"""{"version":1,"scopeStepIds":["{{stored}}"],"scopeStepOrders":[2]}""", Web)!;

        config.ResolveScope(steps).Should().Equal(stored);
    }

    [Fact]
    public void An_unscoped_render_resolves_to_nothing()
    {
        TimelineRenderStepConfig config = JsonSerializer.Deserialize<TimelineRenderStepConfig>("""{"version":1}""", Web)!;

        config.IsScoped.Should().BeFalse();
        config.ResolveScope(Steps()).Should().BeNull();
    }

    [Fact]
    public void Inserting_a_step_moves_the_scope_orders_with_the_steps()
    {
        WorkflowStep render = new() { StepOrder = 5, StepType = StepType.TimelineRender, TimelineRenderConfigJson = """{"version":1,"scopeStepOrders":[3,4]}""" };

        StepRenumbering.ShiftReferences(render, 4, 1);

        render.TimelineRenderConfigJson.Should().Contain("[3,5]");
    }
}
