using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ReelBolt.Shared.Workflows.VideoEvents;

namespace ReelBolt.Shared.Workflows.StepOutputs;

/// <summary>One selected prior step as the receipts input sees it.</summary>
/// <param name="StepOrder">The step's order.</param>
/// <param name="Label">The step's label.</param>
/// <param name="AgentType">The agent type word of the step.</param>
/// <param name="Output">The step's stored output.</param>
public sealed record StepOutputReceiptSource(int StepOrder, string Label, string AgentType, string Output);

/// <summary>
/// The input of a step in <c>AgentInputContextMode.SelectedPriorStepsReceipts</c>: for each selected prior step, what its output
/// holds and how much, with none of the content: {stepOrder, label, agent, size, and for each top-level member its name, kind word
/// and count (array length or object member count)}. The step reads what it needs with the <c>ReadAnalysisSection</c> tool.
/// Member names that are not plain words are not listed (they could not be read by path either), only counted.
/// </summary>
public static partial class StepOutputReceipts
{
    /// <summary>At most this many members are listed per step.</summary>
    public const int MaxMembers = 60;

    /// <summary>The first line of the input, so a test and a log can find it.</summary>
    public const string Marker = "[STEP OUTPUT RECEIPTS]";

    /// <summary>A path segment or member name that can be read: letters, digits, underscore and hyphen.</summary>
    [GeneratedRegex("^[A-Za-z0-9_-]{1,64}\\z")]
    public static partial Regex SafeName();

    /// <summary>The receipts text for <paramref name="sources"/>, in the order given.</summary>
    public static string Build(IEnumerable<StepOutputReceiptSource> sources)
    {
        JsonArray steps = [];
        foreach (StepOutputReceiptSource source in sources)
            steps.Add(ReceiptOf(source));
        return Marker + "\n" + steps.ToJsonString() + "\n[END STEP OUTPUT RECEIPTS]";
    }

    /// <summary>A size word for an output of <paramref name="tokens"/> estimated tokens.</summary>
    public static string SizeWord(int tokens) => tokens switch
    {
        < 500 => "tiny",
        < 2_000 => "small",
        < 8_000 => "medium",
        _ => "large"
    };

    /// <summary>The kind word of a JSON node.</summary>
    public static string KindWord(JsonNode? node) => node switch
    {
        null => "null",
        JsonArray => "array",
        JsonObject => "object",
        JsonValue v when v.TryGetValue(out string? _) => "text",
        JsonValue v when v.TryGetValue(out bool _) => "bool",
        _ => "number"
    };

    private static JsonObject ReceiptOf(StepOutputReceiptSource source)
    {
        JsonObject receipt = new()
        {
            ["stepOrder"] = source.StepOrder,
            ["label"] = source.Label,
            ["agent"] = source.AgentType,
            ["size"] = SizeWord(VideoEventWords.EstimateTokens(source.Output))
        };
        JsonNode? parsed = StepOutputJson.TryParse(source.Output);
        receipt["kind"] = parsed is null ? "text" : KindWord(parsed);
        switch (parsed)
        {
            case JsonObject obj:
                {
                    JsonArray members = [];
                    int other = 0;
                    foreach (KeyValuePair<string, JsonNode?> member in obj)
                    {
                        if (!SafeName().IsMatch(member.Key) || members.Count >= MaxMembers)
                        {
                            other++;
                            continue;
                        }

                        JsonObject m = new() { ["name"] = member.Key, ["kind"] = KindWord(member.Value) };
                        if (member.Value is JsonArray a)
                            m["count"] = a.Count;
                        else if (member.Value is JsonObject o)
                            m["count"] = o.Count;
                        members.Add(m);
                    }

                    receipt["members"] = members;
                    if (other > 0)
                        receipt["otherMembers"] = other;
                    break;
                }
            case JsonArray arr:
                receipt["count"] = arr.Count;
                break;
            default:
                receipt["chars"] = source.Output.Length.ToString(CultureInfo.InvariantCulture);
                break;
        }

        return receipt;
    }
}
