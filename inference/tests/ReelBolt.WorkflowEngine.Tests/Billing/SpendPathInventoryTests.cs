using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using AwesomeAssertions;
using ReelBolt.Inference.Api.Agents.Tools;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Billing;

/// <summary>One reviewed spend path: what holds the money, and which file opens its usage scope.</summary>
public sealed record SpendPathRow(string HoldSource, string ScopeOpenedByFile);

/// <summary>The reviewed inventory of every class that can reach a paid provider.</summary>
public static class SpendPathCatalog
{
    public static readonly IReadOnlyDictionary<string, SpendPathRow> Reviewed =
        new Dictionary<string, SpendPathRow>(StringComparer.Ordinal)
        {
            ["ReelBolt.Inference.Api.Agents.AssistantAgent"] =
                new("NonWorkflowChargeService assistant turn", "Controllers/AssistantChatController.cs"),
            ["ReelBolt.Inference.Api.Agents.FileProcessing.FileSummarizerAgentImpl"] =
                new("UsageScope file summarization, platform usage", "Services/Background/FileSummarizationService.cs"),
            ["ReelBolt.Inference.Api.Controllers.AssistantChatController"] =
                new("NonWorkflowChargeService assistant turn", "Controllers/AssistantChatController.cs"),
            ["ReelBolt.Inference.Api.Controllers.EditTimelinesController"] =
                new("NonWorkflowChargeService editor-agent hold", "Controllers/EditTimelinesController.cs"),
            ["ReelBolt.Inference.Api.Controllers.PostTextsController"] =
                new("NonWorkflowChargeService post-text hold", "Controllers/PostTextsController.cs"),
            ["ReelBolt.Inference.Api.Services.Assistant.McpTimelineToolFactory"] =
                new("NonWorkflowChargeService MCP turn", "Controllers/AssistantToolBridgeController.cs"),
            ["ReelBolt.Inference.Api.Services.Editing.AgentEditProposalModel"] =
                new("NonWorkflowChargeService editor-agent hold", "Controllers/EditTimelinesController.cs"),
            ["ReelBolt.Inference.Api.Services.Editing.EditorAgentLoop"] =
                new("NonWorkflowChargeService editor-agent hold", "Controllers/EditTimelinesController.cs"),
            ["ReelBolt.Inference.Api.Services.PostTexts.PostTextWriter"] =
                new("NonWorkflowChargeService post-text hold", "Controllers/PostTextsController.cs"),
        };
}

/// <summary>
/// The structural half of S32: a new class that holds a chat or vendor client does not compile into a
/// green build until someone writes its row in <see cref="SpendPathCatalog"/>.
/// </summary>
public sealed class SpendPathInventoryTests
{
    private static readonly HashSet<string> SpendTriggerTypes =
    [
        "IChatClient",
        "IAgentChatClientProvider",
        "FalQueueClient"
    ];

    [Fact]
    public void Every_class_that_can_call_a_paid_provider_is_on_the_reviewed_inventory()
    {
        List<string> discovered = Discovered()
            .Select(t => t.FullName!)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToList();

        discovered.Should().NotBeEmpty("the reflection scan must actually read the Inference API assembly");
        discovered.Should().BeEquivalentTo(SpendPathCatalog.Reviewed.Keys.OrderBy(n => n, StringComparer.Ordinal),
            because: "every class that can reach a paid provider names its hold source, or is free by policy, in this inventory");
    }

    [Fact]
    public void Every_inventory_row_names_a_hold_source_and_a_scope_opening_file()
    {
        SpendPathCatalog.Reviewed.Values.Should().OnlyContain(r => !string.IsNullOrWhiteSpace(r.HoldSource));
        SpendPathCatalog.Reviewed.Values.Should().OnlyContain(r => r.ScopeOpenedByFile.EndsWith(".cs", StringComparison.Ordinal));
    }

    private static IEnumerable<Type> Discovered() =>
        typeof(AssistantToolProvider).Assembly.GetTypes()
            .Where(t => t.IsClass && !t.IsAbstract && !t.IsNested && t.Namespace is not null && t.Namespace.StartsWith("ReelBolt", StringComparison.Ordinal))
            .Where(t => t.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                .Any(c => c.GetParameters().Any(p => SpendTriggerTypes.Contains(SimpleName(p.ParameterType)))));

    private static string SimpleName(Type type) => type.Name.Split('`')[0];
}

/// <summary>
/// Every class that takes a credit hold is listed here with where its number comes from. A new hand-rolled
/// <c>BeginHoldAsync</c> call site is not in the registry, so the build fails until someone names its source.
/// </summary>
public class SpendHoldCallSiteInventoryTests
{
    private static readonly Dictionary<string, string> HoldCallers = new(StringComparer.Ordinal)
    {
        ["ReelBolt.Inference.Api/Services/Billing/NonWorkflowChargeService.cs"] = "the hold implementation itself",
        ["ReelBolt.Inference.Api/Controllers/EditTimelinesController.cs"] = "SpendEnvelope (editor-agent host)",
        ["ReelBolt.Inference.Api/Services/Editing/SpecialistAskService.cs"] = "SpendEnvelope (AskSpecialist host)",
        ["ReelBolt.Inference.Api/Controllers/MediaAnalysisController.cs"] = "legacy: transcript and shot-captions estimators",
        ["ReelBolt.Inference.Api/Services/Uploads/UploadTranscriptDecision.cs"] = "transcript estimator, priced and held before the upload's transcript is published",
        ["ReelBolt.Inference.Api/Controllers/EditImageOperationsController.cs"] = "legacy: image operation estimate",
        ["ReelBolt.Inference.Api/Controllers/EditImageDocumentsController.cs"] = "legacy: image document estimate",
        ["ReelBolt.Inference.Api/Controllers/PostTextsController.cs"] = "legacy: post-text estimate",
        ["ReelBolt.Inference.Api/Services/Avatars/Builds/AvatarBuildService.cs"] = "legacy: avatar build estimate",
        ["ReelBolt.Inference.Api/Services/Avatars/Builds/AvatarBuildService.Videos.cs"] = "legacy: avatar video estimate",
        ["ReelBolt.Inference.Api/Services/DeviceCloud/DeviceCloudService.cs"] = "device cloud estimate: the accepted speech or video price, held once and settled at that price",
    };

    private static string SourceRoot()
    {
        string? dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "ReelBolt.sln"))) dir = Path.GetDirectoryName(dir);
        dir.Should().NotBeNull("the repo's inference root must be found");
        return Path.Combine(dir!, "src");
    }

    private static IEnumerable<(string Rel, string Text)> SourceFiles()
    {
        string src = SourceRoot();
        foreach (string file in Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(src, file).Replace('\\', '/');
            if (rel.Contains("/obj/") || rel.Contains("/bin/") || rel.StartsWith("obj/") || rel.StartsWith("bin/")) continue;
            yield return (rel, File.ReadAllText(file));
        }
    }

    [Fact]
    public void Every_credit_hold_call_site_is_in_the_inventory()
    {
        List<string> offenders = SourceFiles()
            .Where(f => f.Text.Contains("BeginHoldAsync(", StringComparison.Ordinal) && !HoldCallers.ContainsKey(f.Rel))
            .Select(f => f.Rel)
            .ToList();

        offenders.Should().BeEmpty("a new hold must name its source in SpendHoldCallSiteInventoryTests (SpendEnvelope or an estimator)");
    }

    [Fact]
    public void The_inventory_names_a_source_that_exists()
    {
        HashSet<string> files = [.. SourceFiles().Select(f => f.Rel)];
        foreach ((string path, string source) in HoldCallers)
        {
            files.Should().Contain(path);
            source.Should().NotBeNullOrWhiteSpace();
        }
    }

    [Fact]
    public void The_session_hosts_read_the_hold_and_the_loop_bound_from_the_envelope()
    {
        Dictionary<string, string> texts = SourceFiles().ToDictionary(f => f.Rel, f => f.Text);

        foreach (string path in new[]
                 {
                     "ReelBolt.Inference.Api/Controllers/EditTimelinesController.cs",
                     "ReelBolt.Inference.Api/Services/Editing/SpecialistAskService.cs"
                 })
        {
            texts[path].Should().Contain("SpendEnvelope.", $"{path} must plan its hold through the envelope");
        }

        texts["ReelBolt.Inference.Api/Services/Editing/EditorAgentProposalModel.cs"]
            .Should().Contain("SpendEnvelope.EditorRounds", "the loop bound is the envelope's round count, not the raw config");
    }

    [Fact]
    public void There_is_exactly_one_SpendEnvelope_implementation()
    {
        List<string> declarations = SourceFiles()
            .Where(f => f.Text.Contains("sealed class SpendEnvelope", StringComparison.Ordinal))
            .Select(f => f.Rel)
            .ToList();

        declarations.Should().ContainSingle().Which.Should().Be("ReelBolt.Shared/Billing/SpendEnvelope.cs");
    }
}
