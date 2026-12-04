using System.Text.Json;
using System.Text.Json.Serialization;

namespace ReelBolt.Shared.Workflows.Team;

/// <summary>
/// JSON configuration for a <c>StepType.Team</c> step (docs/design/shared-project-engine.md "Team shape one: a group of nodes").
/// Members are named by <c>StepOrder</c>, as a review loop names its target: the roster is fixed by the template and the lead may
/// only reorder or skip inside it, never add. The bounds are the layer-4 done rule: turns in the session, turns per member, asks (and asks per turn), previews and the session credit ceiling. Reaching any of them ends the session at its best revision; every one has a hard ceiling here so a
/// stored config can never ask for an unbounded session.
/// </summary>
public sealed record TeamStepConfig
{
    public const int HardMaxMembers = 8;
    public const int HardMaxTurns = 40;
    public const int HardMaxTurnsPerMember = 8;
    public const int HardMaxAsks = 12;
    public const int HardMaxAsksPerTurn = 3;
    public const int HardMaxPreviews = 8;
    public const int DefaultMinScore = 80;
    public const int HardMaxExtensionTurns = 12;
    public const int HardMaxCustomerQuestions = 5;

    public const string WorkflowShape = "workflow";

    /// <summary>
    /// Team shape two (design "the whole workflow is the team"): <c>"workflow"</c> makes every agent node a member (the roster is
    /// derived from the graph, filtered by Conditionals on input.*) and every deterministic or paid node a station. Absent or any
    /// other word is shape one, byte-identical to today. Append-only.
    /// </summary>
    [JsonPropertyName("shape")]
    public string? Shape { get; init; }

    /// <summary>Shape two only: the use count of a station by its StepOrder; a station not named here has one use (like a step today). 0 switches it off.</summary>
    [JsonPropertyName("stationUses")]
    public Dictionary<int, int>? StationUses { get; init; }

    public bool IsWorkflow => string.Equals(Shape, WorkflowShape, StringComparison.OrdinalIgnoreCase);

    public const int HardMaxStationUses = 5;

    /// <summary>StepOrder of each member (the crafts that write their own lanes), in the template's default turn order.</summary>
    [JsonPropertyName("memberStepOrders")]
    public List<int> MemberStepOrders { get; init; } = [];

    /// <summary>StepOrder of the lead (a director); null means the first member leads.</summary>
    [JsonPropertyName("leadStepOrder")]
    public int? LeadStepOrder { get; init; }

    /// <summary>StepOrder of the reviewer (notes only); null means no scored review, so layer 2 is skipped.</summary>
    [JsonPropertyName("reviewerStepOrder")]
    public int? ReviewerStepOrder { get; init; }

    /// <summary>StepOrders of the advisers: they speak only when asked and write nothing.</summary>
    [JsonPropertyName("adviserStepOrders")]
    public List<int> AdviserStepOrders { get; init; } = [];

    /// <summary>The reviewer's score the film must reach (layer 2).</summary>
    [JsonPropertyName("minScore")]
    public int MinScore { get; init; } = DefaultMinScore;

    /// <summary>Layer 4: turns in the whole session, the lead's included.</summary>
    [JsonPropertyName("maxTurns")]
    public int MaxTurns { get; init; } = 12;

    [JsonPropertyName("maxTurnsPerMember")]
    public int MaxTurnsPerMember { get; init; } = 3;

    [JsonPropertyName("maxAsks")]
    public int MaxAsks { get; init; } = 4;

    [JsonPropertyName("maxAsksPerTurn")]
    public int MaxAsksPerTurn { get; init; } = 1;

    [JsonPropertyName("maxPreviews")]
    public int MaxPreviews { get; init; } = 3;

    /// <summary>How many more turns one accepted extension buys (and prices: that many of the dearest turn).</summary>
    [JsonPropertyName("extensionTurns")]
    public int ExtensionTurns { get; init; } = 4;

    /// <summary>How many questions the lead may put to the customer in a run.</summary>
    [JsonPropertyName("maxCustomerQuestions")]
    public int MaxCustomerQuestions { get; init; } = 2;

    /// <summary>The session's credit ceiling in millicredits; 0 means unset, which the save validator refuses.</summary>
    [JsonPropertyName("sessionCeilingMillis")]
    public long SessionCeilingMillis { get; init; }

    /// <summary>
    /// The only step type a seat (member, adviser, reviewer) may be: an agent step, which spends model tokens and nothing else. A paid
    /// generation, voice, render or control step keeps its own step, cap and consent and is never a seat.
    /// </summary>
    public static bool IsSeatType(ReelBolt.Shared.Data.Models.StepType type) => type == ReelBolt.Shared.Data.Models.StepType.Agent;

    public static TeamStepConfig? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;
        try
        {
            return JsonSerializer.Deserialize<TeamStepConfig>(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The lead's StepOrder: the named one, else the first member.</summary>
    public int? EffectiveLead => LeadStepOrder ?? (MemberStepOrders.Count > 0 ? MemberStepOrders[0] : null);

    /// <summary>Every problem with this config, as short sentences (empty when it is valid).</summary>
    public IReadOnlyList<string> Validate()
    {
        List<string> errors = [];
        if (IsWorkflow)
        {
            // The roster is the graph's agent nodes: nothing is named here but the bounds, the station uses and the ceiling.
            if (MemberStepOrders.Count + AdviserStepOrders.Count > 0 || LeadStepOrder is not null || ReviewerStepOrder is not null)
                errors.Add("A whole-workflow team takes its roster from the workflow; it names no members.");
            if (StationUses?.Any(u => u.Key < 0 || u.Value is < 0 or > HardMaxStationUses) == true)
                errors.Add($"A station has between 0 and {HardMaxStationUses} uses.");
            ValidateBounds(errors);
            return errors;
        }

        if (StationUses is { Count: > 0 })
            errors.Add("Station uses belong to a whole-workflow team.");
        if (MemberStepOrders.Count == 0)
            errors.Add("A team needs at least one member.");
        if (MemberStepOrders.Count > HardMaxMembers)
            errors.Add($"A team has at most {HardMaxMembers} members.");
        List<int> all = [.. MemberStepOrders, .. AdviserStepOrders];
        if (ReviewerStepOrder is { } r)
            all.Add(r);
        if (all.Any(o => o < 0) || all.Count != all.Distinct().Count())
            errors.Add("Each member, adviser and the reviewer must be a different step.");
        if (LeadStepOrder is { } l && !MemberStepOrders.Contains(l))
            errors.Add("The lead must be one of the members.");
        ValidateBounds(errors);
        return errors;
    }

    private void ValidateBounds(List<string> errors)
    {
        if (MinScore is < 1 or > 100)
            errors.Add("MinScore must be between 1 and 100.");
        if (MaxTurns is < 1 or > HardMaxTurns)
            errors.Add($"MaxTurns must be between 1 and {HardMaxTurns}.");
        if (MaxTurnsPerMember is < 1 or > HardMaxTurnsPerMember)
            errors.Add($"MaxTurnsPerMember must be between 1 and {HardMaxTurnsPerMember}.");
        if (MaxAsks is < 0 or > HardMaxAsks || MaxAsksPerTurn is < 0 or > HardMaxAsksPerTurn)
            errors.Add("The ask bounds are out of range.");
        if (MaxPreviews is < 0 or > HardMaxPreviews)
            errors.Add($"MaxPreviews must be between 0 and {HardMaxPreviews}.");
        if (ExtensionTurns is < 0 or > HardMaxExtensionTurns)
            errors.Add($"ExtensionTurns must be between 0 and {HardMaxExtensionTurns}.");
        if (MaxCustomerQuestions is < 0 or > HardMaxCustomerQuestions)
            errors.Add($"MaxCustomerQuestions must be between 0 and {HardMaxCustomerQuestions}.");
        if (SessionCeilingMillis <= 0)
            errors.Add("The session credit ceiling must be set.");
    }
}
