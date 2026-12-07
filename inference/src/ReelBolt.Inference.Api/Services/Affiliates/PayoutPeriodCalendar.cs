namespace ReelBolt.Inference.Api.Services.Affiliates;

/// <summary>One row of the terms history as the calendar sees it.</summary>
public readonly record struct PayoutTerms(DateOnly EffectiveFrom, int MonthsPerPeriod, DateOnly AnchorDate, int PayoutDelayDays);

/// <summary>A payout period, <c>[Start, End)</c> in UTC dates.</summary>
public readonly record struct PayoutPeriod(DateOnly Start, DateOnly End)
{
    public bool Contains(DateOnly date) => date >= Start && date < End;
}

public enum PayoutPeriodState
{
    Open,
    Closed,
    Paid,
}

/// <summary>
/// The period calendar of docs/design/affiliate-partners.md section 5: computed from the terms history, never stored.
/// A change of the period length or the anchor cuts the running period at the new terms' effective date; any other
/// change leaves the calendar alone.
/// </summary>
public static class PayoutPeriodCalendar
{
    public static PayoutTerms TermsInEffect(IReadOnlyList<PayoutTerms> terms, DateOnly date)
    {
        var ordered = Order(terms);
        return ordered[IndexInEffect(ordered, date)];
    }

    public static PayoutPeriod PeriodContaining(IReadOnlyList<PayoutTerms> terms, DateOnly date)
    {
        var ordered = Order(terms);
        var index = IndexInEffect(ordered, date);
        var runStart = index;
        while (runStart > 0 && SameCalendar(ordered[runStart - 1], ordered[index]))
        {
            runStart--;
        }

        var runEnd = index + 1;
        while (runEnd < ordered.Count && SameCalendar(ordered[runEnd], ordered[index]))
        {
            runEnd++;
        }

        var calendar = ordered[index];
        var gridStart = GridBoundaryAtOrBefore(calendar.AnchorDate, calendar.MonthsPerPeriod, date);
        var gridEnd = gridStart.AddMonths(calendar.MonthsPerPeriod);

        var start = runStart > 0 && ordered[runStart].EffectiveFrom > gridStart ? ordered[runStart].EffectiveFrom : gridStart;
        var end = runEnd < ordered.Count && ordered[runEnd].EffectiveFrom < gridEnd ? ordered[runEnd].EffectiveFrom : gridEnd;
        return new PayoutPeriod(start, end);
    }

    public static PayoutPeriod NextPeriod(IReadOnlyList<PayoutTerms> terms, PayoutPeriod period) =>
        PeriodContaining(terms, period.End);

    public static DateOnly DueDate(IReadOnlyList<PayoutTerms> terms, PayoutPeriod period) =>
        period.End.AddDays(TermsInEffect(terms, period.Start).PayoutDelayDays);

    public static PayoutPeriodState StateOf(
        PayoutPeriod period,
        DateOnly today,
        IReadOnlyCollection<string> currenciesWithPositiveTotal,
        IReadOnlyCollection<string> currenciesPaid)
    {
        if (today < period.End)
        {
            return PayoutPeriodState.Open;
        }

        var allPaid = currenciesWithPositiveTotal.All(c => currenciesPaid.Contains(c));
        return allPaid ? PayoutPeriodState.Paid : PayoutPeriodState.Closed;
    }

    public static PayoutSettlement Settle(long periodTotalMinor, long carryInMinor)
    {
        var net = periodTotalMinor + carryInMinor;
        return net > 0 ? new PayoutSettlement(net, 0) : new PayoutSettlement(0, net);
    }

    /// <summary>
    /// The instant an entry joins a period: its own <paramref name="occurredAtUtc"/>, or the start of the first period after the
    /// latest paid one when that is later, so a late entry never changes a period that is already paid.
    /// </summary>
    public static DateTime CountedAt(
        IReadOnlyList<PayoutTerms> terms,
        DateTime occurredAtUtc,
        DateTime nowUtc,
        IReadOnlySet<DateOnly> paidPeriodStartsForCurrency)
    {
        if (paidPeriodStartsForCurrency.Count == 0)
        {
            return occurredAtUtc;
        }

        var firstOpenStart = PeriodContaining(terms, paidPeriodStartsForCurrency.Max()).End;
        var floor = firstOpenStart.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        return occurredAtUtc < floor ? floor : occurredAtUtc;
    }

    private static List<PayoutTerms> Order(IReadOnlyList<PayoutTerms> terms)
    {
        if (terms.Count == 0)
        {
            throw new ArgumentException("At least one terms row is required.", nameof(terms));
        }

        return terms.OrderBy(t => t.EffectiveFrom).ToList();
    }

    private static int IndexInEffect(List<PayoutTerms> ordered, DateOnly date)
    {
        var index = 0;
        for (var i = 0; i < ordered.Count; i++)
        {
            if (ordered[i].EffectiveFrom <= date)
            {
                index = i;
            }
        }

        return index;
    }

    private static bool SameCalendar(PayoutTerms a, PayoutTerms b) =>
        a.MonthsPerPeriod == b.MonthsPerPeriod && a.AnchorDate == b.AnchorDate;

    private static DateOnly GridBoundaryAtOrBefore(DateOnly anchor, int monthsPerPeriod, DateOnly date)
    {
        var monthDiff = (date.Year - anchor.Year) * 12 + (date.Month - anchor.Month);
        var steps = (int)Math.Floor(monthDiff / (double)monthsPerPeriod);
        var candidate = anchor.AddMonths(steps * monthsPerPeriod);
        return candidate > date ? anchor.AddMonths((steps - 1) * monthsPerPeriod) : candidate;
    }
}

/// <summary>What a period pays and what it carries into the next one (zero or negative).</summary>
public readonly record struct PayoutSettlement(long PayableMinor, long CarryOutMinor);
