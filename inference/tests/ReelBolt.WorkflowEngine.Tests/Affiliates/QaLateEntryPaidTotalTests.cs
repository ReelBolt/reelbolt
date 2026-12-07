using System;
using System.Collections.Generic;
using System.Linq;
using ReelBolt.Inference.Api.Services.Affiliates;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Affiliates;

public class QaLateEntryPaidTotalTests
{
    private static DateOnly D(int y, int m, int d) => new(y, m, d);

    private static DateTime At(int y, int m, int d) => new(y, m, d, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Qa_late_entry_in_an_unpaid_negative_period_does_not_change_the_next_paid_total()
    {
        // Given a negative January without a payout row and a paid February
        var terms = new[] { new PayoutTerms(D(2026, 1, 1), 1, D(2026, 1, 1), 0) };
        var today = D(2026, 4, 15);
        var entries = new List<LedgerEntryInput>
        {
            new(At(2026, 1, 10), "EUR", -100),
            new(At(2026, 2, 10), "EUR", 300),
        };
        var payouts = new[] { new LedgerPayoutInput(D(2026, 2, 1), "EUR", 200, "wire-1", D(2026, 3, 5)) };
        var before = PartnerPeriodLedger.Compute(terms, entries, payouts, today);
        Assert.Equal(200, before.Single(p => p.Period.Start == D(2026, 2, 1)).Figures.Single().PayableMinor);

        // When a clawback that occurred in January is swept in April
        var paidStarts = payouts.Select(p => p.PeriodStart).ToHashSet();
        var countedAt = PayoutPeriodCalendar.CountedAt(terms, At(2026, 1, 20), At(2026, 4, 15), paidStarts);
        entries.Add(new LedgerEntryInput(countedAt, "EUR", -50));
        var after = PartnerPeriodLedger.Compute(terms, entries, payouts, today);

        // Then the paid February total is unchanged
        Assert.Equal(200, after.Single(p => p.Period.Start == D(2026, 2, 1)).Figures.Single().PayableMinor);
    }
}
