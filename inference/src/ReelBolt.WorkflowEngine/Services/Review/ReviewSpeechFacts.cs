using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;

namespace ReelBolt.WorkflowEngine.Services.Review;

/// <summary>
/// The compile's <c>speech</c> node ("does the edit preserve what was said", S48) as a deterministic score
/// ceiling and a <c>[SPEECH]</c> review-input block. An incomplete sentence, an unpermitted reorder or a
/// joined fragment pair caps the score at the review loop's configured FailScoreCap (<see cref="DefaultCap"/>), so the
/// reviewer cannot lift a film that changes what the speaker said. The dropped share is reported only.
/// A missing or malformed node reads as "not measured". Pure.
/// </summary>
public static class ReviewSpeechFacts
{
    /// <summary>The ceiling when the step configures none: the default FailScoreCap.</summary>
    public const int DefaultCap = 6;
    public const string CapReason = "the edit changes what was said (incomplete, reordered or joined sentences)";

    public sealed record Facts(int Incomplete, int Reordered, bool ReorderPermitted, int Joined, double? DroppedShare, int Total, bool PunctuationReliable = true, string? Skipped = null)
    {
        public bool Fails => Incomplete > 0 || (Reordered > 0 && !ReorderPermitted) || Joined > 0;
    }

    public static Facts? Read(string? compileOutput)
    {
        if (string.IsNullOrWhiteSpace(compileOutput))
            return null;
        JsonObject? root;
        try
        {
            root = JsonNode.Parse(RobustJsonExtractor.ExtractJsonObject(compileOutput) ?? compileOutput) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }

        if (root?["speech"] is not JsonObject n)
            return null;
        return new Facts(
            Int(n["incompleteSentenceCount"]) ?? 0,
            Int(n["reorderedCount"]) ?? 0,
            n["reorderPermitted"] is JsonValue p && p.TryGetValue(out bool b) && b,
            Int(n["joinedFragmentCount"]) ?? 0,
            n["droppedMeaningShare"] is JsonValue d && d.TryGetValue(out double share) ? share : null,
            Int(n["totalSentences"]) ?? 0,
            !(n["punctuationReliable"] is JsonValue r && r.TryGetValue(out bool ok) && !ok),
            n["skipped"] is JsonValue sk && sk.TryGetValue(out string? why) ? why : null);
    }

    public static int ApplyCap(int score, string? compileOutput, int cap = DefaultCap)
        => Read(compileOutput) is { Fails: true } ? Math.Min(score, cap) : score;

    /// <summary>The block, or null when nothing was measured.</summary>
    public static string? Block(string? compileOutput, int cap = DefaultCap)
    {
        if (Read(compileOutput) is not { } f)
            return null;
        if (f.Skipped is not null)
            return "[SPEECH] speech check skipped: the check could not run on this transcript; no speech cap applied.\n[END SPEECH]";
        if (f.Total == 0)
        {
            // Said out loud, so a missing check never looks like a clean one.
            return f.PunctuationReliable
                ? null
                : "[SPEECH] speech check skipped: the transcript's punctuation is too sparse to find sentence ends; no speech cap applied.\n[END SPEECH]";
        }

        string share = f.DroppedShare is { } s ? (s * 100).ToString("0.#", CultureInfo.InvariantCulture) : "?";
        return "[SPEECH] (measured by the platform against the source transcript)\n"
            + $"Measured: incompleteSentences {f.Incomplete}, reordered {f.Reordered}{(f.ReorderPermitted ? " (permitted)" : string.Empty)}, joinedFragments {f.Joined}, droppedMeaningSharePct {share}.\n"
            + (f.PunctuationReliable ? string.Empty : "Speech check skipped for the sources whose punctuation is too sparse; only the others were judged.\n")
            + (f.Fails ? $"The edit changes what was said; the score is capped at {cap}.\n" : string.Empty)
            + "[END SPEECH]";
    }

    private static int? Int(JsonNode? n) => n is JsonValue v && v.TryGetValue(out double d) ? (int)d : null;
}
