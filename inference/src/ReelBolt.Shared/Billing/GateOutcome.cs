namespace ReelBolt.Shared.Billing;

/// <summary>The three answers a spend gate may give. There is no fourth, and none of them is inferred.</summary>
public enum GateVerdict
{
    Allowed,
    Denied,
    Unavailable
}

/// <summary>
/// The closed result of a spend gate: <see cref="GateVerdict.Allowed"/>, <see cref="GateVerdict.Denied"/>
/// with a named reason, or <see cref="GateVerdict.Unavailable"/> when the gate could not answer at all.
/// A gate that is missing, throws or cannot read its inputs answers <see cref="GateVerdict.Unavailable"/>
/// and never allows. There is no implicit conversion from a bool and no default that allows: the only
/// way to read it is <see cref="Match{T}"/>, whose three arms are exhaustive.
/// </summary>
public sealed record GateOutcome
{
    private GateOutcome(GateVerdict verdict, string? code, string? reason)
    {
        Verdict = verdict;
        Code = code;
        Reason = reason;
    }

    public GateVerdict Verdict { get; }

    /// <summary>The stable code a refusal carries; null when allowed.</summary>
    public string? Code { get; }

    /// <summary>Why the gate refused, in words a caller can show; null when allowed.</summary>
    public string? Reason { get; }

    public bool IsAllowed => Verdict == GateVerdict.Allowed;

    public bool IsRefused => Verdict != GateVerdict.Allowed;

    /// <summary>The one "nothing blocks this call" answer.</summary>
    public static GateOutcome Allow { get; } = new(GateVerdict.Allowed, null, null);

    public static GateOutcome Denied(string code, string reason) => new(GateVerdict.Denied, code, reason);

    /// <summary>
    /// The answer of a gate that could not be evaluated: a dependency that is absent or threw.
    /// </summary>
    public static GateOutcome Unavailable(string dependency, string? code = null, string? reason = null) =>
        new(
            GateVerdict.Unavailable,
            code ?? GateUnavailableCode,
            reason ?? $"The {dependency} gate is unavailable, so the call was refused. Nothing ran.");

    /// <summary>The stable code every unavailable gate answers with (the same one the credit gate uses).</summary>
    public const string GateUnavailableCode = "GATE_UNAVAILABLE";

    /// <summary>Reads the outcome, with one arm per verdict. There is no default arm that allows.</summary>
    public T Match<T>(
        Func<T> allowed,
        Func<string, string, T> denied,
        Func<string, string, T> unavailable) =>
        Verdict switch
        {
            GateVerdict.Allowed => allowed(),
            GateVerdict.Denied => denied(Code!, Reason!),
            GateVerdict.Unavailable => unavailable(Code!, Reason!),
            _ => throw new InvalidOperationException($"Unknown gate verdict {Verdict}.")
        };
}
