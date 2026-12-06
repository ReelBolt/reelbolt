namespace ReelBolt.Inference.Api.Services.Affiliates;

public sealed record LedgerEntryInput(DateTime CountedAt, string CurrencyCode, long AmountMinor);

public sealed record LedgerPayoutInput(DateOnly PeriodStart, string CurrencyCode, long AmountMinor, string Reference, DateOnly PaidAt);

public sealed record PeriodCurrencyFigure(string CurrencyCode, long TotalMinor, long CarryInMinor, long PayableMinor, long CarryOutMinor);

public sealed record ComputedPeriod(
    PayoutPeriod Period,
    PayoutPeriodState State,
    DateOnly DueDate,
    IReadOnlyList<PeriodCurrencyFigure> Figures,
    IReadOnlyList<LedgerPayoutInput> Payouts);

/// <summary>Pure computation of a partner's payout periods and per-currency totals from terms, counted entries and recorded payouts.</summary>
public static class PartnerPeriodLedger
{
    private const int MaxPeriods = 1200;

    public static IReadOnlyList<ComputedPeriod> Compute(
        IReadOnlyList<PayoutTerms> terms,
        IReadOnlyCollection<LedgerEntryInput> entries,
        IReadOnlyCollection<LedgerPayoutInput> payouts,
        DateOnly today)
    {
        var first = terms.Min(t => t.EffectiveFrom);
        if (entries.Count > 0)
        {
            var earliest = DateOnly.FromDateTime(entries.Min(e => e.CountedAt));
            if (earliest < first)
            {
                first = earliest;
            }
        }

        var currencies = entries.Select(e => e.CurrencyCode).Distinct().OrderBy(c => c, StringComparer.Ordinal).ToList();
        var carry = currencies.ToDictionary(c => c, _ => 0L);
        var result = new List<ComputedPeriod>();
        var period = PayoutPeriodCalendar.PeriodContaining(terms, first);
        for (var i = 0; i < MaxPeriods; i++)
        {
            var figures = new List<PeriodCurrencyFigure>();
            foreach (var currency in currencies)
            {
                var total = entries
                    .Where(e => e.CurrencyCode == currency && period.Contains(DateOnly.FromDateTime(e.CountedAt)))
                    .Sum(e => e.AmountMinor);
                var settlement = PayoutPeriodCalendar.Settle(total, carry[currency]);
                figures.Add(new PeriodCurrencyFigure(currency, total, carry[currency], settlement.PayableMinor, settlement.CarryOutMinor));
                carry[currency] = settlement.CarryOutMinor;
            }

            var periodPayouts = payouts.Where(p => p.PeriodStart == period.Start).ToList();
            var state = PayoutPeriodCalendar.StateOf(
                period,
                today,
                figures.Where(f => f.PayableMinor > 0).Select(f => f.CurrencyCode).ToList(),
                periodPayouts.Select(p => p.CurrencyCode).ToList());
            result.Add(new ComputedPeriod(period, state, PayoutPeriodCalendar.DueDate(terms, period), figures, periodPayouts));

            if (today < period.End)
            {
                break;
            }

            period = PayoutPeriodCalendar.NextPeriod(terms, period);
        }

        return result;
    }
}
