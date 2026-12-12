using System;
using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using ReelBolt.Inference.Api.Controllers.Dto;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.History;
using ReelBolt.Shared.Workflows;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Workflows;

/// <summary>
/// The plan config property is named <c>PlanConfigJson</c> in C#, but every JSON boundary keeps the stored wire name
/// <c>videoCompileConfigJson</c>, and a stored snapshot written under that name still reads back.
/// </summary>
public class PlanConfigWireNameTests
{
    private const string Config = "{\"planRender\":true}";
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private static readonly JsonSerializerOptions Plain = new();

    public static TheoryData<string, object> Shapes() => new()
    {
        { "CreateWorkflowStepRequest", new CreateWorkflowStepRequest(Guid.Empty, 1, null, null, StepType: "ResolveRunTimeline", PlanConfigJson: Config) },
        { "WorkflowStepResponse", new WorkflowStepResponse(Guid.Empty, Guid.Empty, 1, null, null, StepType: "ResolveRunTimeline", PlanConfigJson: Config) },
        { "WorkflowTemplateStepDefinition", new WorkflowTemplateStepDefinition(AgentType.VideoTransform, "Render", StepType.ResolveRunTimeline, PlanConfigJson: Config) },
        { "WorkflowStep", new WorkflowStep { StepType = StepType.ResolveRunTimeline, PlanConfigJson = Config } },
    };

    [Theory]
    [MemberData(nameof(Shapes))]
    public void Each_shape_serializes_the_plan_config_under_the_stored_wire_name(string shape, object value)
    {
        foreach (JsonSerializerOptions options in new[] { Web, Plain })
        {
            JsonObject json = JsonSerializer.SerializeToNode(value, value.GetType(), options)!.AsObject();

            json["videoCompileConfigJson"]?.GetValue<string>().Should().Be(Config, shape);
            json.ContainsKey("planConfigJson").Should().BeFalse(shape);
            json.ContainsKey("PlanConfigJson").Should().BeFalse(shape);
        }
    }

    [Fact]
    public void An_old_stored_step_snapshot_with_the_wire_name_deserializes()
    {
        string stored = "{\"stepOrder\":2,\"videoCompileConfigJson\":\"{\\\"planRender\\\":true}\"}";
        string pascal = $"{{\"StepOrder\":2,\"{ReelBolt.Shared.Editing.StoredCompileConfigReader.LegacyPropertyName}\":{JsonSerializer.Serialize(Config)}}}";

        JsonSerializer.Deserialize<WorkflowStep>(stored, Plain)!.PlanConfigJson.Should().Be(Config);
        JsonSerializer.Deserialize<WorkflowStep>(stored, Web)!.PlanConfigJson.Should().Be(Config);
        JsonSerializer.Deserialize<WorkflowStep>(pascal, Web)!.PlanConfigJson.Should().Be(Config);
        JsonSerializer.Deserialize<CreateWorkflowStepRequest>(stored, Web)!.PlanConfigJson.Should().Be(Config);
        JsonSerializer.Deserialize<WorkflowStepResponse>(stored, Web)!.PlanConfigJson.Should().Be(Config);
    }

    [Fact]
    public void The_project_history_document_keeps_its_plan_config_key()
    {
        WorkflowDefinition workflow = new() { Name = "w" };
        workflow.Steps.Add(new WorkflowStep { StepOrder = 1, StepType = StepType.ResolveRunTimeline, PlanConfigJson = Config });

        JsonNode step = JsonNode.Parse(ProjectHistoryDocuments.Workflow(workflow))!["steps"]![0]!;

        step["videoCompileConfig"]!["planRender"]!.GetValue<bool>().Should().BeTrue();
        step.AsObject().ContainsKey("planConfig").Should().BeFalse();
    }
}
