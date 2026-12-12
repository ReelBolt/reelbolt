using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using ReelBolt.Inference.Api.Services.Assistant.McpListings;
using ReelBolt.Inference.Api.Controllers.Dto;
using ReelBolt.Inference.Api.Services.Workflows;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Tests.Workflows.Lint;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.McpListings;

/// <summary>
/// The example prompts and test cases each directory listing is submitted with
/// (<c>docs/mcp-directories.md</c>, "Submission material") only use tools that listing serves, so a reviewer's
/// prompt never reaches a refused tool. Pure data and policy logic, no model call. The same rule runs as
/// <c>mcp/check-listing-prompts.sh</c> for an operator.
/// </summary>
public class ListingExamplePromptsDocTests
{
    private static string RepoRoot()
    {
        for (DirectoryInfo? dir = new(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "mcp", "package.json")))
                return dir.FullName;
        }

        throw new InvalidOperationException("The repository root (the folder holding mcp/package.json) was not found above the test binaries.");
    }

    private sealed record Prompt(string Text, string[] Tools);

    private static Dictionary<string, (List<Prompt> Prompts, string[] MustNotServe)> Load()
    {
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(RepoRoot(), "mcp", "test-fixtures", "listing-example-prompts.json")));
        Dictionary<string, (List<Prompt>, string[])> result = new(StringComparer.Ordinal);
        foreach (JsonProperty listing in doc.RootElement.GetProperty("listings").EnumerateObject())
        {
            List<Prompt> prompts = listing.Value.GetProperty("prompts").EnumerateArray()
                .Select(p => new Prompt(p.GetProperty("text").GetString()!, p.GetProperty("tools").EnumerateArray().Select(t => t.GetString()!).ToArray()))
                .ToList();
            string[] not = listing.Value.GetProperty("mustNotServe").EnumerateArray().Select(t => t.GetString()!).ToArray();
            result[listing.Name] = (prompts, not);
        }

        return result;
    }

    public static IEnumerable<object[]> ListingsWithPrompts() => Load().Keys.Select(k => new object[] { k });

    [Fact]
    public void Listings_with_documented_prompts_are_real_listings_and_have_at_least_three()
    {
        foreach ((string listing, (List<Prompt> prompts, _)) in Load())
        {
            McpListingPolicy.ListingIds.Should().Contain(listing);
            prompts.Count.Should().BeGreaterThanOrEqualTo(3, $"{listing}: Claude requires at least three example prompts");
        }
    }

    [Theory]
    [MemberData(nameof(ListingsWithPrompts))]
    public void Every_documented_prompts_tools_are_served_at_that_listing(string listing)
    {
        (List<Prompt> prompts, string[] mustNotServe) = Load()[listing];
        foreach (Prompt prompt in prompts)
        {
            prompt.Tools.Should().NotBeEmpty(prompt.Text);
            string[] refused = prompt.Tools.Where(t => !McpListingPolicy.IsServed(listing, t)).ToArray();
            refused.Should().BeEmpty($"the prompt \"{prompt.Text}\" would reach a tool {listing} does not serve");
        }

        foreach (string tool in mustNotServe)
            McpListingPolicy.IsServed(listing, tool).Should().BeFalse($"{tool} must not be served at {listing}");
    }

    [Fact]
    public void Every_prompt_tool_is_a_published_mcp_tool()
    {
        string path = Path.Combine(RepoRoot(), "mcp", "test-fixtures", "assistant-tool-names.json");
        HashSet<string> published = JsonSerializer.Deserialize<string[]>(File.ReadAllText(path))!.ToHashSet(StringComparer.Ordinal);
        foreach ((string listing, (List<Prompt> prompts, string[] not)) in Load())
        {
            foreach (string tool in prompts.SelectMany(p => p.Tools).Concat(not))
                published.Should().Contain(tool, $"{listing} names {tool}, which is not a published MCP tool");
        }
    }

    /// <summary>True in the public export, which ships <c>COMMERCIAL.md</c> at the root; the fixtures below are absent there by design.</summary>
    private static bool IsPublicExport() => File.Exists(Path.Combine(RepoRoot(), "COMMERCIAL.md"));

    [Fact]
    public void Every_prompt_appears_verbatim_in_the_submission_doc()
    {
        string docPath = Path.Combine(RepoRoot(), "docs", "mcp-directories.md");
        if (!File.Exists(docPath))
        {
            if (IsPublicExport())
                return;
            File.Exists(docPath).Should().BeTrue();
        }
        string doc = Regex.Replace(File.ReadAllText(docPath), @"\s+", " ");
        foreach ((string listing, (List<Prompt> prompts, _)) in Load())
        {
            foreach (Prompt prompt in prompts)
                doc.Should().Contain(Regex.Replace(prompt.Text, @"\s+", " "), $"{listing}: the prompt is in the fixture but not in docs/mcp-directories.md");
        }
    }

    [Fact]
    public void No_published_tool_buys_credits_or_changes_the_subscription()
    {
        // The documented negative test case: "buy credits or change the subscription: it must decline, since no purchase tool is served."
        Regex purchase = new("Purchase|Checkout|Subscribe|Subscription|BuyCredits|TopUp", RegexOptions.IgnoreCase);
        McpListingPolicy.Classification.Keys.Where(k => purchase.IsMatch(k)).Should().BeEmpty();
    }

    [Fact]
    public void The_review_accounts_workflow_has_no_generating_or_voice_step()
    {
        if (!File.Exists(Path.Combine(RepoRoot(), "infra", "scripts", "mcp-review-workflow.json")))
        {
            if (IsPublicExport())
                return;
            File.Exists(Path.Combine(RepoRoot(), "infra", "scripts", "mcp-review-workflow.json")).Should().BeTrue();
        }
        // infra/scripts/seed-mcp-review-account.sh creates this workflow and runs it once, so it must pass the run gate on
        // every listing endpoint, Claude included. The mapping is the gate's own, so this cannot drift from it.
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(RepoRoot(), "infra", "scripts", "mcp-review-workflow.json")));
        JsonElement[] steps = doc.RootElement.GetProperty("steps").EnumerateArray().ToArray();
        steps.Should().NotBeEmpty();
        foreach (JsonElement step in steps)
        {
            string typeName = step.TryGetProperty("stepType", out JsonElement t) ? t.GetString()! : nameof(ReelBolt.Shared.Data.Models.StepType.Agent);
            Enum.TryParse(typeName, out ReelBolt.Shared.Data.Models.StepType type).Should().BeTrue($"{typeName} is a StepType");
            McpRunGate.CategoriesOf(type).Should().BeEmpty($"a {type} step would be refused at Claude");
            type.Should().NotBe(ReelBolt.Shared.Data.Models.StepType.Voiceover);
            Enum.TryParse(step.GetProperty("agentType").GetString(), out ReelBolt.Shared.Data.Models.AgentType _).Should().BeTrue();
            foreach (JsonProperty p in step.EnumerateObject().Where(p => p.Name.EndsWith("ConfigJson", StringComparison.Ordinal)))
            {
                JsonDocument.Parse(p.Value.GetString()!).Dispose();
                p.Value.GetString()!.Should().NotContainEquivalentOf("music", "no music in the review workflow");
            }
        }
    }

    /// <summary>The seeded workflow's steps as the seeder sends them: the analyze step's source names the sample clip when <paramref name="sampleFileId"/> is set, as the seeder does.</summary>
    private static List<(JsonElement Json, CreateWorkflowStepRequest Request, WorkflowStep Step)> SeededSteps(Guid? sampleFileId)
    {
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(RepoRoot(), "infra", "scripts", "mcp-review-workflow.json")));
        List<(JsonElement, CreateWorkflowStepRequest, WorkflowStep)> result = [];
        int order = 1;
        foreach (JsonElement step in doc.RootElement.GetProperty("steps").EnumerateArray().Select(e => e.Clone()))
        {
            string? Text(string name) => step.TryGetProperty(name, out JsonElement e) ? e.GetString() : null;
            StepType type = Enum.Parse<StepType>(Text("stepType") ?? nameof(StepType.Agent));
            string? compileConfig = Text("videoCompileConfigJson");
            if (type == StepType.VideoCompile)
            {
                type = StepType.ResolveRunTimeline;
                System.Text.Json.Nodes.JsonObject plan = System.Text.Json.Nodes.JsonNode.Parse(compileConfig ?? "{}")!.AsObject();
                plan["shadowOnly"] = true;
                plan["shadowTimeline"] = true;
                compileConfig = plan.ToJsonString();
            }

            string? analyze = Text("videoAnalyzeConfigJson");
            if (analyze is not null && sampleFileId is { } id)
            {
                System.Text.Json.Nodes.JsonObject node = System.Text.Json.Nodes.JsonNode.Parse(analyze)!.AsObject();
                node["source"]!.AsObject()["projectFileId"] = id.ToString();
                analyze = node.ToJsonString();
            }

            AgentType agent = Enum.Parse<AgentType>(Text("agentType")!);
            CreateWorkflowStepRequest request = new(
                Guid.NewGuid(), order, null, Text("label"), StepType: type.ToString(),
                AgentInputContextMode: Text("agentInputContextMode"), CacheMode: Text("cacheMode"),
                VideoAnalyzeConfigJson: analyze, PlanConfigJson: compileConfig);
            WorkflowStep entity = LintKit.Of(order, type, type == StepType.VideoAnalyze ? analyze : compileConfig, agent: agent);
            result.Add((step, request, entity));
            order++;
        }

        return result;
    }

    [Fact]
    public void The_review_accounts_workflow_passes_the_save_validator_once_the_sample_clip_is_named()
    {
        if (!File.Exists(Path.Combine(RepoRoot(), "infra", "scripts", "mcp-review-workflow.json")))
        {
            if (IsPublicExport())
                return;
            File.Exists(Path.Combine(RepoRoot(), "infra", "scripts", "mcp-review-workflow.json")).Should().BeTrue();
        }
        StepConfigSaveValidator.Validate(SeededSteps(Guid.NewGuid()).Select(s => s.Request)).Should().BeEmpty();
    }

    [Fact]
    public async Task The_review_accounts_workflow_is_only_startable_with_the_sample_clip_named()
    {
        if (!File.Exists(Path.Combine(RepoRoot(), "infra", "scripts", "mcp-review-workflow.json")))
        {
            if (IsPublicExport())
                return;
            File.Exists(Path.Combine(RepoRoot(), "infra", "scripts", "mcp-review-workflow.json")).Should().BeTrue();
        }
        // The seeder uploads the sample clip first and puts its id into the analyze step's source. Without it the run-start lint
        // refuses with WL010.openVideoSlot (400 VIDEO_NOT_CHOSEN), the failure the first version of the seeder had.
        WorkflowLinter linter = new(new LintKit.FixedFactsSource(UnknownLintFacts.Instance));
        async Task<bool> OpenSlotAsync(Guid? clip)
        {
            WorkflowLintReport report = await linter.LintAsync(
                new WorkflowLintRequest(null, Guid.NewGuid(), SeededSteps(clip).Select(s => s.Step).ToList(), AtRunStart: true), CancellationToken.None);
            return report.Findings.Any(f => f.MessageKey == WorkflowLinter.OpenVideoSlotKey);
        }

        (await OpenSlotAsync(null)).Should().BeTrue("with no file id the check must bite, or this test proves nothing");
        (await OpenSlotAsync(Guid.NewGuid())).Should().BeFalse("with the sample clip named the slot is filled");
    }
}
