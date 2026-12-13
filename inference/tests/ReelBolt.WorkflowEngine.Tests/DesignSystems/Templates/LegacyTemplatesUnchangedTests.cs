using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AwesomeAssertions;
using ReelBolt.Shared.Workflows;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.DesignSystems.Templates;

/// <summary>
/// Pins the byte-level serialization of the three legacy promo templates. Phase 2 adds new
/// template steps and a trailing record member to <see cref="WorkflowTemplateStepDefinition"/>,
/// so this test proves the old templates did not change.
/// </summary>
public class LegacyTemplatesUnchangedTests
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() }
    };

    // Re-pinned deliberately when every shipped review loop gained WorkflowTemplateCatalog.ShippedReviewLoopConfigJson
    // (docs/design/review-loop-adjustments.md): the review step's config is the only change to these three templates.
    // Re-pinned again when the shipped config gained visualCheck.qualityChecks (render quality checks): same single change.
    private static readonly Dictionary<string, string> Expected = new()
    {
        ["quick-win-promo"] = "24a6485ef2f65c14c3f333221ac7dadd0fd9862bc28597f62cbe1a253dbc538c",
        ["quick-win-promo-plates"] = "3c8acfc7cde9b232cef08813ed2704817ebd99036ba32aed16fd45fc5a96cb92",
        ["quick-win-promo-plates-ds"] = "adaef2c582eb5c9ebeb90cc16cc5d56ca8b39a48dd26f987887b5b519c63ecb0",
        ["quick-win-promo-ds"] = "01fa91e59a468df79e82928d7df76db7ae7cbbfccf4d7175dcbfdbce9d8062d2",
        ["lean-context-promo"] = "d4753859225edf78733fa3c1ac46fa2b274fc9f5671bed9f3e124cee02fd36b5"
    };

    private static string Hash(string key)
    {
        WorkflowTemplateDefinition? template = WorkflowTemplateCatalog.BaseByKey(key);
        template.Should().NotBeNull($"template '{key}' must be registered in WorkflowTemplateCatalog");
        // The curated app manifest is presentation only (docs/workflow-apps.md): it never changes the steps or the
        // version, so the pin is over the definition without it.
        string json = JsonSerializer.Serialize(template! with { AppManifest = null }, Options);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(json)));
    }

    [Theory]
    [InlineData("quick-win-promo")]
    [InlineData("quick-win-promo-plates")]
    [InlineData("quick-win-promo-ds")]
    [InlineData("quick-win-promo-plates-ds")]
    [InlineData("lean-context-promo")]
    public void Legacy_template_definition_is_byte_stable(string key)
    {
        string actual = Hash(key);
        actual.Should().Be(Expected[key], $"template {key} changed; actual hash is {actual}");
    }

    [Fact]
    public void Legacy_templates_keep_their_shape()
    {
        WorkflowTemplateCatalog.BaseByKey("quick-win-promo")!.Steps.Should().HaveCount(12);
        WorkflowTemplateCatalog.BaseByKey("quick-win-promo")!.AutoCreateOnProject.Should().BeTrue();
        WorkflowTemplateCatalog.BaseByKey("quick-win-promo-plates")!.Steps.Should().HaveCount(13);
        WorkflowTemplateCatalog.BaseByKey("quick-win-promo-ds")!.AutoCreateOnProject.Should().BeFalse();
        WorkflowTemplateCatalog.BaseByKey("lean-context-promo")!.AutoCreateOnProject.Should().BeFalse();
    }
}
