using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using AwesomeAssertions;
using ReelBolt.Inference.Api.Services.Assistant.McpListings;
using ReelBolt.Inference.Api.Services.Billing;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.McpListings;

/// <summary>The per-listing server instructions, the refusal sentence and the purchase-wording rule.</summary>
public class McpListingGuidanceTests
{
    private static readonly string[] BannedBuyerWords = ["ffmpeg", "remotion", "docker", "postgres"];

    private static readonly string[] PurchaseWords = ["top up", "top-up", "topup", "checkout", "purchase", "buy ", "plan & billing", "billing page", "http", "upgrade", "subscribe"];

    private static IEnumerable<string> AllTexts(string listing)
    {
        yield return McpListingGuidance.InstructionsFor(listing);
        yield return McpListingGuidance.WhatWorksHere(listing);
        yield return McpListingGuidance.LeadFor(listing);
    }

    public static IEnumerable<object[]> Listings() => McpListingPolicy.ListingIds.OrderBy(i => i, StringComparer.Ordinal).Select(i => new object[] { i });

    [Fact]
    public void Every_listing_id_has_its_own_lead_and_refusal_sentence()
    {
        foreach (string id in McpListingPolicy.ListingIds)
        {
            McpListingGuidance.LeadFor(id).Should().NotBeNullOrWhiteSpace(id);
            McpListingGuidance.InstructionsFor(id).Should().StartWith(McpListingGuidance.LeadFor(id), id);
            McpListingGuidance.WhatWorksHere(id).Should().NotBe(McpListingGuidance.WhatWorksHere(null), $"{id} must say what works at it");
        }
    }

    [Fact]
    public void Leads_match_the_listing_story()
    {
        McpListingGuidance.InstructionsFor("claude").Should().Contain("edits, reviews and analyses").And.Contain("AI generation is not available here");
        McpListingGuidance.InstructionsFor("chatgpt").Should().Contain("turns a prompt into a video").And.Contain("consent");
        McpListingGuidance.InstructionsFor("cursor").Should().Contain("video as code").And.Contain("repository");
        McpListingGuidance.InstructionsFor("vscode").Should().Be(McpListingGuidance.InstructionsFor("cursor"));
        foreach (string general in new[] { "microsoft", "gemini", "community" })
            McpListingGuidance.InstructionsFor(general).Should().StartWith("This connector makes and edits videos from a prompt, a template or your own files.");
    }

    [Fact]
    public void Plain_mcp_and_an_unknown_listing_keep_the_generic_text()
    {
        McpListingGuidance.InstructionsFor(null).Should().Be(McpListingGuidance.GenericInstructions);
        McpListingGuidance.InstructionsFor("nope").Should().Be(McpListingGuidance.GenericInstructions);
        McpListingGuidance.GenericInstructions.Should().Contain("`context`").And.Contain("never a tool argument");
    }

    [Theory]
    [MemberData(nameof(Listings))]
    public void Every_text_walks_create_run_look_revise_and_keeps_the_context_sentence(string listing)
    {
        string text = McpListingGuidance.InstructionsFor(listing);
        text.Should().Contain("Create:").And.Contain("Run:").And.Contain("Look:").And.Contain("Revise:").And.Contain("`context`");
    }

    [Theory]
    [MemberData(nameof(Listings))]
    public void A_listings_text_names_no_tool_it_does_not_serve(string listing)
    {
        string[] known = McpListingPolicy.Classification.Keys.Concat(McpListingPolicyTests.PublishedToolNames()).Distinct().ToArray();
        foreach (string text in AllTexts(listing))
            foreach (string tool in known)
                if (Regex.IsMatch(text, $@"\b{Regex.Escape(tool)}\b"))
                    McpListingPolicy.IsServed(listing, tool).Should().BeTrue($"{listing}'s text names {tool}, which that listing does not serve");
    }

    [Theory]
    [MemberData(nameof(Listings))]
    public void Buyer_copy_names_no_media_tool_rendering_stack_or_database(string listing)
    {
        foreach (string text in AllTexts(listing).Append(McpListingGuidance.GenericInstructions))
            foreach (string word in BannedBuyerWords)
                text.Should().NotContainEquivalentOf(word);
    }

    [Fact]
    public void Claude_text_makes_no_generation_promise_and_names_no_generation_tool()
    {
        string text = McpListingGuidance.InstructionsFor("claude");
        foreach (string tool in new[] { "GenerateSubjectClip", "ImportLibraryAvatar", "CreateAvatarVariant", "EnhanceVideo", "DesignGraphic", "avatar" })
            text.Should().NotContainEquivalentOf(tool);
    }

    [Theory]
    [InlineData("chatgpt", true)]
    [InlineData("microsoft", true)]
    [InlineData("claude", false)]
    [InlineData("gemini", false)]
    [InlineData("cursor", false)]
    [InlineData("vscode", false)]
    [InlineData("community", false)]
    [InlineData(null, false)]
    public void Only_chatgpt_and_microsoft_bar_purchase_wording(string? listing, bool bars) =>
        McpListingGuidance.BarsPurchaseWording(listing).Should().Be(bars);

    [Theory]
    [InlineData("chatgpt")]
    [InlineData("microsoft")]
    public void Credit_refusals_for_the_barred_listings_say_more_credits_and_carry_no_way_to_pay(string listing)
    {
        McpListingGuidance.BarsPurchaseWording(listing).Should().BeTrue();
        string[] texts =
        [
            NonWorkflowChargeResults.AssistantRefusalText(new TurnHold(false, null, 0, 0, NonWorkflowChargeCodes.InsufficientCredits), barsPurchaseWording: true),
            NonWorkflowChargeResults.AssistantStopText(NonWorkflowChargeCodes.InsufficientCredits, barsPurchaseWording: true),
            CreditShortfallMessage.Build(5000, null, 1000),
            CreditShortfallMessage.BuildFromCredits(12, 4, 3),
        ];
        foreach (string text in texts)
        {
            foreach (string word in PurchaseWords)
                text.Should().NotContainEquivalentOf(word);
            text.Should().MatchRegex("(?i)credits");
        }
        texts[0].Should().Contain("needs more credits");
        texts[1].Should().Contain("needs more credits");
    }

    [Fact]
    public void Other_listings_and_the_chat_keep_the_add_credits_wording()
    {
        NonWorkflowChargeResults.AssistantRefusalText(new TurnHold(false, null, 0, 0, NonWorkflowChargeCodes.InsufficientCredits))
            .Should().Contain("Plan & billing");
        NonWorkflowChargeResults.AssistantStopText(NonWorkflowChargeCodes.InsufficientCredits).Should().Contain("Plan & billing");
    }

    private static readonly string[] BarredWords = ["plan & billing", "plan \\u0026 billing", "add credits", "top up", "top-up", "checkout", "purchase", "upgrade", "billing page"];

    private static string SrcDir()
    {
        string? dir = AppContext.BaseDirectory;
        while (dir is not null && !System.IO.File.Exists(System.IO.Path.Combine(dir, "ReelBolt.sln")))
            dir = System.IO.Path.GetDirectoryName(dir);
        return System.IO.Path.Combine(dir ?? throw new InvalidOperationException("inference folder not found"), "src");
    }

    [Fact]
    public void Tool_internal_credit_refusals_lose_the_purchase_sentence_for_the_barred_listings()
    {
        // The real shapes: the picture-edit style 402 body, and the avatar build refusal (reached through CreateAvatarVariant).
        var hold = new ChargeHold(false, null, 5000, 1000, NonWorkflowChargeCodes.InsufficientCredits);
        object? body = ((Microsoft.AspNetCore.Mvc.ObjectResult)NonWorkflowChargeResults.Refusal(hold, "picture edit")).Value;
        string json = System.Text.Json.JsonSerializer.Serialize(body);
        json.Should().Contain("\\u0026", "the ampersand is JSON-escaped in a tool result");

        System.Reflection.MethodInfo holdRefusal = typeof(ReelBolt.Inference.Api.Services.Avatars.Builds.AvatarBuildService)
            .GetMethod("HoldRefusal", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        object refusal = holdRefusal.Invoke(null, [hold, "variant"])!;
        string avatarMessage = (string)refusal.GetType().GetProperty("Message")!.GetValue(refusal)!;

        foreach (string text in new[] { json, avatarMessage, System.Text.Json.JsonSerializer.Serialize(new { message = avatarMessage }),
                     "Step 2 (x) saved its outputs as project files but the workspace is over its storage limit; " + NonWorkflowChargeResults.StorageUpgradeClause })
        {
            string rewritten = NonWorkflowChargeResults.WithoutPurchaseWording(text);
            foreach (string word in BarredWords)
                rewritten.Should().NotContainEquivalentOf(word);
        }
        NonWorkflowChargeResults.WithoutPurchaseWording(avatarMessage).Should().Contain(NonWorkflowChargeResults.NeutralCreditsSentence);
        NonWorkflowChargeResults.WithoutPurchaseWording("nothing to change").Should().Be("nothing to change");
    }

    [Fact]
    public void Every_purchase_sentence_in_the_code_is_a_PurchaseWording_constant()
    {
        // Only PurchaseWording.cs may spell the sentences out. Every message elsewhere is built from its constants, or the bridge
        // cannot rewrite it for chatgpt and microsoft. The allow-list holds only files whose text never reaches an MCP tool result.
        string[] backOffice =
        [
            "Services/Billing/Stripe/", "Services/Billing/Paddle/", "Services/Billing/Promotions/", "Services/Billing/Reconcile/",
            "Services/Billing/BillingEventProcessor.cs", // log lines about upgrade payments
            "Services/Billing/IBillingProvider.cs", // a provider's "does not support confirming a checkout"
            "Services/Billing/SyncStorageQuota.cs", // the sync app's own message
            "Services/Telemetry/", // event and route names
            "Controllers/BillingController.cs", "Controllers/Admin/BillingAdminController.cs", // the billing pages' own REST answers
            "Controllers/MarketingConsentController.cs", // a REST-only controller: "source must be settings, checkout or acceptTerms"
            "Sam31VideoRleResponseReader.cs", // "the most any configured segmentation cap can buy"
        ];
        string src = SrcDir();
        string[] roots = ["ReelBolt.Inference.Api/Services", "ReelBolt.Inference.Api/Agents", "ReelBolt.Inference.Api/Controllers", "ReelBolt.Shared", "ReelBolt.WorkflowEngine"];
        var offenders = new List<string>();
        var used = new HashSet<string>();
        foreach (string root in roots)
            foreach (string file in System.IO.Directory.EnumerateFiles(System.IO.Path.Combine(src, root), "*.cs", System.IO.SearchOption.AllDirectories))
            {
                string rel = System.IO.Path.GetRelativePath(src, file).Replace('\\', '/');
                if (rel.EndsWith("PurchaseWording.cs", StringComparison.Ordinal) || rel.Contains("/Migrations/", StringComparison.Ordinal)
                    || rel.Contains("/obj/", StringComparison.Ordinal) || rel.Contains("/bin/", StringComparison.Ordinal))
                    continue;
                string? allowed = backOffice.FirstOrDefault(a => rel.Contains(a, StringComparison.Ordinal));
                foreach ((string line, int n) in System.IO.File.ReadLines(file).Select((l, i) => (l, i + 1)))
                {
                    if (line.TrimStart().StartsWith("//", StringComparison.Ordinal))
                        continue;
                    // Each string literal on its own. The holes of an interpolated string ({PurchaseWording.UpgradeToUseIt}) are code,
                    // not wording, so they are dropped from $"..." and $@"..." only; ordinary braces (new { message = "..." }) are kept.
                    bool matched = false;
                    foreach (Match literal in Regex.Matches(line, "(?<prefix>\\$@|@\\$|\\$|@)?\"(?<text>(?:[^\"\\\\]|\\\\.)*)\""))
                    {
                        string text = literal.Groups["prefix"].Value.Contains('$')
                            ? Regex.Replace(literal.Groups["text"].Value, @"\{[^{}]*\}", string.Empty)
                            : literal.Groups["text"].Value;
                        if (Regex.IsMatch(text, "Plan & billing|Add credits|upgrade your plan|upgrade to |or upgrade|upgrade\\.|top up|top-up|purchase|checkout|\\bbuy\\b", RegexOptions.IgnoreCase))
                            matched = true;
                    }
                    if (!matched)
                        continue;
                    if (allowed is null)
                        offenders.Add($"{rel}:{n}");
                    else
                        used.Add(allowed);
                }
            }
        offenders.Should().BeEmpty("build the message from PurchaseWording constants, not a copy of the wording");
        backOffice.Where(a => !used.Contains(a)).Should().BeEmpty("an allow-list entry that matches nothing must be dropped");
    }
}
