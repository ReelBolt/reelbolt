using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using AwesomeAssertions;
using ReelBolt.Shared.Billing;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Styles;
using ReelBolt.Shared.Tenancy;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>
/// The purchase sentences are a finite set of exact constants. Neutralize replaces only those, raw or JSON-escaped, and leaves
/// every customer's own words alone; the plan-gate body loses the fields that name the plan to buy.
/// </summary>
public class PlanGateWordingTests
{
    /// <summary>A plan with every feature switched off and the smallest limits, so every gate has something to refuse.</summary>
    private static readonly OrganizationEntitlementSet Locked = BuildLocked();

    private static OrganizationEntitlementSet BuildLocked()
    {
        object set = new OrganizationEntitlementSet { Tier = "trial", MaxConcurrentExecutions = 1, MaxOutputHeight = 720, StorageGb = 1 };
        foreach (System.Reflection.PropertyInfo p in typeof(OrganizationEntitlementSet).GetProperties()
                     .Where(p => p.PropertyType == typeof(bool) && p.CanWrite && p.Name != nameof(OrganizationEntitlementSet.Watermark)))
            p.SetValue(set, false);
        return (OrganizationEntitlementSet)set;
    }

    private static readonly string[] Leftovers = ["upgrade", "add credits", "plan & billing", "plan \\u0026 billing", "top up", "checkout", "purchase"];

    private static List<(string Name, PlanGateViolation? Violation)> Gates() =>
    [
        ("step", PlanGate.CheckStep(StepType.VideoGenerate, Locked)),
        ("resolution", PlanGate.CheckResolution(2160, Locked)),
        ("segmentation", PlanGate.CheckSegmentation(Locked)),
        ("api access", PlanGate.CheckApiAccess(Locked)),
        ("api write", PlanGate.CheckApiWrite(Locked)),
        ("audio cleanup", PlanGate.CheckAudioCleanup(Locked)),
        ("video enhance", PlanGate.CheckVideoEnhance(Locked)),
        ("social", PlanGate.CheckSocialPublishing(Locked)),
        ("avatars", PlanGate.CheckAvatars(Locked)),
        ("avatar objects", PlanGate.CheckAvatarObjects(Locked)),
        ("concurrency", PlanGate.CheckConcurrency(5, Locked)),
        ("storage quota", PlanGate.CheckStorage(2L * 1024 * 1024 * 1024, 100, Locked)),
        ("storage file size", PlanGate.CheckStorage(0, 3L * 1024 * 1024 * 1024, Locked)),
    ];

    [Fact]
    public void Every_known_sentence_is_replaced_exactly_raw_and_json_encoded_with_nothing_left_over()
    {
        PurchaseWording.Sentences.Count.Should().BeGreaterThanOrEqualTo(18);
        PurchaseWording.Sentences.Select(s => s.Known).Should().OnlyHaveUniqueItems();
        foreach ((string known, string neutral) in PurchaseWording.Sentences)
        {
            PurchaseWording.Neutralize($"Before. {known} After.").Should().Be($"Before. {neutral} After.", known);
            PurchaseWording.Neutralize(known).Should().Be(neutral);

            string json = JsonSerializer.Serialize(new { message = $"Before. {known}", other = "x." });
            string rewritten = PurchaseWording.Neutralize(json);
            JsonElement parsed = JsonSerializer.Deserialize<JsonElement>(rewritten);
            parsed.GetProperty("message").GetString().Should().Be($"Before. {neutral}", $"JSON form of: {known}");
            parsed.GetProperty("other").GetString().Should().Be("x.");
            foreach (string word in Leftovers)
                rewritten.Should().NotContainEquivalentOf(word, known);
        }
    }

    [Fact]
    public void A_customers_own_words_are_never_touched()
    {
        string[] userText =
        [
            "Repair or upgrade the kitchen.",
            "Upgrade to Pro tier shirts",
            "I would like to upgrade to use it, please.",
            "Add credits or lower the run",
            "Wait for one to finish or upgrade",
            "Export a smaller copy or upgrade the camera.",
            "delete files or upgrade to keep adding",
            "Delete files or upgrade your phone.",
        ];
        foreach (string text in userText)
        {
            PurchaseWording.Neutralize(text).Should().Be(text);
            string json = JsonSerializer.Serialize(new { projectName = text });
            PurchaseWording.Neutralize(json).Should().Be(json);
        }
    }

    [Fact]
    public void Every_plan_gate_message_is_neutralised_to_clean_text_raw_and_json_encoded()
    {
        List<(string Name, PlanGateViolation? Violation)> gates = Gates();
        gates.Where(g => g.Violation is null).Select(g => g.Name).Should().BeEmpty("the locked plan trips every gate");
        foreach ((string name, PlanGateViolation? violation) in gates)
        {
            string message = violation!.Message;
            message.Should().ContainEquivalentOf("upgrade", name);
            string raw = PurchaseWording.Neutralize(message);
            foreach (string word in Leftovers)
                raw.Should().NotContainEquivalentOf(word, name);

            string json = JsonSerializer.Serialize(new { error = message, planGate = new { message } });
            JsonElement parsed = JsonSerializer.Deserialize<JsonElement>(PurchaseWording.Neutralize(json));
            parsed.GetProperty("error").GetString().Should().Be(raw, name);
            parsed.GetProperty("planGate").GetProperty("message").GetString().Should().Be(raw, name);
        }
    }

    [Fact]
    public void Every_resolution_message_is_neutralised_for_every_cap_and_choice()
    {
        foreach (int limit in OutputResolution.Allowed)
            foreach (int choice in OutputResolution.Allowed.Where(c => c > limit))
            {
                string message = PlanGate.CheckResolution(choice, Locked with { MaxOutputHeight = limit })!.Message;
                PurchaseWording.Neutralize(message).Should().Be(
                    $"Your plan renders up to {OutputResolution.DisplayName(limit)}. Choose {OutputResolution.DisplayName(limit)} or lower.");
            }
    }

    [Fact]
    public void The_messages_are_byte_for_byte_unchanged_for_everyone_else()
    {
        Dictionary<string, string> m = Gates().ToDictionary(g => g.Name, g => g.Violation!.Message);
        m["step"].Should().StartWith("The trial plan does not include ").And.EndWith(" steps). Upgrade your plan to use it.");
        m["resolution"].Should().Be("Your plan renders up to 720p. Choose 720p or lower, or upgrade your plan to render at 4K (2160p).");
        m["segmentation"].Should().Be("The trial plan does not include text-prompted object segmentation (an object followed through the video, so an effect can be applied to just that part of the picture). Upgrade your plan to use it.");
        m["api access"].Should().Be("The trial plan does not include API access. Upgrade your plan to create API keys.");
        m["api write"].Should().Be("Your Trial plan can read through the API but not run apps or upload files. Upgrade to run or upload.");
        m["audio cleanup"].Should().Be("The trial plan does not include AI audio cleanup (voice isolation and music removal). The free targets (hum, wind, hiss, echo, basic voice) still work; upgrade your plan to use the AI ones.");
        m["video enhance"].Should().Be("The trial plan does not include AI video enhancement (upscaling and smooth slow motion). The free local operations (upscale, denoise, motion blur and slow motion) still work; upgrade your plan to use the AI ones.");
        m["social"].Should().Be("The trial plan does not include publishing to social platforms. Upgrade your plan to publish or schedule posts.");
        m["avatars"].Should().Be("The trial plan does not include avatars. Upgrade your plan to create one.");
        m["avatar objects"].Should().Be("The trial plan does not include object avatars. Upgrade your plan to create one.");
        m["concurrency"].Should().Be("The trial plan allows 1 execution(s) at once and 5 are running. Wait for one to finish or upgrade your plan.");
        m["storage quota"].Should().StartWith("This upload would exceed the trial plan's 1 GB storage quota. ").And.EndWith("Delete files or upgrade your plan.");
        m["storage file size"].Should().StartWith("This file is ").And.EndWith(" plan stores up to 1 GB. Export a smaller copy or upgrade.");
    }

    [Fact]
    public void The_plan_to_buy_is_dropped_from_a_json_result_and_other_results_are_left_alone()
    {
        string body = JsonSerializer.Serialize(new
        {
            error = "x",
            planGate = new { code = "PLAN_NOT_ENTITLED", unlockPlan = "pro", unlockPlanName = "Pro", plan = "trial" },
            items = new[] { new { unlockPlanName = "Scale", name = "kept" } },
            UnlockPlan = "pascal",
        });
        string stripped = PurchaseWording.WithoutPlanUnlock(body);
        JsonElement parsed = JsonSerializer.Deserialize<JsonElement>(stripped);
        stripped.Should().NotContainEquivalentOf("unlockPlan");
        parsed.GetProperty("planGate").GetProperty("plan").GetString().Should().Be("trial");
        parsed.GetProperty("planGate").GetProperty("code").GetString().Should().Be("PLAN_NOT_ENTITLED");
        parsed.GetProperty("items")[0].GetProperty("name").GetString().Should().Be("kept");

        // No such field, not JSON, or malformed JSON: returned exactly as it was.
        foreach (string same in new[] { "{ \"a\" : 1 }", "plain text unlockPlan", "{ not json", "[1, 2]", "", "{\"note\":\"unlockPlan\"}" })
            PurchaseWording.WithoutPlanUnlock(same).Should().Be(same);

        // The real plan-gate body.
        PlanGateViolation violation = PlanGate.CheckAvatars(Locked)! with { UnlockPlan = "pro", UnlockPlanName = "Pro" };
        string real = JsonSerializer.Serialize(new { error = violation.Message, planGate = violation.ToBody() });
        real.Should().Contain("unlockPlanName");
        PurchaseWording.WithoutPlanUnlock(real).Should().NotContain("unlockPlan");
    }
}
