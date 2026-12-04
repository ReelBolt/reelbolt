using System.Text.Json;
using System.Text.Json.Nodes;

namespace ReelBolt.Shared.Billing;

/// <summary>
/// The sentences that tell a customer to pay: "upgrade your plan", "add credits". Each is a whole, fixed sentence held here
/// as a constant, and every user-facing message that carries one is built as <c>variable part + constant</c>. The MCP bridge
/// rewrites them to a neutral sentence on the directory listings whose store rules bar a purchase prompt (chatgpt: OpenAI 5.1,
/// microsoft: 1140.3.1). <see cref="Neutralize"/> replaces only exact whole-sentence matches of this finite set, in the raw
/// text and in the form the JSON encoder writes it (<c>'</c> as <c>'</c>, <c>&amp;</c> as <c>&</c>); there is no
/// prefix, pattern or "cut to the next full stop" matching, so a customer's own text is never touched. A drift test fails on
/// any copy of this wording elsewhere.
/// </summary>
public static class PurchaseWording
{
    /// <summary>What replaces a sentence that sent the customer to upgrade.</summary>
    public const string NeutralPlanSentence = "This isn't included in this workspace's plan.";

    /// <summary>What replaces a sentence that sent the customer to add credits.</summary>
    public const string NeutralCreditsSentence = "This needs more credits.";

    public const string UpgradeToUseIt = "Upgrade your plan to use it.";
    public const string UpgradeToCreateApiKeys = "Upgrade your plan to create API keys.";
    public const string UpgradeToRunOrUpload = "Upgrade to run or upload.";
    public const string UpgradeToPublish = "Upgrade your plan to publish or schedule posts.";
    public const string UpgradeToCreateOne = "Upgrade your plan to create one.";
    public const string UpgradeOrRemoveStep = "Upgrade your plan or remove that step to continue.";
    public const string ObjectDetectionUpgrade = "Upgrade to use it.";
    public const string ProviderUpgrade = "Upgrade to add one.";
    public const string WaitOrUpgrade = "Wait for one to finish or upgrade your plan.";
    public const string WaitNeutral = "Wait for one to finish.";
    public const string ExportOrUpgrade = "Export a smaller copy or upgrade.";
    public const string ExportNeutral = "Export a smaller copy.";
    public const string DeleteOrUpgradePlan = "Delete files or upgrade your plan.";
    public const string DeleteNeutral = "Delete files.";
    public const string AudioFreeStillWork = "The free targets (hum, wind, hiss, echo, basic voice) still work.";
    public const string AudioFreeThenUpgrade = "The free targets (hum, wind, hiss, echo, basic voice) still work; upgrade your plan to use the AI ones.";
    public const string VideoFreeStillWork = "The free local operations (upscale, denoise, motion blur and slow motion) still work.";
    public const string VideoFreeThenUpgrade = "The free local operations (upscale, denoise, motion blur and slow motion) still work; upgrade your plan to use the AI ones.";
    public const string AddCreditsOrLowerCost = "Add credits or lower the run's cost, then run it again.";
    public const string AddCreditsOnBillingPage = "Add credits on the Plan & billing page to keep going.";
    public const string StorageUpgradeClause = "delete files or upgrade to keep adding files.";
    public const string StorageNeutralClause = "delete files to keep adding files.";

    /// <summary>"Choose 1080p or lower, or upgrade your plan to render at 4K (2160p)." (the names are OutputResolution.DisplayName).</summary>
    public static string ResolutionUpgrade(string limitName, string choiceName) =>
        $"Choose {limitName} or lower, or upgrade your plan to render at {choiceName}.";

    /// <summary>The neutral form of <see cref="ResolutionUpgrade"/>.</summary>
    public static string ResolutionNeutral(string limitName) => $"Choose {limitName} or lower.";

    // The resolutions a run may choose are a closed list (OutputResolution.Allowed), so the sentences are a finite set too.
    private static IEnumerable<(string Known, string Neutral)> ResolutionSentences() =>
        from limit in Styles.OutputResolution.Allowed
        from choice in Styles.OutputResolution.Allowed
        where choice > limit
        select (ResolutionUpgrade(Styles.OutputResolution.DisplayName(limit), Styles.OutputResolution.DisplayName(choice)),
                ResolutionNeutral(Styles.OutputResolution.DisplayName(limit)));

    /// <summary>Every known purchase sentence and the plain sentence that replaces it. The complete, finite set.</summary>
    public static readonly IReadOnlyList<(string Known, string Neutral)> Sentences =
    [
        .. ResolutionSentences(),
        (UpgradeToUseIt, NeutralPlanSentence),
        (UpgradeToCreateApiKeys, NeutralPlanSentence),
        (UpgradeToRunOrUpload, NeutralPlanSentence),
        (UpgradeToPublish, NeutralPlanSentence),
        (UpgradeToCreateOne, NeutralPlanSentence),
        (UpgradeOrRemoveStep, NeutralPlanSentence),
        (ObjectDetectionUpgrade, NeutralPlanSentence),
        (ProviderUpgrade, NeutralPlanSentence),
        (WaitOrUpgrade, WaitNeutral),
        (ExportOrUpgrade, ExportNeutral),
        (DeleteOrUpgradePlan, DeleteNeutral),
        (AudioFreeThenUpgrade, AudioFreeStillWork),
        (VideoFreeThenUpgrade, VideoFreeStillWork),
        (AddCreditsOrLowerCost, NeutralCreditsSentence),
        (AddCreditsOnBillingPage, NeutralCreditsSentence),
        (StorageUpgradeClause, StorageNeutralClause),
    ];

    // Longest first, so a sentence that contains another is replaced whole.
    private static readonly (string Known, string Neutral)[] ByLength = [.. Sentences.OrderByDescending(s => s.Known.Length)];

    /// <summary>A sentence as the JSON encoder tools use writes it inside a string (no surrounding quotes).</summary>
    public static string JsonForm(string sentence)
    {
        string json = JsonSerializer.Serialize(sentence);
        return json[1..^1];
    }

    /// <summary>
    /// Replaces each known purchase sentence in <paramref name="text"/> (a message or a JSON tool result) by its plain
    /// sentence, matching it exactly, raw or JSON-escaped. Anything else, including a customer's own words, is unchanged.
    /// </summary>
    public static string Neutralize(string text)
    {
        if (string.IsNullOrEmpty(text))
            return text;
        foreach ((string known, string neutral) in ByLength)
        {
            text = text.Replace(known, neutral, StringComparison.Ordinal);
            string escaped = JsonForm(known);
            if (!string.Equals(escaped, known, StringComparison.Ordinal))
                text = text.Replace(escaped, JsonForm(neutral), StringComparison.Ordinal);
        }
        return text;
    }

    /// <summary>The plan-gate body's two fields that name the plan to buy.</summary>
    private static readonly string[] UnlockFields = ["unlockPlan", "unlockPlanName"];

    /// <summary>
    /// Drops <c>unlockPlan</c> and <c>unlockPlanName</c> wherever they appear in a JSON tool result (any depth, either
    /// letter case). A result that is not JSON, or has neither field, is returned exactly as it was.
    /// </summary>
    public static string WithoutPlanUnlock(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return text;
        string trimmed = text.TrimStart();
        if (trimmed.Length == 0 || (trimmed[0] != '{' && trimmed[0] != '['))
            return text;
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(text);
        }
        catch (JsonException)
        {
            return text;
        }
        return root is not null && Remove(root) ? root.ToJsonString() : text;
    }

    private static bool Remove(JsonNode node)
    {
        bool changed = false;
        switch (node)
        {
            case JsonObject obj:
                foreach (string key in obj.Select(p => p.Key).Where(k => UnlockFields.Contains(k, StringComparer.OrdinalIgnoreCase)).ToList())
                {
                    obj.Remove(key);
                    changed = true;
                }
                foreach (JsonNode? child in obj.Select(p => p.Value).ToList())
                    changed |= child is not null && Remove(child);
                break;
            case JsonArray array:
                foreach (JsonNode? child in array.ToList())
                    changed |= child is not null && Remove(child);
                break;
        }
        return changed;
    }
}
