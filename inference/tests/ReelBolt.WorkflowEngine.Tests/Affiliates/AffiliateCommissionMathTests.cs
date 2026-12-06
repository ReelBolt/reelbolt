using System;
using System.Collections.Generic;
using ReelBolt.Inference.Api.Services.Affiliates;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Affiliates;

public class AffiliateCommissionMathTests
{
    [Theory]
    [InlineData(10000L, 1000, 1000L)]
    [InlineData(999L, 1000, 100L)]
    [InlineData(995L, 1000, 100L)]
    [InlineData(994L, 1000, 99L)]
    [InlineData(1L, 5000, 1L)]
    [InlineData(1L, 4999, 0L)]
    [InlineData(100L, 0, 0L)]
    [InlineData(100L, 10000, 100L)]
    [InlineData(9_000_000_000_000L, 2500, 2_250_000_000_000L)]
    public void Commission_rounds_half_up(long net, int bps, long expected)
    {
        Assert.Equal(expected, AffiliateCommissionMath.Commission(net, bps));
    }

    [Theory]
    [InlineData(0L, 1000)]
    [InlineData(-500L, 1000)]
    public void Commission_is_zero_for_net_zero_or_less(long net, int bps)
    {
        Assert.Equal(0L, AffiliateCommissionMath.Commission(net, bps));
    }

    [Fact]
    public void NetMinor_subtracts_tax()
    {
        Assert.Equal(8000L, AffiliateCommissionMath.NetMinor(10000, 2000));
    }

    [Fact]
    public void RefundNet_uses_refund_tax_when_known()
    {
        Assert.Equal(4000L, AffiliateCommissionMath.RefundNetMinor(5000, 1000, 8000, 10000));
    }

    [Theory]
    [InlineData(5000L, 8000L, 10000L, 4000L)]
    [InlineData(3333L, 8000L, 10000L, 2666L)]
    [InlineData(1L, 1L, 3L, 0L)]
    [InlineData(2L, 1L, 3L, 1L)]
    [InlineData(10000L, 8000L, 10000L, 8000L)]
    public void RefundNet_prorates_from_the_payment_when_tax_unknown(long refund, long paymentNet, long paymentAmount, long expected)
    {
        Assert.Equal(expected, AffiliateCommissionMath.RefundNetMinor(refund, null, paymentNet, paymentAmount));
    }

    [Fact]
    public void RefundNet_with_zero_payment_amount_is_zero()
    {
        Assert.Equal(0L, AffiliateCommissionMath.RefundNetMinor(100, null, 0, 0));
    }

    [Fact]
    public void Clawback_is_negative_and_uses_the_original_percentage()
    {
        Assert.Equal(-100L, AffiliateCommissionMath.Clawback(1000, 1000, 800, 0));
    }

    [Fact]
    public void Clawback_never_exceeds_the_payment_commission()
    {
        var first = AffiliateCommissionMath.Clawback(6000, 1000, 800, 0);
        var second = AffiliateCommissionMath.Clawback(6000, 1000, 800, first);
        var third = AffiliateCommissionMath.Clawback(6000, 1000, 800, first + second);

        Assert.Equal(-600L, first);
        Assert.Equal(-200L, second);
        Assert.Equal(0L, third);
        Assert.Equal(-800L, first + second + third);
    }

    [Fact]
    public void Clawback_is_zero_when_nothing_was_earned()
    {
        Assert.Equal(0L, AffiliateCommissionMath.Clawback(1000, 1000, 0, 0));
    }

    [Fact]
    public void Clawback_rounds_half_up_on_the_magnitude()
    {
        Assert.Equal(-1L, AffiliateCommissionMath.Clawback(5, 1000, 10, 0));
        Assert.Equal(0L, AffiliateCommissionMath.Clawback(4, 1000, 10, 0));
    }

    [Theory]
    [InlineData(null, 400, true)]
    [InlineData(12, 0, true)]
    [InlineData(12, 364, true)]
    [InlineData(12, 365, false)]
    [InlineData(1, 31, false)]
    public void WithinRecurringWindow_follows_the_months_from_the_first_payment(int? months, int daysLater, bool expected)
    {
        var first = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        Assert.Equal(expected, AffiliateCommissionMath.WithinRecurringWindow(first, first.AddDays(daysLater), months));
    }
}
