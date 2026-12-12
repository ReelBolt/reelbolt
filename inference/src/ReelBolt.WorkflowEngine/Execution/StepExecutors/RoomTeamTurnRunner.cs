using Microsoft.Extensions.AI;
using ReelBolt.Shared.Workflows.RunTimeline.Tools;
using ReelBolt.Shared.Workflows.Team;
using ReelBolt.WorkflowEngine.Agents.Rooms;
using ReelBolt.WorkflowEngine.Agents.Tools;

namespace ReelBolt.WorkflowEngine.Execution.StepExecutors;

/// <summary>
/// The <see cref="ITeamTurnRunner"/> of a room run as a team of one craft (see <see cref="RoomTeamPlan"/>). The director is the lead:
/// its Open turn states the plan and consults each persona seat (an ask, read-only, no write tools), its Close turn ends the
/// session. The transcript it leaves is what the room's existing synthesis turns into the structured decision, so the render plan and
/// FallbackToSolo* are unchanged. The model calls themselves are delegates the room executor supplies, built from the same
/// seat agents, charters and sampling options the group-chat room uses.
/// </summary>
public sealed class RoomTeamTurnRunner(
    Func<TeamTurnKind, IReadOnlyList<ChatMessage>, CancellationToken, Task<RoomTurnResult>> directorTurn,
    Func<int, string, IReadOnlyList<ChatMessage>, CancellationToken, Task<RoomTurnResult>> askSeat,
    Func<RoomTurnResult, Task>? onTurn = null,
    Func<(long Millis, int Unpriced)?>? spendProbe = null,
    bool metered = false,
    long? ceilingMillis = null,
    long askWorstMillis = 0) : ITeamTurnRunner
{
    public const string AskQuestion = "Give your view on this task from your own role, in a few sentences, for the director's decision.";

    private readonly List<ChatMessage> _transcript = [];
    private readonly List<RoomTurnResult> _turns = [];
    private long _revision;
    private long? _baselineMillis;
    private long _maxAskMillis;

    /// <summary>The conversation so far, in speaking order: what the room's synthesis reads.</summary>
    public IReadOnlyList<ChatMessage> Transcript => _transcript;

    /// <summary>Every turn, in speaking order, with its seat name and token usage.</summary>
    public IReadOnlyList<RoomTurnResult> Turns => _turns;

    public async Task<TeamTurnOutcome> RunTurnAsync(TeamNextTurn turn, ITeamSession session, CancellationToken ct)
    {
        (long Millis, int Unpriced)? before = spendProbe?.Invoke();
        if (metered && before is not null)
            _baselineMillis ??= before.Value.Millis;
        RoomTurnResult directorResult = await directorTurn(turn.Kind, _transcript, ct);
        await RecordAsync(directorResult);

        if (turn.Kind == TeamTurnKind.Open)
        {
            foreach (TeamSeat adviser in session.Roster.Advisers)
            {
                if (!session.TryTakeAsk())
                    break;
                await session.AskAsync(adviser, AskQuestion, ct);
            }
        }
        else if (turn.Kind == TeamTurnKind.Close)
        {
            session.DeclareDone("The director closed the room.");
        }

        // Metered against the step's hold when it has one: the cost is the metering scope's delta over the whole turn (the asks run
        // inside it). No scope, or unpriced platform usage during the turn, means the cost is unknown and the session closes
        // (fail closed). A step with no hold has nothing to meter against and reports 0.
        if (!metered)
            return new TeamTurnOutcome(0, ++_revision);
        (long Millis, int Unpriced)? after = spendProbe?.Invoke();
        bool measured = before is not null && after is not null && after.Value.Unpriced == before.Value.Unpriced;
        long spent = measured ? Math.Max(0, after!.Value.Millis - before!.Value.Millis) : 0;
        return new TeamTurnOutcome(spent, ++_revision, null, measured);
    }

    public async Task<string?> AskAsync(TeamSeat seat, string question, ITeamSession session, CancellationToken ct)
    {
        int index = seat.StepOrder - RoomTeamPlan.FirstSeatOrder;
        if (index < 0)
            return null;
        // The remaining budget is checked before each ask: an ask that the ceiling could not cover (at the dearest ask measured so far,
        // else the call's share of the hold) is skipped, never started. An unreadable meter skips it too (fail closed).
        (long Millis, int Unpriced)? before = null;
        if (metered && ceilingMillis is { } ceiling)
        {
            before = spendProbe?.Invoke();
            if (before is null)
                return null;
            _baselineMillis ??= before.Value.Millis;
            long remaining = ceiling - (before.Value.Millis - _baselineMillis.Value);
            if (remaining < Math.Max(askWorstMillis, _maxAskMillis))
                return null;
        }

        // An asked seat has no team tools and no timeline host: it cannot ask back and it writes nothing.
        RoomTurnResult result;
        using (TimelineStepAmbient.Suspend())
        using (TeamSessionAmbient.Suspend())
            result = await askSeat(index, question, _transcript, ct);
        if (before is not null && spendProbe?.Invoke() is { } after)
            _maxAskMillis = Math.Max(_maxAskMillis, Math.Max(0, after.Millis - before.Value.Millis));
        await RecordAsync(result);
        return result.IsError ? null : result.Text;
    }

    public Task<TeamChecks> CheckAsync(bool renderPreview, CancellationToken ct) => Task.FromResult(new TeamChecks(false, false, false));

    public Task<bool> RestoreRevisionAsync(long revision, IReadOnlyList<TeamTurnRecord> records, CancellationToken ct) => Task.FromResult(true);

    public Task CommitTurnRecordAsync(TeamTurnRecord record, CancellationToken ct) => Task.CompletedTask;

    private async Task RecordAsync(RoomTurnResult result)
    {
        _turns.Add(result);
        _transcript.Add(new ChatMessage(ChatRole.Assistant, result.Text) { AuthorName = result.SeatName });
        if (onTurn is not null)
            await onTurn(result);
    }
}
