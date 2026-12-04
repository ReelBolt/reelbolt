using System;
using System.Collections.Generic;
using System.Linq;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using ReelBolt.Inference.Api.Agents.Tools;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Assistant;
using ReelBolt.Inference.Api.Services.Assistant.McpListings;
using ReelBolt.Shared.Auth;
using ReelBolt.WorkflowEngine.Tests.Agents;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.McpListings;

/// <summary>
/// The MCP directory listings' data and resolution rules. The drift tests fail the build when a published MCP tool
/// (including one a later initiative adds) has no classification entry, so a new tool can never be served by accident.
/// </summary>
public class McpListingPolicyTests(Xunit.Abstractions.ITestOutputHelper output)
{
    private sealed class User(Guid id) : ICurrentUser
    {
        public Guid UserId { get; } = id;
        public string Email { get; } = "t@example.com";
        public bool IsAuthenticated { get; } = true;
        public bool IsPlatformAdmin { get; } = false;
        public Guid? OrganizationId => TestTenancy.OrgOf(UserId);
        public ReelBolt.Shared.Tenancy.OrganizationRole? OrgRole => ReelBolt.Shared.Tenancy.OrganizationRole.Member;
    }

    /// <summary>Every tool the MCP catalog can publish, admin-gated ones included.</summary>
    public static IReadOnlyList<string> PublishedToolNames()
    {
        using var db = new InferenceApiDbContext(new DbContextOptionsBuilder<InferenceApiDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        Guid id = Guid.NewGuid();
        AssistantToolProvider provider = AssistantToolTestFactory.CreateProvider(db, new User(id));
        return AssistantMcpToolSurface
            .Project(provider.GetTools(new AssistantToolContext(id, Guid.NewGuid())), new HashSet<string>(StringComparer.Ordinal))
            .Select(t => t.Name).ToList();
    }

    [Fact]
    public void Every_published_mcp_tool_has_a_classification_entry()
    {
        string[] missing = PublishedToolNames().Where(n => !McpListingPolicy.Classification.ContainsKey(n)).ToArray();
        missing.Should().BeEmpty("a published MCP tool with no entry in mcp-tool-classification.json is served by no listing; classify it");
    }

    [Fact]
    public void Every_timeline_tool_is_classified_one_by_one_reads_as_read_and_staging_tools_as_edit()
    {
        // The timeline tools ride the bridge, not the provider, so the published-tool test above does not see them.
        string[] reads = ["ReadTimeline", "DescribeTimelineItem", "ListTimelineChanges", "CheckTimeline", "GetTimelineRender",
            "GetMediaAnalysis", "ReadProjectTranscript"];
        IReadOnlyList<string> all = ReelBolt.Inference.Api.Services.Assistant.McpTimelineCatalog.All;
        all.Should().HaveCount(31);
        foreach (string tool in all)
        {
            McpListingPolicy.Classification.Should().ContainKey(tool, "each timeline tool has its own entry");
            string[] expected = reads.Contains(tool) ? ["read"] : tool is "AskSpecialist" or "RenderTimeline" ? ["edit", "spend"] : ["edit"];
            McpListingPolicy.Classification[tool].Order().Should().Equal(expected, tool);
        }

        PublishedToolNames().Concat(all).Distinct(StringComparer.Ordinal).Where(n => !McpListingPolicy.Classification.ContainsKey(n))
            .Should().BeEmpty("the whole catalogue, timeline tools included, is classified");
    }

    [Fact]
    public void An_unclassified_tool_is_refused_by_every_listing()
    {
        McpListingPolicy.ListingIds.Should().NotBeEmpty();
        foreach (string listing in McpListingPolicy.ListingIds)
        {
            McpListingPolicy.IsServed(listing, "ATimelineToolNobodyClassified").Should().BeFalse(listing);
            McpListingPolicy.IsServed(listing, "").Should().BeFalse(listing);
        }
    }

    [Fact]
    public void Classification_entries_for_unpublished_tools_are_allowed_and_listed()
    {
        // An entry for a tool the catalog does not publish (yet) is harmless: the tool cannot be called, so nothing is served.
        // The hard failure is the opposite one, above: a published tool with no entry.
        HashSet<string> published = PublishedToolNames().ToHashSet(StringComparer.Ordinal);
        string[] unpublished = McpListingPolicy.Classification.Keys.Where(k => !published.Contains(k)).OrderBy(k => k).ToArray();
        output.WriteLine("Classification entries for unpublished tools: " + (unpublished.Length == 0 ? "(none)" : string.Join(", ", unpublished)));
    }

    [Fact]
    public void Every_entry_has_known_non_empty_categories()
    {
        McpListingPolicy.Classification.Should().NotBeEmpty();
        foreach ((string tool, IReadOnlySet<string> categories) in McpListingPolicy.Classification)
        {
            categories.Should().NotBeEmpty($"{tool} needs a category");
            categories.Where(c => !McpListingPolicy.Categories.Contains(c)).Should().BeEmpty($"{tool} names an unknown category");
        }
    }

    [Fact]
    public void Listing_ids_are_the_closed_set_and_every_one_has_a_rule()
    {
        McpListingPolicy.DefinedListings.Should().BeEquivalentTo(McpListingPolicy.ListingIds);
        foreach (string id in McpListingPolicy.ListingIds)
            McpListingPolicy.ExcludedCategories(id).Where(c => !McpListingPolicy.Categories.Contains(c)).Should().BeEmpty(id);
    }

    [Fact]
    public void Listing_and_tool_name_rules_in_code_match_the_documented_categories()
    {
        // The README table is the schema; a category added to the data file without code is caught above.
        McpListingPolicy.Categories.Should().BeEquivalentTo(new[]
        {
            "read", "edit", "run", "generate-video", "generate-audio", "generate-image",
            "likeness", "media-egress", "open-world", "spend", "admin", "social", "library-voice",
        });
    }

    [Theory]
    [InlineData("claude", "GenerateSubjectClip", false)]
    [InlineData("claude", "ListProjects", true)]
    [InlineData("chatgpt", "ListProjects", true)]
    [InlineData("nope", "ListProjects", false)]
    [InlineData(null, "ListProjects", false)]
    [InlineData("claude", "NotAClassifiedTool", false)]
    [InlineData("claude", null, false)]
    public void IsServed_follows_entries_exclusions_and_the_closed_listing_set(string? listing, string? tool, bool expected) =>
        McpListingPolicy.IsServed(listing, tool).Should().Be(expected);

    [Fact]
    public void Claude_serves_no_tool_with_an_excluded_category()
    {
        IReadOnlySet<string> excluded = McpListingPolicy.ExcludedCategories("claude");
        foreach ((string tool, IReadOnlySet<string> categories) in McpListingPolicy.Classification)
        {
            // A runGate tool is not judged statically on the run-gated categories; the run-time gate checks the run.
            bool gated = McpListingPolicy.IsRunGateTool(tool);
            bool blocked = categories.Any(c => excluded.Contains(c) && !(gated && McpListingPolicy.RunGatedCategories.Contains(c)));
            McpListingPolicy.IsServed("claude", tool).Should().Be(!blocked, tool);
        }
    }

    [Fact]
    public void Resolve_neither_is_none()
    {
        McpListingPolicy.Resolve([], null).Kind.Should().Be(McpListingKind.None);
    }

    [Fact]
    public void Resolve_claim_wins_and_header_alone_works()
    {
        McpListingPolicy.Resolve(["claude"], "claude").Should().Be(new McpListingResolution(McpListingKind.Listing, "claude"));
        McpListingPolicy.Resolve(["cursor"], null).Should().Be(new McpListingResolution(McpListingKind.Listing, "cursor"));
        McpListingPolicy.Resolve([], "vscode").Should().Be(new McpListingResolution(McpListingKind.Listing, "vscode"));
    }

    [Fact]
    public void Resolve_both_present_and_different_is_a_mismatch()
    {
        McpListingPolicy.Resolve(["claude"], "chatgpt").Kind.Should().Be(McpListingKind.Mismatch);
        McpListingPolicy.Resolve(["claude"], "nope").Kind.Should().Be(McpListingKind.Mismatch);
    }

    [Theory]
    [InlineData("nope")]
    [InlineData("")]
    [InlineData(" claude")]
    [InlineData("Claude")]
    [InlineData("claude,chatgpt")]
    public void Resolve_unknown_or_malformed_serves_nothing(string value)
    {
        McpListingPolicy.Resolve([], value).Kind.Should().Be(McpListingKind.Unknown);
        McpListingPolicy.Resolve([value], null).Kind.Should().Be(McpListingKind.Unknown);
    }

    [Fact]
    public void Resolve_conflicting_claim_values_serve_nothing()
    {
        McpListingPolicy.Resolve(["claude", "chatgpt"], null).Kind.Should().Be(McpListingKind.Unknown);
    }

    [Fact]
    public void Retired_pair_names_are_recognised_and_collapsed_names_are_not()
    {
        McpListingPolicy.IsRetiredPairName("ProposeWorkflow").Should().BeTrue();
        McpListingPolicy.IsRetiredPairName("ApplyWorkflow").Should().BeTrue();
        McpListingPolicy.IsRetiredPairName("ProposeUploadFile").Should().BeTrue();
        McpListingPolicy.IsRetiredPairName("ApplyUploadFile").Should().BeTrue();
        McpListingPolicy.IsRetiredPairName("SaveWorkflow").Should().BeFalse();
        McpListingPolicy.IsRetiredPairName("ListProjects").Should().BeFalse();
    }

    [Theory]
    [InlineData("ExecuteWorkflow")]
    [InlineData("CreateFromTemplate")]
    [InlineData("StepChange")]
    [InlineData("ReviseComposition")]
    public void Run_gated_tools_are_served_at_restricted_listings_but_flagged_for_the_run_gate(string tool)
    {
        McpListingPolicy.IsRunGateTool(tool).Should().BeTrue();
        foreach (string id in McpListingPolicy.ListingIds)
        {
            McpListingPolicy.IsServed(id, tool).Should().BeTrue($"{tool} is listed at {id}; its run is judged per call");
            McpListingPolicy.RunNeedsGate(id, tool).Should().BeTrue(id);
        }
    }

    [Fact]
    public void Run_gate_never_waives_the_other_categories_and_direct_generators_stay_static()
    {
        McpListingPolicy.IsRunGateTool("GenerateSubjectClip").Should().BeFalse();
        McpListingPolicy.IsServed("claude", "GenerateSubjectClip").Should().BeFalse();
        McpListingPolicy.IsServed("claude", "AddLibraryVoice").Should().BeFalse();
        foreach (string tool in McpListingPolicy.Classification.Keys.Where(McpListingPolicy.IsRunGateTool))
        {
            IReadOnlySet<string> cats = McpListingPolicy.Classification[tool];
            foreach (string id in McpListingPolicy.ListingIds)
            {
                bool otherExcluded = cats.Where(c => !McpListingPolicy.RunGatedCategories.Contains(c))
                    .Any(McpListingPolicy.ExcludedCategories(id).Contains);
                McpListingPolicy.IsServed(id, tool).Should().Be(!otherExcluded, $"{tool}@{id}");
            }
        }
    }

    [Fact]
    public void No_listing_serves_a_tool_tagged_library_voice()
    {
        string[] voiceTools = McpListingPolicy.Classification.Where(kv => kv.Value.Contains("library-voice") && !McpListingPolicy.IsRunGateTool(kv.Key)).Select(kv => kv.Key).ToArray();
        voiceTools.Should().Contain(["SearchVoiceLibrary", "AddLibraryVoice"]);
        foreach (string id in McpListingPolicy.ListingIds)
        {
            McpListingPolicy.ExcludedCategories(id).Should().Contain("library-voice", id);
            voiceTools.Where(t => McpListingPolicy.IsServed(id, t)).Should().BeEmpty(id);
        }
    }
}
