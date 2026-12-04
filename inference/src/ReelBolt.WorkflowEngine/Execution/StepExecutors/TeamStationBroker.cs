using Microsoft.EntityFrameworkCore;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows.Team;
using ReelBolt.WorkflowEngine.Agents.Tools;
using ReelBolt.WorkflowEngine.Data;

namespace ReelBolt.WorkflowEngine.Execution.StepExecutors;

/// <summary>A committed station run: the station node, which use it was, and its output.</summary>
public sealed record StationRow(int StepOrder, int UseIndex, string Output, StepStatus Status = StepStatus.Completed);

/// <summary>
/// Station runs of one execution as step results keyed (stationStep, useIndex): <c>IterationNumber</c> is the use index. Resume and
/// Retry read the committed rows back and never buy a committed use again; the use counts come from these rows, not from memory.
/// </summary>
public interface IStationResultStore
{
    Task<IReadOnlyList<StationRow>> ListAsync(Guid executionId, IReadOnlyList<WorkflowStep> stations, CancellationToken ct);

    /// <summary>
    /// Writes a Running row BEFORE the buy, so a crash between the buy and the commit cannot buy the same use again.
    /// False when the database refused it as a second live row for the same use (unique index): nothing may be bought.
    /// </summary>
    Task<bool> BeginAsync(Guid executionId, WorkflowStep station, int useIndex, CancellationToken ct);

    /// <summary>Marks the use Failed (it stays counted as used).</summary>
    Task FailAsync(Guid executionId, WorkflowStep station, int useIndex, string? error, CancellationToken ct);

    /// <summary>Commits one use (Running to Completed); a duplicate (execution, step, use) is ignored, so a replayed commit buys nothing twice.</summary>
    Task CommitAsync(Guid executionId, WorkflowStep station, int useIndex, string output, long durationMs, CancellationToken ct);
}

/// <summary>EF store over <c>workflow_step_results</c>.</summary>
public sealed class EfStationResultStore(IServiceScopeFactory scopes) : IStationResultStore
{
    public async Task<IReadOnlyList<StationRow>> ListAsync(Guid executionId, IReadOnlyList<WorkflowStep> stations, CancellationToken ct)
    {
        if (stations.Count == 0)
            return [];
        Dictionary<Guid, int> orderById = stations.ToDictionary(s => s.Id, s => s.StepOrder);
        List<Guid> ids = [.. orderById.Keys];
        using IServiceScope scope = scopes.CreateScope();
        WorkflowEngineDbContext db = scope.ServiceProvider.GetRequiredService<WorkflowEngineDbContext>();
        var rows = await db.WorkflowStepResults.AsNoTracking()
            .Where(r => r.WorkflowExecutionId == executionId && ids.Contains(r.WorkflowStepId)
                && r.IterationNumber != null
                && (r.Status == StepStatus.Completed || r.Status == StepStatus.Running || r.Status == StepStatus.Failed))
            .Select(r => new { r.WorkflowStepId, r.IterationNumber, r.Output, r.Status })
            .ToListAsync(ct);
        return [.. rows.Select(r => new StationRow(orderById[r.WorkflowStepId], r.IterationNumber!.Value, r.Output, r.Status))];
    }

    private static bool IsUniqueViolation(DbUpdateException ex) => ex.InnerException is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.UniqueViolation };

    public async Task<bool> BeginAsync(Guid executionId, WorkflowStep station, int useIndex, CancellationToken ct)
    {
        using IServiceScope scope = scopes.CreateScope();
        WorkflowEngineDbContext db = scope.ServiceProvider.GetRequiredService<WorkflowEngineDbContext>();
        if (await db.WorkflowStepResults.AnyAsync(
                r => r.WorkflowExecutionId == executionId && r.WorkflowStepId == station.Id && r.IterationNumber == useIndex, ct))
            return false;
        db.WorkflowStepResults.Add(new WorkflowStepResult
        {
            Id = Guid.NewGuid(),
            WorkflowExecutionId = executionId,
            WorkflowStepId = station.Id,
            Output = "",
            Status = StepStatus.Running,
            IterationNumber = useIndex,
            StationUseIndex = useIndex,
            ExecutedAt = DateTime.UtcNow
        });
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            return false;
        }
    }

    public async Task FailAsync(Guid executionId, WorkflowStep station, int useIndex, string? error, CancellationToken ct)
    {
        using IServiceScope scope = scopes.CreateScope();
        WorkflowEngineDbContext db = scope.ServiceProvider.GetRequiredService<WorkflowEngineDbContext>();
        WorkflowStepResult? row = await db.WorkflowStepResults.FirstOrDefaultAsync(
            r => r.WorkflowExecutionId == executionId && r.WorkflowStepId == station.Id && r.IterationNumber == useIndex, ct);
        if (row is null || row.Status == StepStatus.Completed)
            return;
        row.Status = StepStatus.Failed;
        row.ErrorDetails = error;
        row.CompletedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
    }

    public async Task CommitAsync(Guid executionId, WorkflowStep station, int useIndex, string output, long durationMs, CancellationToken ct)
    {
        using IServiceScope scope = scopes.CreateScope();
        WorkflowEngineDbContext db = scope.ServiceProvider.GetRequiredService<WorkflowEngineDbContext>();
        WorkflowStepResult? row = await db.WorkflowStepResults.FirstOrDefaultAsync(
            r => r.WorkflowExecutionId == executionId && r.WorkflowStepId == station.Id && r.IterationNumber == useIndex, ct);
        if (row is { Status: StepStatus.Completed })
            return;
        if (row is null)
        {
            row = new WorkflowStepResult
            {
                Id = Guid.NewGuid(),
                WorkflowExecutionId = executionId,
                WorkflowStepId = station.Id,
                IterationNumber = useIndex,
                StationUseIndex = useIndex
            };
            db.WorkflowStepResults.Add(row);
        }

        row.Output = output;
        row.Status = StepStatus.Completed;
        row.DurationMs = durationMs;
        row.ExecutedAt = DateTime.UtcNow;
        row.CompletedAt = DateTime.UtcNow;
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            // A duplicate commit of the same use: the live row is already there, nothing more to write.
        }
    }
}

/// <summary>
/// Runs the stations of one whole-workflow team session: the fixed analysis before turn 1, a requested station inside a turn, the
/// final render after the close. A station always runs with its node's own saved config (the node is passed through untouched), and a
/// request carries a step word and a reason only. Station spend is tracked apart so it never counts against the members' ceiling.
/// </summary>
public sealed class TeamStationBroker(
    StepExecutionContext team, TeamWorkflowPlan plan, TeamStationLedger ledger, IReadOnlyList<IStepExecutor> executors,
    IStationResultStore store, Func<WorkflowStep, CancellationToken, Task>? planGate = null,
    Func<(long Millis, int Unpriced)?>? spendProbe = null, ILogger? logger = null,
    IReadOnlyDictionary<int, long>? stationHoldMillis = null, Func<CancellationToken, Task<bool>>? holdsLease = null)
{
    private const int MaxOutputChars = 1200;
    private readonly Func<(long Millis, int Unpriced)?> _probe = spendProbe ?? TeamTurnRunner.ReadSpend;
    private readonly SemaphoreSlim _one = new(1, 1);

    /// <summary>Credits (millis) the stations spent so far this session; the turn runner subtracts it from a member turn's delta.</summary>
    public long StationSpendMillis { get; private set; }

    public TeamWorkflowPlan Plan => plan;

    public TeamStationLedger Ledger => ledger;

    public string? LabelOf(TeamStation s) => team.AllSteps.FirstOrDefault(x => x.StepOrder == s.StepOrder)?.Label;

    public string NameOf(TeamStation s) => LabelOf(s) is { Length: > 0 } l ? l : s.Id;

    public string? NameOf(string? step) => Find(step) is { } s ? NameOf(s) : null;

    public long? HoldMillisOf(TeamStation s) =>
        stationHoldMillis is not null && stationHoldMillis.TryGetValue(s.StepOrder, out long millis) ? millis : null;

    private TeamStation? Find(string? step) => ledger.Find(step, LabelOf);

    /// <summary>A member's request. A refusal is an answer, never an exception, and costs nothing.</summary>
    public async Task<TeamStationAnswer> RequestAsync(string step, string reason, CancellationToken ct)
    {
        await _one.WaitAsync(ct);
        try
        {
            TeamStationDecision d = ledger.Decide(step, reason, LabelOf);
            if (!d.Granted)
                return new TeamStationAnswer(false, d.Refusal, null, 0, d.Allowed, false,
                    NameOf(step), ledger.Find(step, LabelOf)?.Uses ?? 0);
            return await RunAsync(d.Station!, d.UseIndex, d.Allowed, ct);
        }
        finally
        {
            _one.Release();
        }
    }

    /// <summary>The analysis stations the roster needs, before the first turn. A committed row is reused, never bought again.</summary>
    public async Task<string?> RunFixedBeforeAsync(CancellationToken ct)
    {
        foreach (TeamStation s in plan.FixedBefore)
            if (await RunFixedAsync(s, ct) is { } failed)
                return failed;
        return null;
    }

    /// <summary>The final render, after the session closes. Neither this nor the analysis is the lead's choice.</summary>
    public async Task<string?> RunFinalRenderAsync(CancellationToken ct)
    {
        foreach (TeamStation s in plan.FinalRenders)
            if (await RunFixedAsync(s, ct) is { } failed)
                return failed;
        return null;
    }

    /// <summary>Null when the fixed station ran (or was already committed), else the reason: the step must fail, never go on without it.</summary>
    private async Task<string?> RunFixedAsync(TeamStation s, CancellationToken ct)
    {
        await _one.WaitAsync(ct);
        try
        {
            TeamStationAnswer a = await RunAsync(s, 0, [], ct);
            if (a.Ok)
                return null;
            logger?.LogWarning("Fixed station {Station} did not run: {Error}", s.Id, a.Error);
            return $"FIXED_STATION_FAILED: {s.Id} ({s.Type}) {a.Error}";
        }
        finally
        {
            _one.Release();
        }
    }

    private async Task<TeamStationAnswer> RunAsync(TeamStation station, int useIndex, IReadOnlyList<string> allowed, CancellationToken ct)
    {
        string name = NameOf(station);
        if (ledger.IsCommitted(station.StepOrder, useIndex))
        {
            // A committed use is read back and never bought again (Resume, Retry).
            string? kept = _rows.FirstOrDefault(r => r.StepOrder == station.StepOrder && r.UseIndex == useIndex)?.Output;
            return new TeamStationAnswer(true, null, Clip(kept), useIndex, allowed, true, name, station.Uses);
        }

        WorkflowStep? node = team.AllSteps.FirstOrDefault(s => s.StepOrder == station.StepOrder);
        IStepExecutor? executor = node is null ? null : executors.FirstOrDefault(e => e.StepType == node.StepType);
        if (node is null || executor is null)
            return new TeamStationAnswer(false, TeamStationRefusal.UnknownStation, null, 0, allowed, false, name, station.Uses);
        try
        {
            if (planGate is not null)
                await planGate(node, ct);
        }
        catch (InvalidOperationException)
        {
            // The org's plan does not include this station: refused before anything runs or is charged.
            return new TeamStationAnswer(false, "plan_does_not_allow", null, 0, allowed, false, name, station.Uses);
        }

        // A paid station that has no hold would run unpriced: refused, with nothing run or charged.
        if (TeamWorkflow.IsPaidStation(station.Type) && stationHoldMillis is not null
            && (!stationHoldMillis.TryGetValue(station.StepOrder, out long held) || held <= 0))
            return new TeamStationAnswer(false, TeamStationRefusal.Unpriced, null, 0, allowed, false, name, station.Uses);

        // The engine checks lease_owner = self before every reserve, settle and submit; a station buy is one too. A run this instance no
        // longer owns buys nothing and writes no row.
        if (holdsLease is not null && !await holdsLease(ct))
            return new TeamStationAnswer(false, "lease_lost", null, 0, allowed, false, name, station.Uses);

        ledger.BeginAttempt(station.StepOrder, useIndex);
        // The Running row is written BEFORE the buy: a crash between the buy and the commit leaves a counted use, never a free one.
        if (!await store.BeginAsync(team.Execution.Id, node, useIndex, ct))
            return new TeamStationAnswer(false, TeamStationRefusal.AlreadyUsed, null, useIndex, allowed, false, name, station.Uses);
        (long Millis, int Unpriced)? before = _probe();
        StepExecutionResult result = await executor.ExecuteAsync(new StepExecutionContext
        {
            Execution = team.Execution,
            Step = node,
            AllSteps = team.AllSteps,
            AccumulatedOutput = team.AccumulatedOutput,
            CurrentStepIndex = Math.Max(0, team.AllSteps.FindIndex(s => s.StepOrder == node.StepOrder)),
            IterationCount = useIndex,
            CorrelationId = team.CorrelationId,
            CancellationToken = ct,
            StepOutputHistory = team.StepOutputHistory,
            UserRequest = team.UserRequest,
            StepResultId = team.StepResultId
        });
        (long Millis, int Unpriced)? after = _probe();
        if (before is not null && after is not null)
            StationSpendMillis += Math.Max(0, after.Value.Millis - before.Value.Millis);
        if (result.Status != StepStatus.Completed)
        {
            logger?.LogWarning("Station {Station} use {Use} failed: {Error}", station.Id, useIndex, result.ErrorDetails);
            await store.FailAsync(team.Execution.Id, node, useIndex, result.ErrorDetails, ct);
            return new TeamStationAnswer(false, "station_failed", null, useIndex, allowed, false, name, station.Uses);
        }

        await store.CommitAsync(team.Execution.Id, node, useIndex, result.Output ?? "", result.DurationMs, ct);
        ledger.Commit(station.StepOrder, useIndex);
        _rows.RemoveAll(r => r.StepOrder == station.StepOrder && r.UseIndex == useIndex);
        _rows.Add(new StationRow(station.StepOrder, useIndex, result.Output ?? ""));
        return new TeamStationAnswer(true, null, Clip(result.Output), useIndex, allowed, false, name, station.Uses);
    }

    private readonly List<StationRow> _rows = [];

    /// <summary>Loads the committed rows so a Resume sees the same counts and outputs.</summary>
    public void Seed(IEnumerable<StationRow> committed) => _rows.AddRange(committed);

    private static string? Clip(string? text) =>
        string.IsNullOrEmpty(text) ? null : text.Length <= MaxOutputChars ? text : text[..MaxOutputChars];
}
