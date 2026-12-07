using Microsoft.EntityFrameworkCore;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Metering;

namespace ReelBolt.Inference.Api.Services.Billing;

/// <summary>What a window of usage would cost at provider list prices, in USD and in credit-equivalents.</summary>
public sealed record OpenBetaEstimate(double Usd, double Credits);

/// <summary>One slice of the estimate: the provider kind, feature (usage source) or UTC day it belongs to.</summary>
public sealed record OpenBetaEstimateGroup(string Key, double Usd, double Credits, int Events, int Unpriced);

/// <summary>Events whose provider list price is unknown, so the estimate leaves them out.</summary>
public sealed record OpenBetaUnpriced(int Events, int Total);

/// <summary>The meter-only view of a usage window while the free open beta runs: nothing is charged, everything is estimated.</summary>
public sealed record OpenBetaMeterReading(
    OpenBetaEstimate Estimated,
    IReadOnlyList<OpenBetaEstimateGroup> ByProvider,
    IReadOnlyList<OpenBetaEstimateGroup> ByFeature,
    IReadOnlyList<OpenBetaEstimateGroup> ByDay,
    OpenBetaUnpriced Unpriced);

/// <summary>Rolls <c>usage_events.estimated_cost_usd</c> up into the meter-only shape the billing endpoints serve.</summary>
public static class OpenBetaMeter
{
    private const decimal CreditsPerUsd = PricingDefaults.DefaultMarkup / PricingDefaults.CreditUsdValue;

    public static double CreditsFor(decimal usd) => (double)decimal.Round(usd * CreditsPerUsd, 3, MidpointRounding.AwayFromZero);

    public static double RoundUsd(decimal usd) => (double)decimal.Round(usd, 6, MidpointRounding.AwayFromZero);

    public static async Task<OpenBetaMeterReading> ReadAsync(IQueryable<UsageEvent> scoped, CancellationToken ct)
    {
        var raw = await scoped
            .GroupBy(e => new { e.ProviderKind, e.Source, Day = e.OccurredAt.Date })
            .Select(g => new
            {
                g.Key.ProviderKind,
                g.Key.Source,
                g.Key.Day,
                Usd = g.Sum(e => e.EstimatedCostUsd) ?? 0m,
                Events = g.Count(),
                Unpriced = g.Count(e => e.EstimatedCostUsd == null && e.Source != UsageSource.Storage)
            })
            .ToListAsync(ct);

        static OpenBetaEstimateGroup Group<T>(IGrouping<string, T> g, Func<T, decimal> usd, Func<T, int> events, Func<T, int> unpriced)
        {
            decimal total = g.Sum(usd);
            return new OpenBetaEstimateGroup(g.Key, RoundUsd(total), CreditsFor(total), g.Sum(events), g.Sum(unpriced));
        }

        List<OpenBetaEstimateGroup> byProvider = raw
            .GroupBy(r => r.ProviderKind.ToString())
            .Select(g => Group(g, r => r.Usd, r => r.Events, r => r.Unpriced))
            .OrderByDescending(g => g.Usd).ThenBy(g => g.Key, StringComparer.Ordinal).ToList();
        List<OpenBetaEstimateGroup> byFeature = raw
            .GroupBy(r => r.Source.ToString())
            .Select(g => Group(g, r => r.Usd, r => r.Events, r => r.Unpriced))
            .OrderByDescending(g => g.Usd).ThenBy(g => g.Key, StringComparer.Ordinal).ToList();
        List<OpenBetaEstimateGroup> byDay = raw
            .GroupBy(r => r.Day.ToString("yyyy-MM-dd"))
            .Select(g => Group(g, r => r.Usd, r => r.Events, r => r.Unpriced))
            .OrderBy(g => g.Key, StringComparer.Ordinal).ToList();

        decimal totalUsd = raw.Sum(r => r.Usd);
        return new OpenBetaMeterReading(
            new OpenBetaEstimate(RoundUsd(totalUsd), CreditsFor(totalUsd)),
            byProvider,
            byFeature,
            byDay,
            new OpenBetaUnpriced(raw.Sum(r => r.Unpriced), raw.Sum(r => r.Events)));
    }
}
