using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ReelBolt.Shared.Billing;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Metering;
using ReelBolt.WorkflowEngine.Data;
using ReelBolt.WorkflowEngine.Observability;

namespace ReelBolt.WorkflowEngine.Execution.Guardrails;

/// <summary>Which screener a model call belongs to; each has its own daily count.</summary>
public enum ScreenerSurface
{
    ToolCall,
    Span,
}

/// <summary>
/// Decides whether the screeners may spend one more model call for an organization today.
/// </summary>
public interface IScreenerCallBudget
{
    /// <summary>
    /// True when the model call may go ahead. False only when the organization has reached its
    /// configured daily cap; the caller then skips the model check and allows.
    /// </summary>
    Task<bool> TryAdmitAsync(ScreenerSurface surface, Guid? organizationId, CancellationToken ct);

    /// <summary>
    /// Tags the usage events of the screener's model call with the screener's own source so the cap counts them, keeping the caller's scope.
    /// A no-op while the cap is off, so today's attribution is untouched.
    /// </summary>
    IDisposable BeginScreeningScope(ScreenerSurface surface);
}

/// <summary>
/// Per-organization, per-UTC-day cap on the screeners' model calls, counted from the organization's
/// own screener-tagged usage events and cached briefly in process.
/// </summary>
public sealed class ScreenerCallBudget : IScreenerCallBudget
{
    public const string CapReachedCode = "SCREENER_CAP_REACHED";

    internal static readonly TimeSpan RefreshAfter = TimeSpan.FromSeconds(30);

    private static readonly Meter Meter = new(ReelBoltDiagnostics.ServiceName);

    private static readonly Counter<long> Skipped = Meter.CreateCounter<long>(
        "reelbolt.guardrails.screener_cap_reached",
        "calls",
        "Screener model calls skipped because the organization reached its daily cap");

    private readonly IDbContextFactory<WorkflowEngineDbContext> _factory;
    private readonly GuardrailConfig _config;
    private readonly TimeProvider _time;
    private readonly ILogger<ScreenerCallBudget> _logger;
    private readonly ConcurrentDictionary<(Guid Organization, ScreenerSurface Surface), DayCount> _counts = new();

    public ScreenerCallBudget(
        IDbContextFactory<WorkflowEngineDbContext> factory,
        IOptions<GuardrailConfig> options,
        ILogger<ScreenerCallBudget> logger,
        TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(options);

        _factory = factory ?? throw new ArgumentNullException(nameof(factory));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _time = time ?? TimeProvider.System;
        _config = options.Value;
    }

    public async Task<bool> TryAdmitAsync(ScreenerSurface surface, Guid? organizationId, CancellationToken ct)
    {
        int cap = _config.Screener.MaxModelCallsPerOrganizationPerDay;
        if (cap <= 0 || organizationId is not Guid org)
            return true;

        DateTimeOffset now = _time.GetUtcNow();
        DateTime dayStart = OpenBetaQuota.DayStart(now.UtcDateTime);

        DayCount entry = _counts.GetOrAdd((org, surface), _ => new DayCount());

        try
        {
            await entry.Gate.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return true;
        }

        try
        {
            if (entry.Day != dayStart || now - entry.LoadedAt >= RefreshAfter)
            {
                int recorded = await CountAsync(org, surface, dayStart, ct).ConfigureAwait(false);
                if (entry.Day != dayStart)
                    entry.Admitted = 0;

                entry.Used = Math.Max(recorded, entry.Admitted);
                entry.Day = dayStart;
                entry.LoadedAt = now;
            }

            if (entry.Used >= cap)
            {
                Skipped.Add(1);
                _logger.LogWarning(
                    "{Code}: organization {OrganizationId} reached its daily cap of {Cap} {Surface} screener model calls; the model check is skipped and the call is allowed",
                    CapReachedCode,
                    org,
                    cap,
                    surface);
                return false;
            }

            entry.Used++;
            entry.Admitted++;
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Counting screener model calls for organization {OrganizationId} failed; not applying the cap", org);
            return true;
        }
        finally
        {
            entry.Gate.Release();
        }
    }

    public IDisposable BeginScreeningScope(ScreenerSurface surface)
    {
        UsageScopeState? current = UsageScope.Current;
        if (_config.Screener.MaxModelCallsPerOrganizationPerDay <= 0 || current?.OrganizationId is null)
            return NoScope.Instance;

        return UsageScope.OverrideSource(SourceOf(surface));
    }

    private static UsageSource SourceOf(ScreenerSurface surface) =>
        surface == ScreenerSurface.Span ? UsageSource.GuardrailSpanScreening : UsageSource.GuardrailScreening;

    private sealed class NoScope : IDisposable
    {
        public static readonly NoScope Instance = new();

        public void Dispose()
        {
        }
    }

    private async Task<int> CountAsync(Guid organizationId, ScreenerSurface surface, DateTime dayStart, CancellationToken ct)
    {
        await using WorkflowEngineDbContext db = await _factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        UsageSource source = SourceOf(surface);
        return await db.UsageEvents
            .AsNoTracking()
            .CountAsync(
                e => e.OrganizationId == organizationId
                    && e.OccurredAt >= dayStart
                    && e.Kind == UsageKind.LlmInputTokens
                    && e.Source == source,
                ct)
            .ConfigureAwait(false);
    }

    private sealed class DayCount
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);

        public DateTime Day { get; set; }

        public DateTimeOffset LoadedAt { get; set; }

        public int Used { get; set; }

        public int Admitted { get; set; }
    }
}
