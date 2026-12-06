using System;
using System.Collections.Generic;
using ReelBolt.Inference.Api.Services.Affiliates;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Affiliates;

public class PayoutPeriodCalendarTests
{
    private static DateOnly D(int y, int m, int d) => new(y, m, d);

    private static PayoutTerms Terms(DateOnly from, int months, DateOnly anchor, int delay = 0) =>
        new(from, months, anchor, delay);

    [Fact]
    public void Monthly_period_contains_its_date()
    {
        var terms = new[] { Terms(D(2026, 1, 1), 1, D(2026, 1, 1)) };

        var period = PayoutPeriodCalendar.PeriodContaining(terms, D(2026, 3, 17));

        Assert.Equal(new PayoutPeriod(D(2026, 3, 1), D(2026, 4, 1)), period);
    }

    [Fact]
    public void Boundary_date_starts_the_next_period()
    {
        var terms = new[] { Terms(D(2026, 1, 1), 3, D(2026, 1, 1)) };

        Assert.Equal(new PayoutPeriod(D(2026, 1, 1), D(2026, 4, 1)), PayoutPeriodCalendar.PeriodContaining(terms, D(2026, 3, 31)));
        Assert.Equal(new PayoutPeriod(D(2026, 4, 1), D(2026, 7, 1)), PayoutPeriodCalendar.PeriodContaining(terms, D(2026, 4, 1)));
    }

    [Theory]
    [InlineData(6, 2026, 1, 15, 2026, 8, 20, 2026, 7, 15, 2027, 1, 15)]
    [InlineData(12, 2026, 3, 28, 2027, 2, 14, 2026, 3, 28, 2027, 3, 28)]
    [InlineData(1, 2026, 2, 1, 2026, 2, 28, 2026, 2, 1, 2026, 3, 1)]
    [InlineData(1, 2026, 1, 28, 2026, 2, 28, 2026, 2, 28, 2026, 3, 28)]
    public void Anchor_day_up_to_28_never_clamps(
        int months, int ay, int am, int ad, int y, int m, int d, int sy, int sm, int sd, int ey, int em, int ed)
    {
        var terms = new[] { Terms(D(2025, 1, 1), months, D(ay, am, ad)) };

        var period = PayoutPeriodCalendar.PeriodContaining(terms, D(y, m, d));

        Assert.Equal(new PayoutPeriod(D(sy, sm, sd), D(ey, em, ed)), period);
    }

    [Fact]
    public void Dates_before_the_anchor_use_the_same_grid()
    {
        var terms = new[] { Terms(D(2026, 1, 1), 3, D(2026, 6, 10)) };

        Assert.Equal(new PayoutPeriod(D(2025, 12, 10), D(2026, 3, 10)), PayoutPeriodCalendar.PeriodContaining(terms, D(2026, 1, 2)));
    }

    [Fact]
    public void Percentage_style_change_does_not_cut_the_period()
    {
        var terms = new[]
        {
            Terms(D(2026, 1, 1), 3, D(2026, 1, 1), delay: 5),
            Terms(D(2026, 2, 10), 3, D(2026, 1, 1), delay: 20),
        };

        Assert.Equal(new PayoutPeriod(D(2026, 1, 1), D(2026, 4, 1)), PayoutPeriodCalendar.PeriodContaining(terms, D(2026, 1, 5)));
        Assert.Equal(new PayoutPeriod(D(2026, 1, 1), D(2026, 4, 1)), PayoutPeriodCalendar.PeriodContaining(terms, D(2026, 3, 5)));
    }

    [Fact]
    public void Cadence_change_cuts_the_running_period_and_the_new_calendar_takes_over()
    {
        var terms = new[]
        {
            Terms(D(2026, 1, 1), 3, D(2026, 1, 1)),
            Terms(D(2026, 2, 10), 1, D(2026, 2, 1)),
        };

        var before = PayoutPeriodCalendar.PeriodContaining(terms, D(2026, 2, 9));
        var after = PayoutPeriodCalendar.PeriodContaining(terms, D(2026, 2, 10));
        var next = PayoutPeriodCalendar.NextPeriod(terms, after);

        Assert.Equal(new PayoutPeriod(D(2026, 1, 1), D(2026, 2, 10)), before);
        Assert.Equal(new PayoutPeriod(D(2026, 2, 10), D(2026, 3, 1)), after);
        Assert.Equal(new PayoutPeriod(D(2026, 3, 1), D(2026, 4, 1)), next);
    }

    [Fact]
    public void Anchor_change_alone_cuts_the_running_period()
    {
        var terms = new[]
        {
            Terms(D(2026, 1, 1), 1, D(2026, 1, 1)),
            Terms(D(2026, 3, 10), 1, D(2026, 1, 15)),
        };

        Assert.Equal(new PayoutPeriod(D(2026, 3, 1), D(2026, 3, 10)), PayoutPeriodCalendar.PeriodContaining(terms, D(2026, 3, 9)));
        Assert.Equal(new PayoutPeriod(D(2026, 3, 10), D(2026, 3, 15)), PayoutPeriodCalendar.PeriodContaining(terms, D(2026, 3, 10)));
        Assert.Equal(new PayoutPeriod(D(2026, 3, 15), D(2026, 4, 15)), PayoutPeriodCalendar.PeriodContaining(terms, D(2026, 3, 20)));
    }

    [Fact]
    public void Changing_back_to_an_earlier_calendar_is_a_new_run()
    {
        var terms = new[]
        {
            Terms(D(2026, 1, 1), 1, D(2026, 1, 1)),
            Terms(D(2026, 3, 10), 3, D(2026, 1, 1)),
            Terms(D(2026, 6, 20), 1, D(2026, 1, 1)),
        };

        Assert.Equal(new PayoutPeriod(D(2026, 4, 1), D(2026, 6, 20)), PayoutPeriodCalendar.PeriodContaining(terms, D(2026, 6, 19)));
        Assert.Equal(new PayoutPeriod(D(2026, 6, 20), D(2026, 7, 1)), PayoutPeriodCalendar.PeriodContaining(terms, D(2026, 6, 25)));
    }

    [Fact]
    public void Periods_already_ended_keep_the_terms_that_applied()
    {
        var terms = new[]
        {
            Terms(D(2026, 1, 1), 1, D(2026, 1, 1), delay: 5),
            Terms(D(2026, 6, 1), 3, D(2026, 6, 1), delay: 30),
        };

        var march = PayoutPeriodCalendar.PeriodContaining(terms, D(2026, 3, 3));

        Assert.Equal(new PayoutPeriod(D(2026, 3, 1), D(2026, 4, 1)), march);
        Assert.Equal(D(2026, 4, 6), PayoutPeriodCalendar.DueDate(terms, march));
    }

    [Fact]
    public void Due_date_uses_the_delay_in_effect_at_the_period_start()
    {
        var terms = new[]
        {
            Terms(D(2026, 1, 1), 3, D(2026, 1, 1), delay: 10),
            Terms(D(2026, 2, 1), 3, D(2026, 1, 1), delay: 60),
        };

        var period = PayoutPeriodCalendar.PeriodContaining(terms, D(2026, 2, 15));

        Assert.Equal(D(2026, 4, 11), PayoutPeriodCalendar.DueDate(terms, period));
    }

    [Fact]
    public void Dates_before_the_first_terms_row_use_it_without_a_cut()
    {
        var terms = new[] { Terms(D(2026, 5, 20), 1, D(2026, 1, 1)) };

        Assert.Equal(new PayoutPeriod(D(2026, 5, 1), D(2026, 6, 1)), PayoutPeriodCalendar.PeriodContaining(terms, D(2026, 5, 3)));
        Assert.Equal(new PayoutPeriod(D(2026, 5, 1), D(2026, 6, 1)), PayoutPeriodCalendar.PeriodContaining(terms, D(2026, 5, 25)));
    }

    [Fact]
    public void Empty_terms_are_refused()
    {
        Assert.Throws<ArgumentException>(() => PayoutPeriodCalendar.PeriodContaining(Array.Empty<PayoutTerms>(), D(2026, 1, 1)));
    }

    [Fact]
    public void Proration_period_after_a_cut_is_shorter_than_a_full_one()
    {
        var terms = new[]
        {
            Terms(D(2026, 1, 1), 6, D(2026, 1, 1)),
            Terms(D(2026, 5, 1), 3, D(2026, 5, 1)),
        };

        var cut = PayoutPeriodCalendar.PeriodContaining(terms, D(2026, 4, 30));

        Assert.Equal(new PayoutPeriod(D(2026, 1, 1), D(2026, 5, 1)), cut);
        Assert.Equal(new PayoutPeriod(D(2026, 5, 1), D(2026, 8, 1)), PayoutPeriodCalendar.NextPeriod(terms, cut));
    }

    [Fact]
    public void State_is_open_until_the_period_ends()
    {
        var period = new PayoutPeriod(D(2026, 1, 1), D(2026, 2, 1));

        Assert.Equal(PayoutPeriodState.Open, PayoutPeriodCalendar.StateOf(period, D(2026, 1, 31), new[] { "USD" }, Array.Empty<string>()));
        Assert.Equal(PayoutPeriodState.Closed, PayoutPeriodCalendar.StateOf(period, D(2026, 2, 1), new[] { "USD" }, Array.Empty<string>()));
    }

    [Fact]
    public void State_is_paid_only_when_every_positive_currency_has_a_payout()
    {
        var period = new PayoutPeriod(D(2026, 1, 1), D(2026, 2, 1));
        var today = D(2026, 3, 1);

        Assert.Equal(PayoutPeriodState.Closed, PayoutPeriodCalendar.StateOf(period, today, new[] { "USD", "EUR" }, new[] { "USD" }));
        Assert.Equal(PayoutPeriodState.Paid, PayoutPeriodCalendar.StateOf(period, today, new[] { "USD", "EUR" }, new[] { "USD", "EUR" }));
    }

    [Fact]
    public void Ended_period_without_any_positive_total_counts_as_paid()
    {
        var period = new PayoutPeriod(D(2026, 1, 1), D(2026, 2, 1));

        Assert.Equal(PayoutPeriodState.Paid, PayoutPeriodCalendar.StateOf(period, D(2026, 3, 1), Array.Empty<string>(), Array.Empty<string>()));
    }

    [Theory]
    [InlineData(1000L, 0L, 1000L, 0L)]
    [InlineData(1000L, -300L, 700L, 0L)]
    [InlineData(200L, -300L, 0L, -100L)]
    [InlineData(-500L, 0L, 0L, -500L)]
    [InlineData(100L, -100L, 0L, 0L)]
    [InlineData(-100L, -50L, 0L, -150L)]
    public void Negative_totals_pay_zero_and_carry_the_shortfall(long total, long carryIn, long payable, long carryOut)
    {
        var settlement = PayoutPeriodCalendar.Settle(total, carryIn);

        Assert.Equal(payable, settlement.PayableMinor);
        Assert.Equal(carryOut, settlement.CarryOutMinor);
    }

    [Fact]
    public void Late_entry_in_a_paid_period_joins_the_first_period_after_the_paid_one()
    {
        var terms = new[] { Terms(D(2026, 1, 1), 1, D(2026, 1, 1)) };
        var occurred = new DateTime(2026, 1, 20, 10, 0, 0, DateTimeKind.Utc);
        var now = new DateTime(2026, 2, 12, 8, 0, 0, DateTimeKind.Utc);
        var paid = new HashSet<DateOnly> { D(2026, 1, 1) };

        Assert.Equal(new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc), PayoutPeriodCalendar.CountedAt(terms, occurred, now, paid));
    }

    [Fact]
    public void Entry_in_an_unpaid_period_is_counted_when_it_occurred()
    {
        var terms = new[] { Terms(D(2026, 1, 1), 1, D(2026, 1, 1)) };
        var occurred = new DateTime(2026, 1, 20, 10, 0, 0, DateTimeKind.Utc);
        var now = new DateTime(2026, 2, 12, 8, 0, 0, DateTimeKind.Utc);
        var paid = new HashSet<DateOnly> { D(2025, 12, 1) };

        Assert.Equal(occurred, PayoutPeriodCalendar.CountedAt(terms, occurred, now, paid));
    }

    [Fact]
    public void Late_entry_joins_the_period_after_the_latest_paid_one_even_when_its_own_period_is_unpaid()
    {
        var terms = new[]
        {
            Terms(D(2026, 1, 1), 3, D(2026, 1, 1)),
            Terms(D(2026, 2, 10), 1, D(2026, 2, 1)),
        };
        var occurred = new DateTime(2026, 2, 5, 0, 0, 0, DateTimeKind.Utc);
        var now = new DateTime(2026, 3, 20, 0, 0, 0, DateTimeKind.Utc);

        Assert.Equal(new DateTime(2026, 2, 10, 0, 0, 0, DateTimeKind.Utc), PayoutPeriodCalendar.CountedAt(terms, occurred, now, new HashSet<DateOnly> { D(2026, 1, 1) }));
        Assert.Equal(new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc), PayoutPeriodCalendar.CountedAt(terms, occurred, now, new HashSet<DateOnly> { D(2026, 2, 10) }));
        Assert.Equal(new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc), PayoutPeriodCalendar.CountedAt(terms, occurred, now, new HashSet<DateOnly> { D(2026, 1, 1), D(2026, 2, 10) }));
    }
}
