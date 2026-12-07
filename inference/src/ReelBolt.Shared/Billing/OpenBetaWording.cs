using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using ReelBolt.Shared.Workflows.Apps;

namespace ReelBolt.Shared.Billing;

/// <summary>
/// What the product says to a person about cost while the free open beta is on. Wire ids and class strings are never
/// changed; every method here takes the switch and returns its input untouched when it is off.
/// </summary>
public static partial class OpenBetaWording
{
    /// <summary>The balance sentence a card carries when no figure is known; the builder uses this constant and the open-beta filter matches it exactly.</summary>
    public const string NotEnoughCredits = "You don't have enough credits to start this.";

    private const string InfoKind = "info";

    /// <summary>True for the builder's own balance sentences (an info row only); nothing refuses for credits in the open beta.</summary>
    public static bool IsNotEnoughCreditsRow(string kind, string text) =>
        kind == InfoKind && (text == NotEnoughCredits || ShortfallSentence().IsMatch(text));

    /// <summary>True for the builder's own fixed "costs exactly about N credits" info rows.</summary>
    public static bool IsExactCostRow(string kind, string text) => kind == InfoKind && ExactCostSentence().IsMatch(text);

    /// <summary>A figure in credits put as an estimate: "About 12 credits" reads "About 12 credit-equivalents (estimated, not charged)".</summary>
    public static string EstimateWords(string text, bool openBeta) =>
        openBeta ? CreditFigure().Replace(text, "$1 credit-equivalents (estimated, not charged)") : text;

    [GeneratedRegex(@"^You don't have enough credits to start this: it needs up to [^,]+ available and you have [^,]+, so [^,]+ more are needed\.$")]
    private static partial Regex ShortfallSentence();

    [GeneratedRegex(@"^(This part costs|These changes cost) exactly about [\d.,]+ credits\.$")]
    private static partial Regex ExactCostSentence();

    [GeneratedRegex(@"(\d[\d.,]*) credits\b")]
    private static partial Regex CreditFigure();

    /// <summary>The block appended to the assistant's system prompt while the open beta is on.</summary>
    public const string AssistantPromptBlock =
        """
        ## Free open beta

        This workspace is in the free open beta. Nothing is charged: there is no credit balance to spend, no hold on a run and
        nothing to refund. Usage is metered, and a run shows an estimated cost at list price, which is only an estimate.
        Runs use the person's own AI provider keys. When a key is missing, say so by name and tell the person to connect it
        under AI providers. Do not talk about credits, holds or being charged as if they applied.
        """;

    private static readonly (string Phrase, string Replacement)[] ToolPhrases =
    [
        ("Uses credits and a voice", AppCostClass.OpenBetaUsesKeysAndVoice),
        ("Uses credits and AI shots", AppCostClass.OpenBetaUsesKeysAndAiShots),
        ("Uses credits", AppCostClass.OpenBetaUsesKeys),
        ("No credits", AppCostClass.OpenBetaNoKeys),
        ("counts as one paid run toward", "counts as one run toward"),
        ("see the cost in credits", "see the estimated cost in credits"),
        ("spends credits", "uses your own AI provider keys at no charge"),
        ("(free, no credits, nothing generated)", "(free, uses no AI keys, nothing generated)"),
        ("(a run is charged by the workflow credit gate)", "(nothing is charged in the open beta)"),
        ("the run is charged by the workflow credit gate", "nothing is charged in the open beta"),
        ("Paid: the clip is charged by the workflow credit gate", "Uses your AI keys: nothing is charged in the open beta"),
        ("a run is charged by the workflow credit gate", "nothing is charged in the open beta"),
        ("(charged by its credit gate)", "(nothing is charged in the open beta)"),
        ("Free: no credits", "Free: uses no AI keys"),
        ("no model call, no credits", "no model call, uses no AI keys"),
        ("the credit estimate and the credit preflight (402 INSUFFICIENT_CREDITS) are", "and the estimated cost (nothing is charged in the open beta) are"),
        ("Work already done stays charged", "Work already done stays in the estimate"),
        ("only processing time is charged", "only processing time is used"),
        ("what finding the object costs (credits, or free when the same search was already done)", "what finding the object costs (an estimate, or free when the same search was already done)"),
        ("the expected credit cost", "the estimated cost (nothing is charged in the open beta)"),
        ("the usual credit range", "the usual estimated range (nothing is charged in the open beta)"),
        ("Returns the credit balance of the user's workspace: balance, credits reserved by runs in flight, credits available, the plan and when it renews, all in whole credits. With billing switched off it returns billingEnabled=false. It reports the balance a paid run will use and the numbers behind an insufficient-credits refusal.",
            "Returns the plan of the user's workspace and when it renews. In the open beta nothing is charged and there is no credit balance to spend; any figure is an estimate."),
        ("credits already used are not refunded", "usage already recorded stays in the estimate"),
        ("credits charged so far", "estimated cost so far (nothing is charged)"),
    ];

    /// <summary>The recipe cost note a marketplace recipe carries, for a cost class.</summary>
    public static string RecipeCostNote(string costClass, bool openBeta) => openBeta
        ? costClass switch
        {
            AppCostClass.NoCredits => "Running this recipe uses no AI keys.",
            AppCostClass.UsesCredits => "Running this recipe uses your AI keys.",
            AppCostClass.UsesCreditsAndVoice => "Running this recipe uses your AI keys and needs a voice.",
            AppCostClass.UsesCreditsAndAiShots => "Running this recipe uses your AI keys and generates AI shots.",
            _ => ""
        }
        : costClass switch
        {
            AppCostClass.NoCredits => "Running this recipe does not use credits.",
            AppCostClass.UsesCredits => "Running this recipe uses credits.",
            AppCostClass.UsesCreditsAndVoice => "Running this recipe uses credits and needs a voice.",
            AppCostClass.UsesCreditsAndAiShots => "Running this recipe uses credits and generates AI shots.",
            _ => ""
        };

    /// <summary>The cost line of an approval card.</summary>
    public static string ApprovalCostLine(string costClass, string tail, bool openBeta) =>
        $"Cost when run: {AppCostClass.Present(costClass, openBeta)}{(openBeta ? ", estimated and not charged" : string.Empty)}. {tail}";

    /// <summary>The hint a media-overlay save returns about running it.</summary>
    public static string OverlayRunHint(bool openBeta) =>
        "Nothing has run yet. Run it with ExecuteWorkflow using this workflowId; the compile is "
        + (openBeta ? "not charged in the open beta." : "charged by the workflow credit gate.");

    /// <summary>A tool or template description with its credit phrases put in open-beta words.</summary>
    public static string Describe(string text, bool openBeta)
    {
        if (!openBeta || string.IsNullOrEmpty(text))
            return text;
        string result = text;
        foreach ((string phrase, string replacement) in ToolPhrases)
            result = result.Replace(phrase, replacement, StringComparison.Ordinal);
        return result;
    }

    /// <summary>The system prompt suffix: the session context, with the open-beta block ahead of it while the switch is on.</summary>
    public static string? PromptSuffix(IConfiguration configuration, string? sessionContext)
    {
        if (!OpenBetaOptions.IsEnabled(configuration))
            return sessionContext;
        return string.IsNullOrWhiteSpace(sessionContext) ? AssistantPromptBlock : AssistantPromptBlock + "\n\n" + sessionContext;
    }
}
