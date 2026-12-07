namespace ReelBolt.Inference.Api.Services.Affiliates;

/// <summary>
/// The commission and clawback arithmetic of docs/design/affiliate-partners.md section 4. Integer maths only,
/// ISO 4217 minor units, no floating point.
/// </summary>
public static class AffiliateCommissionMath
{
    public const int BasisPointsDenominator = 10000;

    /// <summary>The net amount a percentage applies to: the payment's amount without tax.</summary>
    public static long NetMinor(long amountMinor, long taxMinor) => amountMinor - taxMinor;

    /// <summary><c>(net * bps + 5000) / 10000</c> for a positive net, half up; zero for a net of zero or less.</summary>
    public static long Commission(long netMinor, int commissionBps)
    {
        if (netMinor <= 0 || commissionBps <= 0)
        {
            return 0;
        }

        return (long)(((decimal)netMinor * commissionBps + 5000m) / BasisPointsDenominator);
    }

    /// <summary>The tax-free amount of a refund: its own net when the tax is known, otherwise prorated from the payment.</summary>
    public static long RefundNetMinor(long refundAmountMinor, long? refundTaxMinor, long paymentNetMinor, long paymentAmountMinor)
    {
        if (refundTaxMinor.HasValue)
        {
            return refundAmountMinor - refundTaxMinor.Value;
        }

        if (paymentAmountMinor <= 0)
        {
            return 0;
        }

        var numerator = (decimal)refundAmountMinor * paymentNetMinor;
        return (long)((numerator * 2m + paymentAmountMinor) / (2m * paymentAmountMinor));
    }

    /// <summary>
    /// The signed clawback amount (zero or negative) of a refund against a payment's commission. The original percentage is
    /// used and the sum of all clawbacks of the payment never exceeds the payment's commission.
    /// </summary>
    public static long Clawback(long refundNetMinor, int originalBps, long paymentCommissionMinor, long alreadyClawedBackMinor)
    {
        if (refundNetMinor <= 0 || originalBps <= 0 || paymentCommissionMinor <= 0)
        {
            return 0;
        }

        var raw = Commission(refundNetMinor, originalBps);
        var remaining = Math.Max(0, paymentCommissionMinor - Math.Abs(alreadyClawedBackMinor));
        return -Math.Min(raw, remaining);
    }

    /// <summary>Whether a payment earns under <c>recurring</c> terms: within the months after the referral's first commissionable payment, or always when the limit is null.</summary>
    public static bool WithinRecurringWindow(DateTime firstCommissionableAt, DateTime paymentAt, int? recurringMonths)
    {
        if (recurringMonths is null)
        {
            return true;
        }

        return paymentAt < firstCommissionableAt.AddMonths(recurringMonths.Value);
    }
}
