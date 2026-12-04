using ReelBolt.Shared.IntegrationEvents;
using ReelBolt.Shared.Workflows.Team;
using ReelBolt.WorkflowEngine.Agents.Tools;

namespace ReelBolt.WorkflowEngine.Execution.StepExecutors;

/// <summary>One committed turn of the session: what a Resume replays to rebuild the scheduler state and the board.</summary>
public sealed record TeamTurnRecord(
    int StepOrder, TeamTurnKind Kind, long SpentMillis, long Revision, int? Score, bool FactsFailed, string BoardJson, bool LeadDeclared,
    bool Unmeasured = false, int Asks = 0, Guid TurnId = default,
    long MessageCursor = 0, long ControlCursor = 0, long ExtensionMillis = 0, int Extensions = 0, string ExtensionHolds = "");

/// <summary>What one member turn did, reported by the runner.</summary>
/// <param name="Measured">False when the turn's spend (an ask included) could not be measured; the session then closes at the best revision.</param>
/// <param name="TurnId">The step-result id the turn's batches were written under (what a restore supersedes).</param>
/// <param name="OverBudget">The turn cost more than its seat's hold: the session ends cleanly at the best revision (nothing more is started on a hold that was passed).</param>
public sealed record TeamTurnOutcome(long SpentMillis, long Revision, int? Score = null, bool Measured = true, Guid TurnId = default, bool OverBudget = false);

/// <summary>The free facts of layer 1, read after a turn.</summary>
public sealed record TeamChecks(bool CheckTimelineErrors, bool RenderProblem, bool ModerationBlocked);

/// <summary>
/// The seam to the real work: running one member's agent turn (a batch record in amend mode on the run timeline, C1), the
/// read-only ask, the preview and free checks, restoring a revision, and persisting the turn record. The executor owns the loop;
/// the runner owns the model and the timeline.
/// </summary>
public interface ITeamTurnRunner
{
    /// <summary>The seat of a turn that started and never committed (a crash mid-turn), or null. Its worst case counts as spent on a Resume.</summary>
    Task<int?> PendingStartedSeatAsync(int turnNumber, CancellationToken ct) => Task.FromResult<int?>(null);

    /// <summary>
    /// Whether a render of the clean revision <paramref name="revision"/> (or the latest render of any clean revision) exists. "Stop here" ends
    /// the run on one; with none it fails as UserCancelled (the customer chose to stop, so the spend is kept and settled). No render is made during a session yet, so the default answers false.
    /// </summary>
    Task<bool> HasRenderForCleanRevisionAsync(long? revision, CancellationToken ct) => Task.FromResult(false);

    /// <summary>
    /// Takes back what a turn that started and never committed left on the timeline (its batches), found by the turn's marker (execution, team step,
    /// turn number) and not by the step-result row, which a Resume replaces. Run before the resumed turn starts. False when the supersede was refused.
    /// </summary>
    Task<bool> DiscardCrashedTurnAsync(int turnNumber, CancellationToken ct) => Task.FromResult(true);

    Task<TeamTurnOutcome> RunTurnAsync(TeamNextTurn turn, ITeamSession session, CancellationToken ct);

    Task<string?> AskAsync(TeamSeat seat, string question, ITeamSession session, CancellationToken ct);

    /// <summary>Renders a preview (when asked) and runs the free checks on the head revision.</summary>
    Task<TeamChecks> CheckAsync(bool renderPreview, CancellationToken ct);

    /// <summary>
    /// Rolls the timeline back to <paramref name="revision"/> by superseding the later turns in <paramref name="records"/> (newest first, by
    /// each record's own <see cref="TeamTurnRecord.TurnId"/>, skipping turns that wrote nothing). False when any supersede was refused.
    /// </summary>
    Task<bool> RestoreRevisionAsync(long revision, IReadOnlyList<TeamTurnRecord> records, CancellationToken ct);

    Task CommitTurnRecordAsync(TeamTurnRecord record, CancellationToken ct);
}

/// <summary>How the session ended. Every ending leaves the run <c>Passed</c>: the session never fails a run for not converging.</summary>
/// <param name="CustomerCause">The layer-1 failure that left no clean revision came from the customer's own content (a moderation block), not from our checks.</param>
public sealed record TeamSessionResult(
    TeamVerdict Verdict, string Reason, long? BestRevision, IReadOnlyList<TeamNote> OpenNotes, int TurnsRun, bool CustomerCause = false);

/// <summary>
/// The team session loop: ask the scheduler, run the turn, commit its record, apply the done rule. Resumes from the committed turn
/// records (same state, same board), so a Resume never repeats a turn. A bound restores the best-scoring revision.
/// </summary>
public sealed class TeamSessionRunner(
    TeamStepConfig cfg, TeamRoster roster, ITeamTurnRunner runner, Action<WorkflowTeamEventKind, string, string?>? publish = null,
    IReadOnlyDictionary<int, long>? seatWorstMillis = null, ITeamSteering? steering = null, long? heldMillis = null,
    Microsoft.Extensions.Logging.ILogger? logger = null, TeamStationBroker? stations = null)
{
    private bool moderationSeen;

    public async Task<TeamSessionResult> RunAsync(IReadOnlyList<TeamTurnRecord> committed, CancellationToken ct)
    {
        try
        {
            return await RunCoreAsync(committed, ct);
        }
        finally
        {
            // The charge of an extension is the step's own metered total; its hold is only a guard and is settled whatever way the session ends.
            if (steering is not null)
                await steering.ReleaseExtensionHoldsAsync(CancellationToken.None);
        }
    }

    private async Task<TeamSessionResult> RunCoreAsync(IReadOnlyList<TeamTurnRecord> committed, CancellationToken ct)
    {
        // The session's live bounds: the template's, plus what the customer's accepted extensions bought. Rebuilt whenever one is applied.
        TeamStepConfig live = cfg;
        long messageCursor = 0, controlCursor = 0, extensionMillis = 0;
        int extensions = 0;
        // The extensions this session has applied (sequence, amount): what the turn records keep, and what a Resume re-takes one by one.
        List<(long Sequence, long Millis)> applied = [];
        TeamStepConfig Extended() => cfg with
        {
            SessionCeilingMillis = cfg.SessionCeilingMillis + extensionMillis,
            MaxTurns = cfg.MaxTurns + extensions * cfg.ExtensionTurns,
            // The extra turns an extension buys can go to any seat; the session's total (MaxTurns) is what bounds the spend.
            MaxTurnsPerMember = cfg.MaxTurnsPerMember + extensions * cfg.ExtensionTurns
        };

        TeamSessionState state = new() { HoldMillis = heldMillis };
        moderationSeen = false;
        if (seatWorstMillis is not null)
            foreach ((int seat, long worst) in seatWorstMillis)
                state.SeatWorstMillis[seat] = worst;
        // An unreadable board on a Resume ends the session: guessing an empty one would forget the notes and hand-offs the team had.
        if (!TeamBoard.TryFromJson(committed.Count > 0 ? committed[^1].BoardJson : null, out TeamBoard board))
            return new TeamSessionResult(TeamVerdict.ClosedAtBest, "board_unreadable", committed.Count > 0 ? committed[^1].Revision : null, [], committed.Count);
        List<TeamTurnRecord> records = [.. committed];
        int? lastScore = null;
        bool stopped = false;
        foreach (TeamTurnRecord r in committed)
        {
            // A control record only carries cursors: it is no turn, and it has no spend or score.
            messageCursor = Math.Max(messageCursor, r.MessageCursor);
            controlCursor = Math.Max(controlCursor, r.ControlCursor);
            if (r.Kind.IsControlRecord())
            {
                if (r.Kind == TeamTurnKind.Stop)
                    stopped = true;
                else if (r.Kind == TeamTurnKind.Finish)
                    state.FinishNow = true;
                continue;
            }
            state.RecordTurn(r.StepOrder, r.Kind);
            state.SpentMillis += r.SpentMillis;
            state.MaxObservedTurnMillis = Math.Max(state.MaxObservedTurnMillis, r.SpentMillis);
            state.PreviewsUsed += r.Kind == TeamTurnKind.Review ? 1 : 0;
            state.Asks = Math.Max(state.Asks, r.Asks);
            lastScore = r.Score ?? lastScore;
            if (r.Kind == TeamTurnKind.Open)
                ApplyPlan(board, state);
            // LeadDeclared on a record means the declaration was ACCEPTED: a refused one is not a close, so a Resume goes on as the live run did.
            if (r.LeadDeclared)
                state.LeadClosed = true;
        }

        if (stopped)
            return await FinishAsync("stopped_here", state, board, records, ct);

        // The holds of the run before the restart are already released (its own end, or the sweeper): a held extension is never counted from the
        // record alone. Each one is taken again through the gate at its amount; one the gate refuses is dropped (no ceiling raise) and said so.
        if (steering is not null && committed.Count > 0)
        {
            foreach ((long sequence, long millis) in TeamExtensionEntries.Parse(committed[^1].ExtensionHolds))
            {
                if (await steering.TryHoldExtensionAsync(sequence, millis, ct))
                {
                    applied.Add((sequence, millis));
                    extensionMillis += millis;
                    extensions++;
                    if (state.HoldMillis is { } resumedHold)
                        state.HoldMillis = resumedHold + millis;
                }
                else
                {
                    board.Post("engine", "An extension from before the restart could not be held again and was dropped.");
                    publish?.Invoke(WorkflowTeamEventKind.Board, "An extension from before the restart could not be held again and was dropped.", "engine");
                }
            }
        }

        live = Extended();
        // A turn that started and never committed (the process died inside it) cost something nobody measured: count its seat's worst case.
        if (await runner.PendingStartedSeatAsync(records.Count + 1, ct) is { } pending)
        {
            // Its batches are still on the timeline: they go before the turn runs again, so the film does not keep a half-done turn.
            if (!await runner.DiscardCrashedTurnAsync(records.Count + 1, ct))
                return await FinishAsync("crashed_turn_not_discarded", state, board, records, ct);
            long highest = Math.Max(state.SeatWorstMillis.Values.DefaultIfEmpty(0).Max(), state.MaxObservedTurnMillis);
            state.SpentMillis += state.SeatWorstMillis.TryGetValue(pending, out long w) && w > 0 ? w : highest;
        }

        // A turn whose cost was never measured is not counted against the ceiling: a Resume fails closed on it.
        if (committed.Count > 0 && committed[^1].Unmeasured)
            return await FinishAsync("spend_unmeasured", state, board, records, ct);

        // A Stop or Finish ends the session without a turn: a control record keeps the cursors (and the extensions applied) so a Resume starts from there.
        async Task SaveCursorsAsync(TeamTurnKind appliedControl)
        {
            // A control record never decides anything: it points at the head of the last real turn and carries no score and no facts.
            long head = records.LastOrDefault(r => !r.Kind.IsControlRecord())?.Revision ?? 0;
            TeamTurnRecord control = new(
                roster.Lead.StepOrder, appliedControl, 0, head, null, false, board.ToJson(), false, false, state.Asks, Guid.Empty,
                messageCursor, controlCursor, extensionMillis, extensions, TeamExtensionEntries.Format(applied));
            await runner.CommitTurnRecordAsync(control, ct);
            records.Add(control);
        }

        while (true)
        {
            // The customer's channel, read at every turn boundary (never mid-turn). Messages are text for the lead; controls are applied
            // here by the engine and nowhere else: a message can never grant a tool, raise a cap or add a hold.
            if (steering is not null)
            {
                TeamSteeringBatch batch;
                try
                {
                    batch = await steering.PollAsync(messageCursor, controlCursor, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
                {
                    // The customer's channel failing does not end the step: this turn runs without it, and the next boundary reads again.
                    logger?.LogWarning(ex, "Reading the team's customer messages failed; the turn goes on without them");
                    batch = TeamSteeringBatch.Empty(messageCursor, controlCursor);
                }

                // Directions are taken in order. One that does not fit on the board stops the reading there and the cursor stays before it, so it
                // is read again next turn instead of being skipped for good.
                long taken = messageCursor;
                foreach (TeamDirection d in batch.Directions)
                {
                    if (!board.HasRoomForCustomerNote)
                        break;
                    if (board.AddCustomerNote(roster.Lead.Role, d.IsAnswer, d.Text) is not null)
                        publish?.Invoke(WorkflowTeamEventKind.DirectionAck, d.IsAnswer ? "Your answer reached the team." : "Your message reached the team.", "engine");
                    taken = Math.Max(taken, d.Sequence);
                }

                messageCursor = batch.Directions.Count > 0 && taken < batch.Directions[^1].Sequence ? taken : Math.Max(messageCursor, batch.MessageCursor);
                foreach (TeamControl c in batch.Controls)
                {
                    switch (c.Kind)
                    {
                        case TeamControlKind.Finish:
                            state.FinishNow = true;
                            controlCursor = Math.Max(controlCursor, c.Sequence);
                            await SaveCursorsAsync(TeamTurnKind.Finish);
                            break;
                        case TeamControlKind.Stop:
                            publish?.Invoke(WorkflowTeamEventKind.Board, "Stopped here: the team closed at the best version so far.", "engine");
                            // The cursor is saved before the session ends, so a Resume (after a failed stop, say) does not apply this Stop again at once.
                            controlCursor = Math.Max(controlCursor, c.Sequence);
                            await SaveCursorsAsync(TeamTurnKind.Stop);
                            return await FinishAsync("stopped_here", state, board, records, ct);
                        case TeamControlKind.Extend:
                            // The hold is the amount the customer accepted, never more: it is clamped to what the engine itself would quote for
                            // one extension (the extension turns at the dearest seat's hold), so a row can not ask for a bigger hold than the quote.
                            long ms = Math.Max(0, c.ExtensionMillis ?? 0);
                            bool extendable = true;
                            if (MaxExtensionMillis(cfg, state) is { } quoted)
                            {
                                if (c.ExtensionMillis is not > 0)
                                    extendable = false;
                                else
                                    ms = Math.Min(ms, quoted);
                            }
                            else if (ms > 0)
                                extendable = false; // the engine has no quote (no seat is priced): a priced extension is refused, as a refusing gate is
                            if (extendable && await steering.TryHoldExtensionAsync(c.Sequence, ms, ct))
                            {
                                extensionMillis += ms;
                                extensions++;
                                applied.Add((c.Sequence, ms));
                                live = Extended();
                                // The extension's own hold joins the session's: turns are checked against what is actually reserved.
                                if (state.HoldMillis is { } held)
                                    state.HoldMillis = held + ms;
                                publish?.Invoke(WorkflowTeamEventKind.Board, "The session was extended.", "engine");
                            }
                            else
                            {
                                // Fail closed: no hold, no extension; the session goes on inside its old bounds and says so.
                                board.Post("engine", "An extension could not be held and was ignored.");
                                publish?.Invoke(WorkflowTeamEventKind.Board, "An extension could not be held and was ignored.", "engine");
                            }

                            break;
                    }
                }

                controlCursor = Math.Max(controlCursor, batch.ControlCursor);
            }

            TeamNextTurn next = TeamScheduler.Next(live, roster, board, state);
            if (next.Kind == TeamTurnKind.End)
            {
                // A resumed session whose declaration was already accepted is done, not closed at a bound.
                if (next.EndReason == "lead_done")
                    return new TeamSessionResult(TeamVerdict.Done, "done", records.LastOrDefault(r => !r.Kind.IsControlRecord())?.Revision, [.. board.OpenNotes], state.TotalTurns);
                return await FinishAsync(next.EndReason ?? "bound", state, board, records, ct);
            }

            bool factsFailed = false;
            if (next.PreviewFirst)
            {
                TeamChecks checks = await runner.CheckAsync(true, ct);
                state.PreviewsUsed++;
                factsFailed = checks.CheckTimelineErrors || checks.RenderProblem || checks.ModerationBlocked;
                moderationSeen |= checks.ModerationBlocked;
            }

            TeamSeat self = roster.Lead.StepOrder == next.StepOrder
                ? roster.Lead
                : roster.Members.Concat(roster.Reviewer is null ? [] : [roster.Reviewer]).First(s => s.StepOrder == next.StepOrder);
            TurnSession session = stations is null
                ? new TurnSession(runner, board, roster, self, state, live, publish, steering?.CanAsk == true)
                : new StationTurnSession(runner, board, roster, self, state, live, publish, steering?.CanAsk == true, stations);
            TeamTurnOutcome outcome;
            using (TeamSessionAmbient.Enter(session))
                outcome = await runner.RunTurnAsync(next, session, ct);

            state.RecordTurn(self.StepOrder, next.Kind);
            state.SpentMillis += outcome.SpentMillis;
            state.MaxObservedTurnMillis = Math.Max(state.MaxObservedTurnMillis, outcome.SpentMillis);
            if (next.Kind == TeamTurnKind.Open)
                ApplyPlan(board, state);
            // The lead has read the customer's notes: what it makes of them is in the tasks it opened and the line it posted.
            if (next.Kind == TeamTurnKind.Triage)
                board.CloseCustomerNotes();
            if (next.Kind == TeamTurnKind.Work || next.Kind == TeamTurnKind.Refine)
                foreach (TeamTask t in board.OpenTasksFor(self.Role).ToList())
                    board.CompleteTask(t.Id);

            TeamChecks after = await runner.CheckAsync(false, ct);
            bool failed = factsFailed || after.CheckTimelineErrors || after.RenderProblem || after.ModerationBlocked;
            moderationSeen |= after.ModerationBlocked;
            lastScore = outcome.Score ?? lastScore;

            // The done rule runs BEFORE the record is written, so the record carries the accepted flag and the board line of a refusal:
            // a Resume rebuilds exactly the state the live run had.
            bool accepted = false;
            if (outcome.Measured && session.Declared)
            {
                // A score older than the last work or refinement is no score: the reviewer must look again first.
                int? score = roster.Reviewer is not null && state.ReviewDirty ? null : lastScore;
                TeamVerdictResult verdict = TeamDoneRule.Evaluate(new TeamDoneInputs(
                    after.CheckTimelineErrors, after.RenderProblem, after.ModerationBlocked, roster.Reviewer is not null,
                    score, cfg.MinScore, board.HasOpenBlocker, true, false, false));
                accepted = verdict.Verdict == TeamVerdict.Done;
                if (!accepted)
                    board.Post("engine", $"The end was refused: {verdict.Reason}.");
            }

            TeamTurnRecord record = new(
                self.StepOrder, next.Kind, outcome.SpentMillis, outcome.Revision, outcome.Score, failed, board.ToJson(), accepted,
                !outcome.Measured, state.Asks, outcome.TurnId, messageCursor, controlCursor, extensionMillis, extensions, TeamExtensionEntries.Format(applied));
            await runner.CommitTurnRecordAsync(record, ct);
            records.Add(record);
            publish?.Invoke(WorkflowTeamEventKind.Turn, self.Role, null);

            // Fail closed: a turn whose cost is unknown cannot be counted against the ceiling, so the session ends here.
            if (!outcome.Measured)
                return await FinishAsync("spend_unmeasured", state, board, records, ct);

            // The turn passed its seat's hold: what was spent is counted and settled, and the session ends cleanly here.
            if (outcome.OverBudget && !accepted)
                return await FinishAsync("turn_over_budget", state, board, records, ct);

            if (accepted)
            {
                state.LeadClosed = true;
                return new TeamSessionResult(TeamVerdict.Done, "done", outcome.Revision, [.. board.OpenNotes], state.TotalTurns);
            }

            if (!session.Declared && next.Kind == TeamTurnKind.Close && !board.OpenNotes.Any() && board.Tasks.All(t => t.Done))
            {
                // The lead had nothing to open and did not end it: close at the best revision rather than idle to the bound.
                return await FinishAsync("lead_idle", state, board, records, ct);
            }
        }
    }

    /// <summary>One extension's price from the session's own figures (its turns at the dearest seat's hold), or null when no seat is priced.</summary>
    internal static long? MaxExtensionMillis(TeamStepConfig cfg, TeamSessionState state)
    {
        long dearest = state.SeatWorstMillis.Values.DefaultIfEmpty(0).Max();
        return dearest > 0 ? dearest * cfg.ExtensionTurns : null;
    }

    private async Task<TeamSessionResult> FinishAsync(
        string reason, TeamSessionState state, TeamBoard board, List<TeamTurnRecord> records, CancellationToken ct)
    {
        // Control records (a Stop or Finish saving its cursor) are no revision: they are left out of the head, the best revision and every check.
        List<TeamTurnRecord> turns = [.. records.Where(r => !r.Kind.IsControlRecord())];
        long head = turns.Count > 0 ? turns[^1].Revision : 0;
        long? best = TeamDoneRule.BestRevision(turns.Select(r => (r.Revision, r.Score, r.FactsFailed)));
        // Turns were taken and not one revision passes layer 1: there is no film safe to render, so the session fails rather than close on one.
        if (best is null && turns.Any(r => r.Revision > 0))
            return new TeamSessionResult(TeamVerdict.Failed, reason + "+no_clean_revision", null, [.. board.OpenNotes], state.TotalTurns, moderationSeen);
        if (best is { } b && b != head && !await runner.RestoreRevisionAsync(b, records, ct))
        {
            // The rollback was refused: the film stays at the head, and the result says so rather than claiming a restore.
            return new TeamSessionResult(TeamVerdict.ClosedAtBest, reason + "+restore_failed", head, [.. board.OpenNotes], state.TotalTurns);
        }

        return new TeamSessionResult(TeamVerdict.ClosedAtBest, reason, best, [.. board.OpenNotes], state.TotalTurns);
    }
    /// <summary>The lead's plan: the roles of its hand-offs, in order, become the work order; members it gave nothing are skipped.</summary>
    private void ApplyPlan(TeamBoard board, TeamSessionState state)
    {
        List<int> order = [];
        foreach (TeamTask t in board.Tasks.Where(t => string.Equals(t.From, roster.Lead.Role, StringComparison.OrdinalIgnoreCase)))
        {
            TeamSeat? seat = roster.FindByRole(t.Role);
            if (seat is not null && roster.Members.Contains(seat) && !order.Contains(seat.StepOrder))
                order.Add(seat.StepOrder);
        }

        if (order.Count == 0)
            return;
        state.PlanOrder = order;
        foreach (TeamSeat m in roster.Members.Where(m => m.StepOrder != roster.Lead.StepOrder && !order.Contains(m.StepOrder)))
            state.Skipped.Add(m.StepOrder);
    }

    /// <summary>A turn of a whole-workflow session: the same session, plus the one thing a station adds, the request.</summary>
    private sealed class StationTurnSession(
        ITeamTurnRunner runner, TeamBoard board, TeamRoster roster, TeamSeat self,
        TeamSessionState state, TeamStepConfig cfg, Action<WorkflowTeamEventKind, string, string?>? publish,
        bool hasCustomer, TeamStationBroker stations)
        : TurnSession(runner, board, roster, self, state, cfg, publish, hasCustomer), ITeamStationHost
    {
        public Task<TeamStationAnswer> RequestStationAsync(string step, string reason, CancellationToken ct) =>
            stations.RequestAsync(step, reason, ct);
    }

    private class TurnSession(
        ITeamTurnRunner runner, TeamBoard board, TeamRoster roster, TeamSeat self,
        TeamSessionState state, TeamStepConfig cfg, Action<WorkflowTeamEventKind, string, string?>? publish, bool hasCustomer) : ITeamSession
    {
        private int _asksThisTurn;

        public TeamBoard Board => board;
        public TeamRoster Roster => roster;
        public TeamSeat Self => self;
        public bool IsReviewer => roster.Reviewer?.StepOrder == self.StepOrder;
        public bool Declared { get; private set; }

        public bool TryTakeAsk()
        {
            if (_asksThisTurn >= cfg.MaxAsksPerTurn || state.Asks >= cfg.MaxAsks)
                return false;
            _asksThisTurn++;
            state.Asks++;
            return true;
        }

        public Task<string?> AskAsync(TeamSeat seat, string question, CancellationToken ct) =>
            runner.AskAsync(seat, question, this, ct);

        public void DeclareDone(string reason) => Declared = true;

        public void Publish(WorkflowTeamEventKind kind, string text) => publish?.Invoke(kind, text, null);

        public bool TryAskCustomer(string question)
        {
            if (!hasCustomer || self.StepOrder != roster.Lead.StepOrder || board.CustomerQuestionsAsked >= cfg.MaxCustomerQuestions)
                return false;
            if (board.Post(self.Role, TeamBoard.QuestionPrefix + question) is null)
                return false;
            publish?.Invoke(WorkflowTeamEventKind.Question, question, null);
            return true;
        }
    }
}
