using ReelBolt.Shared.Data.Models;
using EntityTeamMessage = ReelBolt.Shared.Data.Models.TeamMessage;
using ReelBolt.Shared.Workflows.Team;
using ReelBolt.WorkflowEngine.Services.Billing;

namespace ReelBolt.WorkflowEngine.Execution.Team;

/// <summary>The holds an accepted extension needs. One hold per extend, at the figure the customer accepted; refusal is false, never a throw.</summary>
public interface ITeamExtensionHolds
{
    Task<bool> TryHoldAsync(long controlSequence, long millis, CancellationToken ct);

    /// <summary>Releases every hold as a refund (never a charge).</summary>
    Task ReleaseAllAsync(CancellationToken ct);
}

/// <summary>
/// Extension holds over <see cref="ICreditGate"/>. Each hold is keyed from the step result, the control row's sequence and the session attempt id,
/// so a session restarted after a crash takes a fresh live hold instead of reusing one the old session already released. A hold of 0 (billing off, nothing to quote) takes none.
/// </summary>
public sealed class CreditGateExtensionHolds(ICreditGate gate, WorkflowExecution execution, Guid stepResultId, ILogger? logger = null) : ITeamExtensionHolds
{
    private readonly List<Guid> _reservations = [];

    // A gate answers the same key with the SAME reservation even once it is released or settled, so a hold taken after a restart must not reuse the
    // key of one taken before it: each instance (each run of the session) keys its holds with its own attempt id and gets a live hold or a refusal.
    private readonly Guid _attempt = Guid.NewGuid();

    internal Guid KeyFor(long sequence) => HoldKey(stepResultId, sequence, _attempt);

    internal static Guid HoldKey(Guid stepResultId, long sequence, Guid attempt)
    {
        byte[] hash = System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes($"{stepResultId:N}:team-extend:{sequence}:{attempt:N}"));
        return new Guid(hash);
    }

    public async Task<bool> TryHoldAsync(long controlSequence, long millis, CancellationToken ct)
    {
        if (millis <= 0)
            return true;
        if (execution.OrganizationId == Guid.Empty)
            return false;
        try
        {
            CreditReservation r = await gate.ReserveAsync(
                execution.OrganizationId, execution.Id, KeyFor(controlSequence), millis, execution.ProjectId,
                CreditEntitlement.Rooms, attempt: 0, ct, overdraftBasisMillis: null, apiKeyId: execution.ApiKeyId);
            if (!r.Allowed)
                return false;
            if (r.ReservationId is { } id && !_reservations.Contains(id))
                _reservations.Add(id);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // A gate that cannot answer is no hold: the extension is refused, never granted for free.
            logger?.LogWarning(ex, "Team extension hold for execution {ExecutionId} failed; the extension is refused", execution.Id);
            return false;
        }
    }

    public async Task ReleaseAllAsync(CancellationToken ct)
    {
        foreach (Guid id in _reservations.ToList())
        {
            try
            {
                // A refund, never a settle: the extra turns are charged as part of the step's own metered total, and this hold only guarded the
                // balance (PlatformInternal charges nothing and gives the hold back).
                await gate.ReleaseAsync(id, FailureClass.PlatformInternal, 0, ct);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                logger?.LogWarning(ex, "Releasing a team extension hold failed for execution {ExecutionId}", execution.Id);
            }
        }

        _reservations.Clear();
    }
}

/// <summary>
/// The customer's channel into a session over S19's read-only <see cref="ITeamMessageReader"/>: filtered on organization, project and
/// execution there, read after a cursor, bounded per poll. Control rows are kept apart from messages. Everything a message says stays text.
/// </summary>
public sealed class TeamSteeringFeed(
    ITeamMessageReader reader, ITeamExtensionHolds? holds, Guid organizationId, Guid projectId, Guid executionId, bool canAsk) : ITeamSteering
{
    private const int PerPoll = 50;

    public bool CanAsk => canAsk;

    public async Task<TeamSteeringBatch> PollAsync(long messageCursor, long controlCursor, CancellationToken ct)
    {
        IReadOnlyList<TeamMessageView> messages = await reader.ReadMessagesAsync(organizationId, projectId, executionId, messageCursor, PerPoll, ct);
        IReadOnlyList<TeamControlView> controls = await reader.ReadControlsAsync(organizationId, projectId, executionId, controlCursor, PerPoll, ct);
        List<TeamDirection> directions = [];
        foreach (TeamMessageView m in messages)
        {
            // Direction and answer rows only; any other kind is ignored (the cursor still moves past it).
            if (m.Kind is EntityTeamMessage.DirectionKind or EntityTeamMessage.AnswerKind)
                directions.Add(new TeamDirection(m.Sequence, m.Kind == EntityTeamMessage.AnswerKind, m.Text));
        }

        List<TeamControl> parsed = [];
        foreach (TeamControlView c in controls)
        {
            TeamControlKind? kind = c.Control switch
            {
                // S19 stores the Stop here button as the "pause" control row; the word stays in the table, the customer sees "Stop here".
                EntityTeamMessage.PauseControl => TeamControlKind.Stop,
                EntityTeamMessage.FinishControl => TeamControlKind.Finish,
                EntityTeamMessage.ExtendControl => TeamControlKind.Extend,
                _ => null
            };
            if (kind is { } k)
                parsed.Add(new TeamControl(c.Sequence, k, c.ExtensionMillis));
        }

        long messageNext = messages.Count == 0 ? messageCursor : Math.Max(messageCursor, messages.Max(m => m.Sequence));
        long controlNext = controls.Count == 0 ? controlCursor : Math.Max(controlCursor, controls.Max(c => c.Sequence));
        return new TeamSteeringBatch(directions, parsed, messageNext, controlNext);
    }

    public Task<bool> TryHoldExtensionAsync(long controlSequence, long millis, CancellationToken ct) =>
        holds is null ? Task.FromResult(millis <= 0) : holds.TryHoldAsync(controlSequence, millis, ct);

    public Task ReleaseExtensionHoldsAsync(CancellationToken ct) => holds?.ReleaseAllAsync(ct) ?? Task.CompletedTask;
}
