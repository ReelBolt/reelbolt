using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using AwesomeAssertions;
using ReelBolt.Inference.Api.Services.Assistant.McpListings;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.McpListings;

/// <summary>The ready-made MCP prompts per listing: drift against the served tools, the submission copy, and buyer words.</summary>
public class McpListingPromptsTests
{
    private static readonly string[] BannedBuyerWords = ["ffmpeg", "remotion", "docker", "postgres"];

    public static IEnumerable<object[]> Listings() => McpListingPolicy.ListingIds.OrderBy(i => i, StringComparer.Ordinal).Select(i => new object[] { i });

    /// <summary>The prompt as a client would see it with no arguments: every placeholder replaced by its default.</summary>
    private static string Rendered(McpPrompt prompt) =>
        prompt.Arguments.Aggregate(prompt.Text, (text, a) => text.Replace("{" + a.Name + "}", a.Default, StringComparison.Ordinal));

    [Theory]
    [MemberData(nameof(Listings))]
    public void Every_listing_has_three_to_five_uniquely_named_prompts(string listing)
    {
        IReadOnlyList<McpPrompt> prompts = McpListingPrompts.For(listing);
        prompts.Count.Should().BeInRange(3, 5);
        prompts.Select(p => p.Name).Should().OnlyHaveUniqueItems();
        prompts.Should().OnlyContain(p => Regex.IsMatch(p.Name, "^[a-z][a-z0-9-]*$") && p.Title.Length > 0 && p.Description.Length > 0);
    }

    [Theory]
    [MemberData(nameof(Listings))]
    public void A_prompt_only_leads_to_tools_its_listing_serves_and_names_no_other(string listing)
    {
        string[] known = McpListingPolicy.Classification.Keys.Concat(McpListingPolicyTests.PublishedToolNames()).Distinct().ToArray();
        foreach (McpPrompt prompt in McpListingPrompts.For(listing))
        {
            prompt.Tools.Should().NotBeEmpty(prompt.Name);
            foreach (string tool in prompt.Tools)
                McpListingPolicy.IsServed(listing, tool).Should().BeTrue($"{listing}'s prompt {prompt.Name} leads to {tool}, which that listing does not serve");
            foreach (string tool in known.Where(t => Regex.IsMatch(prompt.Text + " " + prompt.Description, $@"\b{Regex.Escape(t)}\b")))
                McpListingPolicy.IsServed(listing, tool).Should().BeTrue($"{listing}'s prompt {prompt.Name} names {tool}");
        }
    }

    [Theory]
    [MemberData(nameof(Listings))]
    public void Placeholders_match_declared_arguments_and_every_argument_has_a_default(string listing)
    {
        foreach (McpPrompt prompt in McpListingPrompts.For(listing))
        {
            string[] used = Regex.Matches(prompt.Text, @"\{([a-z]+)\}").Select(m => m.Groups[1].Value).Distinct().ToArray();
            used.Should().BeEquivalentTo(prompt.Arguments.Select(a => a.Name), prompt.Name);
            prompt.Arguments.Should().OnlyContain(a => a.Default.Length > 0 && a.Description.Length > 0);
            Rendered(prompt).Should().NotContain("{");
        }
    }

    [Theory]
    [MemberData(nameof(Listings))]
    public void Prompt_copy_has_no_media_tool_rendering_stack_or_database_words(string listing)
    {
        foreach (McpPrompt prompt in McpListingPrompts.For(listing))
            foreach (string word in BannedBuyerWords)
                (prompt.Text + prompt.Title + prompt.Description).Should().NotContainEquivalentOf(word);
    }

    [Fact]
    public void Claude_prompts_start_with_the_three_submission_examples_and_ask_for_no_generation()
    {
        IReadOnlyList<McpPrompt> claude = McpListingPrompts.For("claude");
        claude.Take(3).Select(Rendered).Should().Equal(
            "Show me the last five runs in my ReelBolt project and tell me which ones failed.",
            "Open my product launch workflow and list the steps in order.",
            "Check my product launch workflow for errors and tell me what a run would cost.");
        foreach (McpPrompt prompt in claude)
            Rendered(prompt).Should().NotMatchRegex("(?i)generat|make a short video|avatar|narrat");
    }

    [Fact]
    public void ChatGpt_prompts_are_the_three_starters_within_128_characters()
    {
        IReadOnlyList<McpPrompt> chatgpt = McpListingPrompts.For("chatgpt");
        chatgpt.Select(Rendered).Should().Equal(
            "Show me the last five runs in my ReelBolt project and tell me which ones failed.",
            "Open my product launch workflow and list the steps in order.",
            "Make a short video about my product launch in my ReelBolt project.");
        chatgpt.Should().OnlyContain(p => Rendered(p).Length <= 128);
    }

    [Fact]
    public void Plain_mcp_and_an_unknown_listing_get_the_generic_set()
    {
        McpListingPrompts.For(null).Select(p => p.Name).Should().Equal(McpListingPrompts.For("microsoft").Select(p => p.Name));
        McpListingPrompts.For("nope").Select(p => p.Name).Should().Equal(McpListingPrompts.For(null).Select(p => p.Name));
        foreach (string general in new[] { "microsoft", "gemini", "community" })
            McpListingPrompts.For(general).Select(p => p.Name).Should().Equal(McpListingPrompts.For(null).Select(p => p.Name));
    }
}
