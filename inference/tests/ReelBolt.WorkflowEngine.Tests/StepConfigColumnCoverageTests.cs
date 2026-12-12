using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using AwesomeAssertions;
using ReelBolt.Inference.Api.Agents.Tools;
using ReelBolt.Inference.Api.Controllers.Dto;
using ReelBolt.Inference.Api.Services.Workflows;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.Apps;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>
/// Drift guard: a new <c>WorkflowStep.*ConfigJson</c> column must be decided in every consumer that lists step configs. Each consumer
/// keeps its own "not applicable, and why" list next to the code; a column that is neither handled nor listed fails here. (The account
/// export is checked in AccountExportServiceTests.)
/// </summary>
public class StepConfigColumnCoverageTests
{
    private static readonly string[] Columns =
    [
        .. typeof(WorkflowStep).GetProperties()
            .Where(p => p.PropertyType == typeof(string) && p.Name.EndsWith("ConfigJson", StringComparison.Ordinal))
            .Select(p => p.Name).Order(StringComparer.Ordinal)
    ];

    private static string Camel(string name) => char.ToLowerInvariant(name[0]) + name[1..];

    [Fact]
    public void There_are_step_config_columns_to_guard()
    {
        Columns.Should().Contain(["TeamConfigJson", "ImageGenerateConfigJson", "PlanConfigJson"]);
    }

    [Fact]
    public void Provider_ownership_decides_every_config_column()
    {
        HashSet<string> extractParams = [.. typeof(StepProviderReferences).GetMethod(nameof(StepProviderReferences.Extract))!
            .GetParameters().Select(p => p.Name!)];
        foreach (string column in Columns)
        {
            bool handled = extractParams.Contains(Camel(column));
            bool listed = StepProviderOwnershipValidator.ConfigColumnsWithoutProviderReference.ContainsKey(column);
            (handled || listed).Should().BeTrue($"{column} is neither read by StepProviderReferences.Extract nor listed in StepProviderOwnershipValidator.ConfigColumnsWithoutProviderReference");
            (handled && listed).Should().BeFalse($"{column} is both handled and listed as having no provider reference");
        }

        StepProviderOwnershipValidator.ConfigColumnsWithoutProviderReference.Keys.Should().OnlyContain(k => Columns.Contains(k));
    }

    [Fact]
    public void Save_validation_decides_every_config_column()
    {
        CreateWorkflowStepRequest request = Request();
        HashSet<string> reached = [];
        foreach (StepType type in Enum.GetValues<StepType>())
        {
            (string? json, string property) = StepConfigSaveValidator.ConfigJsonFor(request with { PlanConfigJson = "{\"shadowOnly\":true}" }, type);
            if (json is not null && property.Length > 0)
                reached.Add(property == ReelBolt.Shared.Editing.StoredCompileConfigReader.LegacyPropertyName ? nameof(WorkflowStep.PlanConfigJson) : property);
        }

        string[] undecided = [.. Columns.Where(c => !reached.Contains(c) && !StepConfigSaveValidator.ConfigColumnsNotInConfigJsonFor.ContainsKey(c))];
        undecided.Should().BeEmpty("each column is either validated by StepConfigSaveValidator.ConfigJsonFor or listed in ConfigColumnsNotInConfigJsonFor");
        string[] both = [.. Columns.Where(c => reached.Contains(c) && StepConfigSaveValidator.ConfigColumnsNotInConfigJsonFor.ContainsKey(c))];
        both.Should().BeEmpty("a column cannot be both validated and listed as not validated");
    }

    [Fact]
    public void The_assistants_step_shape_carries_every_config_column()
    {
        WorkflowStep step = new() { StepType = StepType.Agent };
        foreach (string column in Columns)
            typeof(WorkflowStep).GetProperty(column)!.SetValue(step, "{\"marker\":\"" + column + "\"}");

        CreateWorkflowStepRequest shape = AssistantStepShapes.FromStep(step);

        foreach (string column in Columns.Where(c => !AssistantStepShapes.ConfigColumnsNotCarried.ContainsKey(c)))
        {
            PropertyInfo? property = typeof(CreateWorkflowStepRequest).GetProperty(column);
            property.Should().NotBeNull($"CreateWorkflowStepRequest has no {column}");
            ((string?)property!.GetValue(shape)).Should().Contain(column, $"AssistantStepShapes.FromStep must carry {column} (or list it in ConfigColumnsNotCarried)");
        }
    }

    [Fact]
    public void A_template_step_definition_has_a_slot_for_every_config_column_the_assistant_copies()
    {
        HashSet<string> slots = [.. typeof(WorkflowTemplateStepDefinition).GetProperties().Select(p => p.Name)];
        foreach (string column in Columns.Where(c => !AssistantStepShapes.ConfigColumnsNotCarried.ContainsKey(c)))
            slots.Should().Contain(column, $"WorkflowTemplateStepDefinition has no {column}, so a template cannot carry it");
    }

    [Fact]
    public void The_app_cost_facts_decide_every_config_column()
    {
        HashSet<string> factParams = [.. typeof(AppStepFacts).GetMethods()
            .Where(m => m.Name == nameof(AppStepFacts.From) && m.IsPublic)
            .SelectMany(m => m.GetParameters()).Select(p => p.Name!)];
        foreach (string column in Columns)
        {
            bool handled = factParams.Contains(Camel(column));
            bool listed = AssistantRecipeTools.ConfigColumnsNotUsedForCostFacts.ContainsKey(column);
            (handled || listed).Should().BeTrue($"{column} is neither read by AppStepFacts.From nor listed in AssistantRecipeTools.ConfigColumnsNotUsedForCostFacts");
            (handled && listed).Should().BeFalse($"{column} is both read and listed as not used");
        }
    }

    private static CreateWorkflowStepRequest Request()
    {
        ConstructorInfo ctor = typeof(CreateWorkflowStepRequest).GetConstructors().OrderByDescending(c => c.GetParameters().Length).First();
        object?[] args = [.. ctor.GetParameters().Select(p =>
            p.Name!.EndsWith("ConfigJson", StringComparison.Ordinal) ? "{\"marker\":true}"
            : p.ParameterType == typeof(Guid) ? Guid.NewGuid()
            : p.ParameterType == typeof(int) ? 1
            : p.HasDefaultValue ? p.DefaultValue
            : p.ParameterType.IsValueType ? Activator.CreateInstance(p.ParameterType) : null)];
        return (CreateWorkflowStepRequest)ctor.Invoke(args);
    }
}
