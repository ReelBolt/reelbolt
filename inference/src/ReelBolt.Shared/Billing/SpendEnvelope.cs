namespace ReelBolt.Shared.Billing;

/// <summary>
/// What one spend action costs at its worst case. A price is either known (<see cref="PricedKnown"/>) or unknown
/// (<see cref="Unpriced"/>); there is no implicit conversion to a number, so an unknown cost can never read as free.
/// The only legitimate zero is <see cref="PricedMillis.ByoZeroFor"/>, a bring-your-own provider the workspace already pays for.
/// </summary>
public abstract record PricedMillis
{
    /// <summary>A positive price in credit millis.</summary>
    public static PricedKnown Of(long millis) =>
        millis > 0 ? new PricedKnown(millis) : throw new ArgumentOutOfRangeException(nameof(millis), millis, "A known price is positive; use ByoZeroFor for a free provider.");

    /// <summary>The one explicit zero: a bring-your-own provider bound to the organization that pays for it.</summary>
    public static PricedKnown ByoZeroFor(Guid organizationId) =>
        organizationId == Guid.Empty
            ? throw new ArgumentOutOfRangeException(nameof(organizationId), "A bring-your-own zero belongs to an organization.")
            : new PricedKnown(0, byo: true, byoOrganizationId: organizationId);

    /// <summary>An unknown price, with the reason a refusal names.</summary>
    public static Unpriced Unknown(string reason) => new(reason);

    /// <summary>True for a price that can size a hold; false for <see cref="Unpriced"/>.</summary>
    public bool IsPriced => this is PricedKnown;

    /// <summary>The price in credit millis; throws for an unknown price rather than treating it as free.</summary>
    public long RequireMillis => this is PricedKnown known
        ? known.Millis
        : throw new InvalidOperationException($"The cost is unpriced: {((Unpriced)this).Reason}");

    /// <summary>True for the explicit bring-your-own zero, the only zero a priced value may carry.</summary>
    public bool IsByoZero => this is PricedKnown { Byo: true };
}

/// <summary>A cost the envelope may reserve and spend against: positive, or the explicit bring-your-own zero.</summary>
public sealed record PricedKnown : PricedMillis
{
    /// <summary>A positive price, or the explicit zero when <paramref name="byo"/> is set.</summary>
    public PricedKnown(long millis, bool byo = false, Guid? byoOrganizationId = null)
    {
        if (millis < 0)
            throw new ArgumentOutOfRangeException(nameof(millis), millis, "A price is not negative.");
        if (millis == 0 && !byo)
            throw new ArgumentOutOfRangeException(nameof(millis), millis, "Zero is only legal as the explicit bring-your-own price.");
        if (byo && millis != 0)
            throw new ArgumentOutOfRangeException(nameof(byo), "A bring-your-own price is zero.");
        if (!byo && byoOrganizationId is not null)
            throw new ArgumentOutOfRangeException(nameof(byoOrganizationId), "Only a bring-your-own price names an organization.");
        Millis = millis;
        Byo = byo;
        ByoOrganizationId = byoOrganizationId;
    }

    /// <summary>The price in credit millis.</summary>
    public long Millis { get; }

    /// <summary>True when this zero is a bring-your-own provider rather than a missing price.</summary>
    public bool Byo { get; }

    /// <summary>The organization that pays for the bring-your-own provider; null for a platform price.</summary>
    public Guid? ByoOrganizationId { get; }
}

/// <summary>A cost nobody priced. A platform-billed action with an unknown cost is refused, never run free.</summary>
public sealed record Unpriced(string Reason) : PricedMillis;

/// <summary>The spend actions an envelope bounds.</summary>
public enum SpendActionKind
{
    /// <summary>One model round in a tool loop.</summary>
    Round,

    /// <summary>One specialist or adviser ask.</summary>
    Ask,

    /// <summary>One paid station run.</summary>
    Station,

    /// <summary>One steering extension.</summary>
    Extension
}

/// <summary>Stable refusal codes for a plan the envelope will not build.</summary>
public static class SpendEnvelopeRefusal
{
    /// <summary>A required worst case is unknown; the action must be refused before any model call.</summary>
    public const string Unpriced = "SPEND_UNPRICED";

    /// <summary>The plan contradicts itself (a cap without a worst case, no rounds, a negative cap).</summary>
    public const string InvalidPlan = "SPEND_INVALID_PLAN";

    /// <summary>A bring-your-own zero belongs to another organization, or to none.</summary>
    public const string CrossOrg = "SPEND_CROSS_ORG";
}

/// <summary>A refusal with the reason a caller can log or show.</summary>
public sealed record SpendRefusal(string Code, string Reason);

/// <summary>
/// The numbers one envelope is planned from. The hold is the sum of every action's worst case times its cap, so the
/// loop bound and the reservation are the same numbers by construction: a plan that holds for four rounds cannot loop
/// for eight.
/// </summary>
/// <param name="RoundWorst">The worst case of one model round, or <see cref="Unpriced"/> when nobody priced it.</param>
/// <param name="MaxRounds">How many rounds the loop may run; the envelope is the only source of this bound.</param>
/// <param name="AskWorst">The worst case of one ask (null when the host has no asks).</param>
/// <param name="MaxAsksPerTurn">Asks allowed in one turn.</param>
/// <param name="MaxAsks">Asks allowed over the whole session.</param>
/// <param name="StationWorst">The worst case of one paid station run (null when the host has no stations).</param>
/// <param name="MaxStations">Station runs allowed over the whole session.</param>
/// <param name="ExtensionWorst">The quote of one steering extension (null when the host cannot extend).</param>
/// <param name="MaxExtensions">Extensions allowed over the whole session.</param>
/// <param name="Estimate">The estimate a zero-usage platform call settles to; defaults to <paramref name="RoundWorst"/>.</param>
/// <param name="MinimumHoldMillis">A floor under the computed hold, for a host with a configured minimum.</param>
/// <param name="OrganizationId">The organization the caller spends for; a bring-your-own zero must name the same one.</param>
public sealed record SpendEnvelopePlan(
    PricedMillis RoundWorst,
    int MaxRounds,
    PricedMillis? AskWorst = null,
    int MaxAsksPerTurn = 0,
    int MaxAsks = 0,
    PricedMillis? StationWorst = null,
    int MaxStations = 0,
    PricedMillis? ExtensionWorst = null,
    int MaxExtensions = 0,
    PricedMillis? Estimate = null,
    long MinimumHoldMillis = 0,
    Guid? OrganizationId = null);

/// <summary>
/// The single planner every spend path builds once and then asks. It carries the loop bounds, the session hold and the
/// in-loop budget check, so a host cannot hold from one factor and loop to another. An unknown worst case refuses
/// (<see cref="SpendEnvelopeRefusal.Unpriced"/>); a bring-your-own provider is <see cref="PricedMillis.ByoZeroFor"/> and
/// holds nothing; a platform call that reports zero usage settles to the estimate.
/// </summary>
public sealed class SpendEnvelope
{
    private readonly object _gate = new();
    private long _rounds;
    private long _asks;
    private long _asksThisTurn;
    private long _stations;
    private long _extensions;

    private SpendEnvelope(SpendEnvelopePlan plan, long holdMillis, long estimatedMillis)
    {
        Plan = plan;
        HoldMillis = holdMillis;
        EstimatedMillis = estimatedMillis;
    }

    /// <summary>The plan the envelope was built from.</summary>
    public SpendEnvelopePlan Plan { get; }

    /// <summary>The one reservation: every action's worst case times its cap, never below the plan's minimum.</summary>
    public long HoldMillis { get; }

    /// <summary>The estimate a platform call reporting zero usage settles to.</summary>
    public long EstimatedMillis { get; }

    /// <summary>The loop bound, read from here rather than a config beside the hold.</summary>
    public int MaxRounds => Plan.MaxRounds;

    /// <summary>The total ask cap.</summary>
    public int MaxAsks => Plan.MaxAsks;

    /// <summary>The per-turn ask cap.</summary>
    public int MaxAsksPerTurn => Plan.MaxAsksPerTurn;

    /// <summary>The station cap.</summary>
    public int MaxStations => Plan.MaxStations;

    /// <summary>The extension cap.</summary>
    public int MaxExtensions => Plan.MaxExtensions;

    /// <summary>
    /// Builds the envelope, or refuses when a cap that can spend has no price or the plan is contradictory.
    /// </summary>
    public static SpendRefusal? TryPlan(SpendEnvelopePlan plan, out SpendEnvelope? envelope)
    {
        envelope = null;
        if (plan.MaxRounds < 1)
            return new SpendRefusal(SpendEnvelopeRefusal.InvalidPlan, "A session needs at least one round.");
        if (plan.MinimumHoldMillis < 0 || plan.MaxAsksPerTurn < 0 || plan.MaxAsks < 0 || plan.MaxStations < 0 || plan.MaxExtensions < 0)
            return new SpendRefusal(SpendEnvelopeRefusal.InvalidPlan, "Caps and the minimum hold are not negative.");
        if (plan.MaxAsksPerTurn > plan.MaxAsks)
            return new SpendRefusal(SpendEnvelopeRefusal.InvalidPlan, "The per-turn ask cap cannot exceed the session ask cap.");

        if (plan.RoundWorst is Unpriced round)
            return new SpendRefusal(SpendEnvelopeRefusal.Unpriced, round.Reason);
        if (plan.Estimate is Unpriced estimate)
            return new SpendRefusal(SpendEnvelopeRefusal.Unpriced, estimate.Reason);

        SpendRefusal? CrossOrg(PricedMillis? worst)
        {
            if (worst is not PricedKnown { Byo: true } byo)
                return null;
            return byo.ByoOrganizationId is { } bound && bound == plan.OrganizationId
                ? null
                : new SpendRefusal(SpendEnvelopeRefusal.CrossOrg, "The bring-your-own provider belongs to another organization.");
        }

        SpendRefusal? crossOrg = CrossOrg(plan.RoundWorst)
            ?? CrossOrg(plan.AskWorst)
            ?? CrossOrg(plan.StationWorst)
            ?? CrossOrg(plan.ExtensionWorst)
            ?? CrossOrg(plan.Estimate);
        if (crossOrg is not null)
            return crossOrg;

        SpendRefusal? Action(SpendActionKind kind, PricedMillis? worst, int cap)
        {
            if (cap == 0)
                return null;
            if (worst is Unpriced unpriced)
                return new SpendRefusal(SpendEnvelopeRefusal.Unpriced, unpriced.Reason);
            if (worst is null)
                return new SpendRefusal(SpendEnvelopeRefusal.InvalidPlan, $"{kind} has a cap but no worst case.");
            return null;
        }

        SpendRefusal? refusal = Action(SpendActionKind.Ask, plan.AskWorst, plan.MaxAsks)
            ?? Action(SpendActionKind.Station, plan.StationWorst, plan.MaxStations)
            ?? Action(SpendActionKind.Extension, plan.ExtensionWorst, plan.MaxExtensions);
        if (refusal is not null)
            return refusal;

        try
        {
            long Total(PricedMillis? worst, int cap) => cap == 0 ? 0 : checked(worst!.RequireMillis * cap);
            long hold = checked(
                plan.RoundWorst.RequireMillis * plan.MaxRounds
                + Total(plan.AskWorst, plan.MaxAsks)
                + Total(plan.StationWorst, plan.MaxStations)
                + Total(plan.ExtensionWorst, plan.MaxExtensions));
            hold = Math.Max(hold, plan.MinimumHoldMillis);
            long estimatedMillis = plan.Estimate?.RequireMillis ?? plan.RoundWorst.RequireMillis;
            envelope = new SpendEnvelope(plan, hold, Math.Max(0, estimatedMillis));
            return null;
        }
        catch (OverflowException)
        {
            return new SpendRefusal(SpendEnvelopeRefusal.InvalidPlan, "The hold overflows a long; the plan's caps are too large.");
        }
    }

    /// <summary>The loop bound for an editor-style helper: the smaller of its configured rounds and its hold ceiling factor.</summary>
    public static int EditorRounds(int configuredMaxRounds, int holdCeilingFactor) =>
        Math.Max(1, Math.Min(Math.Max(1, configuredMaxRounds), Math.Max(1, holdCeilingFactor)));

    /// <summary>Plans an editor-style helper whose single-call worst case is already priced, with one round per hold factor.</summary>
    public static SpendRefusal? TryPlanEditorAgent(long singleCallWorstMillis, int configuredMaxRounds, int holdCeilingFactor, out SpendEnvelope? envelope) =>
        TryPlan(new SpendEnvelopePlan(
            PricedMillis.Of(Math.Max(1, singleCallWorstMillis)),
            EditorRounds(configuredMaxRounds, holdCeilingFactor)), out envelope);

    /// <summary>True when one more <paramref name="nextAction"/> at the current spend still fits the hold and the cap.</summary>
    public bool CanAfford(long spentMillis, SpendActionKind nextAction)
    {
        lock (_gate)
            return WouldAfford(spentMillis, nextAction);
    }

    /// <summary>Takes one <paramref name="nextAction"/> atomically; false when the hold or a cap refuses it.</summary>
    public bool TryTake(long spentMillis, SpendActionKind nextAction)
    {
        lock (_gate)
        {
            if (!WouldAfford(spentMillis, nextAction))
                return false;
            switch (nextAction)
            {
                case SpendActionKind.Round: _rounds++; break;
                case SpendActionKind.Ask: _asks++; _asksThisTurn++; break;
                case SpendActionKind.Station: _stations++; break;
                case SpendActionKind.Extension: _extensions++; break;
                default: return false;
            }

            return true;
        }
    }

    /// <summary>Starts a new turn: the per-turn ask cap resets, the session counters do not.</summary>
    public void NewTurn()
    {
        lock (_gate)
            _asksThisTurn = 0;
    }

    /// <summary>The rounds already taken.</summary>
    public long RoundsTaken
    {
        get { lock (_gate) return _rounds; }
    }

    /// <summary>
    /// What a closed hold settles at, never above <see cref="HoldMillis"/>: a reported positive usage is charged as
    /// metered; zero usage on a platform call settles to the estimate, and a bring-your-own call settles to zero.
    /// </summary>
    public long SettleMillis(long? meteredMillis, bool platformManaged)
    {
        if (meteredMillis is { } metered && metered < 0)
            throw new ArgumentOutOfRangeException(nameof(meteredMillis), metered, "Metered usage is not negative.");
        long settled = meteredMillis is > 0 ? meteredMillis.Value : platformManaged ? EstimatedMillis : 0;
        return Math.Min(settled, HoldMillis);
    }

    private bool WouldAfford(long spentMillis, SpendActionKind nextAction)
    {
        if (spentMillis < 0)
            return false;

        (long used, int cap, PricedMillis? worst) = nextAction switch
        {
            SpendActionKind.Round => (_rounds, Plan.MaxRounds, Plan.RoundWorst),
            SpendActionKind.Ask => (_asks, Plan.MaxAsks, Plan.AskWorst),
            SpendActionKind.Station => (_stations, Plan.MaxStations, Plan.StationWorst),
            SpendActionKind.Extension => (_extensions, Plan.MaxExtensions, Plan.ExtensionWorst),
            _ => (long.MaxValue, 0, null)
        };

        if (worst is null || used >= cap)
            return false;
        if (nextAction == SpendActionKind.Ask && _asksThisTurn >= Plan.MaxAsksPerTurn)
            return false;
        if (worst is Unpriced)
            return false;
        return spentMillis <= HoldMillis - worst.RequireMillis;
    }
}
