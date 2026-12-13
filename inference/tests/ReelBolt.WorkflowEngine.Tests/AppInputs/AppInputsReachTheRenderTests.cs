using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.Apps;
using ReelBolt.Shared.Workflows.RunTimeline;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.AppInputs;

/// <summary>
/// A template lays its renders out before app inputs are bound, so an input that changed what the render encodes would be lost. None can:
/// no setting the render step carries from the plan step is bindable, and every caption input lands on the plan step (and its cut) that the
/// render directly after it films.
/// </summary>
public class AppInputsReachTheRenderTests
{
    private static JsonElement J(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static WorkflowTemplateDefinition Template(string key) => WorkflowTemplateCatalog.GetAll().Single(t => t.Key == key);

    private static IReadOnlyList<JsonObject> BoundPlans(WorkflowTemplateDefinition t, Dictionary<string, JsonElement> raw)
    {
        AppManifest manifest = WorkflowTemplateAppInputs.ManifestForCreate(t, t.Key, _ => Guid.NewGuid())!;
        IReadOnlyList<AppBindingStep> steps = AppBindingStep.FromTemplate(t);
        AppInputCheckResult values = AppInputValueChecker.Check(manifest, steps, raw);
        values.Problems.Should().BeEmpty();
        AppInputBindResult bound = AppInputBinder.Bind(manifest, steps, values.Values, "notes");
        bound.Problems.Should().BeEmpty();
        return [.. bound.Steps.Where(s => s.Step.StepType == StepType.ResolveRunTimeline).Select(s => JsonNode.Parse(s.Step.ConfigJson!)!.AsObject())];
    }

    [Fact]
    public void No_setting_the_render_carries_from_the_plan_step_can_be_set_from_an_app()
    {
        IReadOnlyList<string> bindable = [.. AppBindableCatalog.For(StepType.ResolveRunTimeline).Select(f => f.Path)];

        foreach (string member in TimelineEncodeCarry.MappedMembers)
            bindable.Should().NotContain(p => string.Equals(p, member, StringComparison.OrdinalIgnoreCase), member);
    }

    [Fact]
    public void Every_plan_step_of_a_shipped_template_is_filmed_by_the_render_directly_after_it()
    {
        foreach (WorkflowTemplateDefinition t in WorkflowTemplateCatalog.GetAll())
        {
            for (int i = 0; i < t.Steps.Count; i++)
            {
                if (RenderPlanStep.Is(t.Steps[i].StepType, t.Steps[i].PlanConfigJson))
                    t.Steps[i + 1].StepType.Should().Be(StepType.TimelineRender, $"{t.Key} step {i + 1}");
            }
        }
    }

    [Theory]
    [InlineData("\"off\"", false, "Subtitle")]
    [InlineData("\"subtitle\"", true, "Subtitle")]
    [InlineData("\"karaoke\"", true, "Karaoke")]
    [InlineData("\"punch\"", true, "Punch")]
    [InlineData("\"bold\"", true, "Bold")]
    public void The_caption_look_input_reaches_every_plan_step_and_its_cut(string look, bool captions, string style)
    {
        WorkflowTemplateDefinition t = Template(VideoAppTemplates.EditMyVideoKey);

        IReadOnlyList<JsonObject> plans = BoundPlans(t, new() { ["captionsStyle"] = J(look) });

        plans.Should().NotBeEmpty();
        foreach (JsonObject plan in plans)
        {
            plan["enableCaptions"]!.GetValue<bool>().Should().Be(captions);
            if (captions)
                plan["captionStyle"]!.GetValue<string>().Should().Be(style);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void The_footage_captions_switch_reaches_the_plan_step_the_final_render_films(bool on)
    {
        WorkflowTemplateDefinition t = Template("video-derush-edit");

        IReadOnlyList<JsonObject> plans = BoundPlans(t, new() { ["footageCaptions"] = J(on ? "true" : "false") });

        JsonObject last = plans[^1];
        (last["enableCaptions"]?.GetValue<bool>() ?? false).Should().Be(on);
        if (on)
            last["captionSource"]!.GetValue<string>().Should().Be("Transcript");
    }
}
