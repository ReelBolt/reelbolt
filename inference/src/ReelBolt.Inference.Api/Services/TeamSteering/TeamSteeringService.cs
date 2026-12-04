using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Billing;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Moderation;
using ReelBolt.Shared.Storage;

namespace ReelBolt.Inference.Api.Services.TeamSteering;

public interface ITeamSteeringService
{
    Task<TeamSteeringResult<TeamMessageListResponse>> ListAsync(Project project, Guid executionId, Guid userId, long afterSequence, CancellationToken ct);

    Task<TeamSteeringResult<TeamMessageResponse>> PostAsync(Project project, Guid executionId, Guid userId, PostTeamMessageRequest? request, CancellationToken ct);

    /// <summary>Pause after this turn, or Finish now. Deterministic controls, not messages.</summary>
    Task<TeamSteeringResult<TeamControlResponse>> ControlAsync(Project project, Guid executionId, Guid userId, string control, CancellationToken ct);

    Task<TeamSteeringResult<TeamExtensionQuoteResponse>> QuoteExtensionAsync(Project project, Guid executionId, CancellationToken ct);

    Task<TeamSteeringResult<TeamControlResponse>> ExtendAsync(Project project, Guid executionId, Guid userId, ExtendTeamCeilingRequest? request, CancellationToken ct);
}

/// <summary>
/// Stores what the customer says to a running team. Every refusal is decided here, before a row exists: the run must belong to the
/// project and be Running, the text is sanitized, capped and moderated, an anchor must be an offered id (never a time or a number),
/// and the per-run, per-user and per-organization limits are counted from the rows themselves so they hold across replicas.
/// A message is request-level intent: nothing stored here grants a tool, a lane, a cap or consent.
/// </summary>
public sealed partial class TeamSteeringService(
    InferenceApiDbContext db,
    IContentModerationGate moderation,
    ITeamExtensionQuote extensionQuote,
    ICreditBalanceReader balances,
    IOptionsSnapshot<TeamSteeringOptions> options,
    TimeProvider? time = null) : ITeamSteeringService
{
    private const int MaxAttempts = 4;

    [GeneratedRegex(@"^(?:[0-9a-f]{16}|[A-Za-z]{1,3}_?[0-9]{1,4})$", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 100)]
    private static partial Regex OfferedId();

    private DateTime Now => (time ?? TimeProvider.System).GetUtcNow().UtcDateTime;

    public async Task<TeamSteeringResult<TeamMessageListResponse>> ListAsync(
        Project project, Guid executionId, Guid userId, long afterSequence, CancellationToken ct)
    {
        if (!await InProjectAsync(project, executionId, ct))
            return TeamSteeringResult<TeamMessageListResponse>.Refuse(404, "NOT_FOUND", "Run not found.");
        // A held project shows nothing of the run's conversation, the same gate and answer as the film.
        if (await IsHeldAsync(executionId, ct))
            return TeamSteeringResult<TeamMessageListResponse>.Refuse(404, OutputHoldResponse.Code, OutputHoldResponse.Message);
        List<TeamMessage> rows = await db.TeamMessages.AsNoTracking()
            .Where(m => m.ProjectId == project.Id && m.ExecutionId == executionId && m.OrganizationId == project.OrganizationId
                && m.Kind != TeamMessage.ControlKind && m.Sequence > afterSequence)
            .OrderBy(m => m.Sequence)
            .Take(200)
            .ToListAsync(ct);
        Dictionary<Guid, string> names = await NamesAsync(rows.Select(m => m.UserId), ct);
        return TeamSteeringResult<TeamMessageListResponse>.Success(new TeamMessageListResponse(
            [.. rows.Select(m => ToResponse(m, userId, names))], rows.Count == 0 ? afterSequence : rows[^1].Sequence));
    }

    public async Task<TeamSteeringResult<TeamMessageResponse>> PostAsync(
        Project project, Guid executionId, Guid userId, PostTeamMessageRequest? request, CancellationToken ct)
    {
        TeamSteeringOptions limits = options.Value;
        if (request is null)
            return Bad("TEXT_REQUIRED", "Write a message first.");
        string kind = string.IsNullOrWhiteSpace(request.Kind) ? TeamMessage.DirectionKind : request.Kind.Trim().ToLowerInvariant();
        if (kind is not (TeamMessage.DirectionKind or TeamMessage.AnswerKind))
            return Bad("KIND_INVALID", "A message is a direction or an answer.");
        string? text = TeamMessageText.Sanitize(request.Text, TeamMessage.MaxTextLength);
        if (text is null)
            return Bad("TEXT_REQUIRED", "Write a message first.");
        (string? anchorItem, long? anchorRevision, string? anchorError) = ValidateAnchor(request.Anchor);
        if (anchorError is not null)
            return Bad("ANCHOR_INVALID", anchorError);

        if (await RunRefusalAsync(project, executionId, ct) is { } runRefusal)
            return TeamSteeringResult<TeamMessageResponse>.Refuse(runRefusal.Status, runRefusal.Code, runRefusal.Message);

        // A cheap count first, so a caller who is already limited costs no moderation call. The authoritative check below runs under
        // the organization lock together with the insert.
        if (await RateRefusalAsync(project, executionId, userId, limits, ct) is { } early)
            return TeamSteeringResult<TeamMessageResponse>.Refuse(429, "TEAM_MESSAGE_RATE_LIMITED", early.Message, early.Extra);

        ModerationDecision decision = await moderation.ModerateAsync(
            new ModerationInput(text, [], ModerationContentKind.Text),
            new ModerationAttribution(project.OrganizationId, project.Id, userId, executionId, null, ModerationSurface.GenerationPrompt, ModerationContentKind.Text),
            ct);
        if (decision.Action == ModerationAction.Block)
            return TeamSteeringResult<TeamMessageResponse>.Refuse(422, "CONTENT_POLICY",
                string.IsNullOrWhiteSpace(decision.UserMessage) ? "That message may violate the content policy." : decision.UserMessage);

        TeamMessage row = new()
        {
            Id = Guid.NewGuid(),
            OrganizationId = project.OrganizationId,
            ProjectId = project.Id,
            ExecutionId = executionId,
            Kind = kind,
            Text = text,
            AnchorItemId = anchorItem,
            AnchorRevision = anchorRevision,
            UserId = userId,
            CreatedAt = Now
        };
        // The limit check and the insert are one step under the organization's lock, so two parallel posts cannot both
        // pass a limit that only has room for one.
        return await WithOrganizationLockAsync(project.OrganizationId, async () =>
        {
            if (await RateRefusalAsync(project, executionId, userId, limits, ct) is { } rate)
                return TeamSteeringResult<TeamMessageResponse>.Refuse(429, "TEAM_MESSAGE_RATE_LIMITED", rate.Message, rate.Extra);
            if (!await AppendAsync(row, ct))
                return TeamSteeringResult<TeamMessageResponse>.Refuse(409, "TEAM_BUSY", "The conversation is busy; try again.");
            return TeamSteeringResult<TeamMessageResponse>.Success(ToResponse(row, userId, await NamesAsync([userId], ct)), 201);
        }, ct);
    }

    public async Task<TeamSteeringResult<TeamControlResponse>> ControlAsync(
        Project project, Guid executionId, Guid userId, string control, CancellationToken ct)
    {
        if (control is not (TeamMessage.PauseControl or TeamMessage.FinishControl))
            return TeamSteeringResult<TeamControlResponse>.Refuse(400, "CONTROL_INVALID", "Unknown control.");
        if (await RunRefusalAsync(project, executionId, ct) is { } refusal)
            return TeamSteeringResult<TeamControlResponse>.Refuse(refusal.Status, refusal.Code, refusal.Message);
        return await WithOrganizationLockAsync(project.OrganizationId, async () =>
        {
            // Idempotent: a second press while the first is unread is the same control.
            DateTime pendingSince = PendingSince();
            TeamMessage? open = await db.TeamMessages.AsNoTracking().FirstOrDefaultAsync(m =>
                m.ExecutionId == executionId && m.ProjectId == project.Id && m.Kind == TeamMessage.ControlKind
                && m.Text == control && m.Status == TeamMessage.PendingStatus && m.CreatedAt >= pendingSince, ct);
            if (open is not null)
                return TeamSteeringResult<TeamControlResponse>.Success(ToControl(open), 200);
            TeamMessage row = NewControl(project, executionId, userId, control, null);
            if (!await AppendAsync(row, ct))
                return TeamSteeringResult<TeamControlResponse>.Refuse(409, "TEAM_BUSY", "The conversation is busy; try again.");
            return TeamSteeringResult<TeamControlResponse>.Success(ToControl(row), 202);
        }, ct);
    }

    public async Task<TeamSteeringResult<TeamExtensionQuoteResponse>> QuoteExtensionAsync(Project project, Guid executionId, CancellationToken ct)
    {
        if (await RunRefusalAsync(project, executionId, ct) is { } refusal)
            return TeamSteeringResult<TeamExtensionQuoteResponse>.Refuse(refusal.Status, refusal.Code, refusal.Message);
        CreditBalanceSnapshot? balance = await balances.GetAsync(project.OrganizationId, ct);
        if (balance is null)
            return TeamSteeringResult<TeamExtensionQuoteResponse>.Success(new TeamExtensionQuoteResponse(false, null, null, true));
        long? quote = await extensionQuote.QuoteMillisAsync(project.OrganizationId, project.Id, executionId, ct);
        if (quote is null)
            return TeamSteeringResult<TeamExtensionQuoteResponse>.Refuse(409, "EXTENSION_UNAVAILABLE", "This run cannot be extended.");
        return TeamSteeringResult<TeamExtensionQuoteResponse>.Success(
            new TeamExtensionQuoteResponse(true, quote, balance.AvailableMillis, balance.AvailableMillis >= quote, CreditsFor(quote.Value)));
    }

    public async Task<TeamSteeringResult<TeamControlResponse>> ExtendAsync(
        Project project, Guid executionId, Guid userId, ExtendTeamCeilingRequest? request, CancellationToken ct)
    {
        // The acceptance is a number, as acceptEstimateCredits is on a run start: NaN, infinity and negative figures are never one.
        double accepted = request?.AcceptEstimateCredits ?? double.NaN;
        if (double.IsNaN(accepted) || double.IsInfinity(accepted) || accepted < 0)
            return TeamSteeringResult<TeamControlResponse>.Refuse(400, "ACCEPT_ESTIMATE_REQUIRED",
                "Extending the run needs your explicit acceptance of its price.");
        TeamSteeringResult<TeamExtensionQuoteResponse> quote = await QuoteExtensionAsync(project, executionId, ct);
        if (quote.Value is null)
            return TeamSteeringResult<TeamControlResponse>.Refuse(quote.StatusCode, quote.Code ?? "EXTENSION_UNAVAILABLE", quote.Message ?? "This run cannot be extended.");
        // The fresh quote is rounded UP to 2 decimals and the accepted figure may fall short by 0.005 at most (the rule of a run start).
        if (quote.Value.BillingEnabled && quote.Value.Credits is { } required && !(accepted + AcceptTolerance >= required))
            return TeamSteeringResult<TeamControlResponse>.Refuse(409, "ESTIMATE_NOT_ACCEPTED",
                "The price changed; accept the new figure to extend.",
                new Dictionary<string, object?> { ["credits"] = required });
        if (!quote.Value.Affordable)
            return TeamSteeringResult<TeamControlResponse>.Refuse(402, "INSUFFICIENT_CREDITS",
                "Your balance does not cover the extension.",
                new Dictionary<string, object?> { ["requiredMillis"] = quote.Value.CreditsMillis, ["availableMillis"] = quote.Value.AvailableMillis });
        // Billing off: nothing is held, the control is recorded with no figure. Billing on: the figure the customer accepted is
        // recorded and the engine takes the hold at the turn boundary; no hold, no extension.
        // What is recorded is the QUOTE (never a larger figure the customer typed): the accepted figure only has to reach it.
        long? acceptedMillis = quote.Value.BillingEnabled ? quote.Value.CreditsMillis : null;
        return await WithOrganizationLockAsync(project.OrganizationId, async () =>
        {
            // Nothing in the API marks an extend as read (the engine only reads), so an extend is pending only while it is younger
            // than the window in which the team reaches its next turn boundary.
            DateTime pendingSince = PendingSince();
            if (await db.TeamMessages.AsNoTracking().AnyAsync(m => m.ExecutionId == executionId && m.Kind == TeamMessage.ControlKind
                    && m.Text == TeamMessage.ExtendControl && m.Status == TeamMessage.PendingStatus && m.CreatedAt >= pendingSince, ct))
                return TeamSteeringResult<TeamControlResponse>.Refuse(409, "extension_pending", "An extension is already waiting for the team.");
            int given = await db.TeamMessages.AsNoTracking().CountAsync(m => m.ExecutionId == executionId
                && m.Kind == TeamMessage.ControlKind && m.Text == TeamMessage.ExtendControl, ct);
            if (given >= options.Value.MaxExtensionsPerRun)
                return TeamSteeringResult<TeamControlResponse>.Refuse(429, "TEAM_EXTENSION_RATE_LIMITED",
                    "This run has reached its limit of extensions.",
                    new Dictionary<string, object?> { ["scope"] = "run", ["used"] = given, ["limit"] = options.Value.MaxExtensionsPerRun });
            TeamMessage row = NewControl(project, executionId, userId, TeamMessage.ExtendControl, acceptedMillis);
            if (!await AppendAsync(row, ct))
                return TeamSteeringResult<TeamControlResponse>.Refuse(409, "TEAM_BUSY", "The conversation is busy; try again.");
            return TeamSteeringResult<TeamControlResponse>.Success(ToControl(row), 202);
        }, ct);
    }

    /// <summary>Controls (pause, finish, extend) count as waiting for the team only inside one bounded window; the engine never marks a row.</summary>
    private DateTime PendingSince() => Now.AddMinutes(-Math.Max(1, options.Value.ControlPendingWindowMinutes));

    private const double AcceptTolerance = 0.005;

    /// <summary>Credits for a figure in millis, rounded UP to 2 decimals (what the page shows and the customer echoes back).</summary>
    private static double CreditsFor(long millis) => Math.Ceiling(millis / 10.0 - 1e-9) / 100;

    /// <summary>
    /// Runs <paramref name="body"/> holding a Postgres advisory lock on the organization for the length of one transaction, so the
    /// limit check and the insert that follows it cannot interleave with another request of the same organization. Other providers
    /// (the in-memory one the tests use) have no such lock and run it directly.
    /// </summary>
    private async Task<T> WithOrganizationLockAsync<T>(Guid organizationId, Func<Task<T>> body, CancellationToken ct)
    {
        if (!db.Database.IsNpgsql())
            return await body();
        return await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({"team-steering:" + organizationId:D}, 0))", ct);
            T result = await body();
            await tx.CommitAsync(ct);
            return result;
        });
    }

    private TeamMessage NewControl(Project project, Guid executionId, Guid userId, string control, long? millis) => new()
    {
        Id = Guid.NewGuid(),
        OrganizationId = project.OrganizationId,
        ProjectId = project.Id,
        ExecutionId = executionId,
        Kind = TeamMessage.ControlKind,
        Text = control,
        ExtensionMillis = millis,
        UserId = userId,
        CreatedAt = Now
    };

    private static (string? Item, long? Revision, string? Error) ValidateAnchor(TeamAnchorRequest? anchor)
    {
        if (anchor is null || (string.IsNullOrWhiteSpace(anchor.ItemId) && anchor.Revision is null))
            return (null, null, null);
        string? item = anchor.ItemId?.Trim();
        // An offered id only: a 16-hex content key or a short alias (letters, an optional underscore and 1 to 4 digits). A time-shaped token
        // such as 00-01-30 or 12.5, a bare number or a sentence is never one.
        if (string.IsNullOrEmpty(item) || !OfferedId().IsMatch(item))
            return (null, null, "Pick a moment from the list or the preview.");
        if (anchor.Revision is < 0)
            return (null, null, "Pick a moment from the list or the preview.");
        return (item, anchor.Revision, null);
    }

    /// <summary>
    /// True when the run is not served under the project's output hold (<see cref="ReelBolt.Inference.Api.Services.Outputs.OutputGate"/>:
    /// the one gate the film, its step results and the run's retry and resume use). Team text, notes and preview stills on the run
    /// page follow it, so a held project shows no team preview. An unreadable marker holds.
    /// </summary>
    private async Task<bool> IsHeldAsync(Guid executionId, CancellationToken ct)
    {
        WorkflowExecution? execution = await db.WorkflowExecutions.AsNoTracking().FirstOrDefaultAsync(e => e.Id == executionId, ct);
        return execution is not null && await ReelBolt.Inference.Api.Services.Outputs.OutputGate.IsExecutionHeldAsync(db, execution, ct);
    }

    private Task<bool> InProjectAsync(Project project, Guid executionId, CancellationToken ct) =>
        db.WorkflowExecutions.AsNoTracking().AnyAsync(e => e.Id == executionId && e.ProjectId == project.Id, ct);

    private async Task<(int Status, string Code, string Message)?> RunRefusalAsync(Project project, Guid executionId, CancellationToken ct)
    {
        ExecutionStatus? status = await db.WorkflowExecutions.AsNoTracking()
            .Where(e => e.Id == executionId && e.ProjectId == project.Id)
            .Select(e => (ExecutionStatus?)e.Status)
            .FirstOrDefaultAsync(ct);
        if (status is null)
            return (404, "NOT_FOUND", "Run not found.");
        if (await IsHeldAsync(executionId, ct))
            return (404, OutputHoldResponse.Code, OutputHoldResponse.Message);
        if (status != ExecutionStatus.Running)
            return (409, "RUN_NOT_RUNNING", "The team can only be steered while the run is running. For a finished film, ask for a change.");
        return null;
    }

    private async Task<(string Message, Dictionary<string, object?> Extra)?> RateRefusalAsync(
        Project project, Guid executionId, Guid userId, TeamSteeringOptions limits, CancellationToken ct)
    {
        DateTime since = Now.AddHours(-1);
        IQueryable<TeamMessage> sent = db.TeamMessages.AsNoTracking().Where(m => m.Kind != TeamMessage.ControlKind);
        int perRun = await sent.CountAsync(m => m.ExecutionId == executionId, ct);
        if (perRun >= limits.MaxMessagesPerRun)
            return Limit("run", perRun, limits.MaxMessagesPerRun, null);
        List<DateTime> byUser = await sent.Where(m => m.UserId == userId && m.CreatedAt >= since).Select(m => m.CreatedAt).ToListAsync(ct);
        if (byUser.Count >= limits.MaxMessagesPerUserPerHour)
            return Limit("user", byUser.Count, limits.MaxMessagesPerUserPerHour, byUser.Min());
        List<DateTime> byOrg = await sent.Where(m => m.OrganizationId == project.OrganizationId && m.CreatedAt >= since)
            .Select(m => m.CreatedAt).ToListAsync(ct);
        if (byOrg.Count >= limits.MaxMessagesPerOrganizationPerHour)
            return Limit("organization", byOrg.Count, limits.MaxMessagesPerOrganizationPerHour, byOrg.Min());
        return null;
    }

    private (string, Dictionary<string, object?>) Limit(string scope, int used, int limit, DateTime? oldest)
    {
        int retry = oldest is null ? 0 : Math.Max(1, (int)Math.Ceiling((oldest.Value.AddHours(1) - Now).TotalSeconds));
        Dictionary<string, object?> extra = new() { ["scope"] = scope, ["used"] = used, ["limit"] = limit };
        if (retry > 0)
            extra["retryAfterSeconds"] = retry;
        return ($"Message limit reached for this {scope} ({used} of {limit}).", extra);
    }

    /// <summary>Appends with the next per-run sequence; the unique (execution, sequence) index settles a race, which retries.</summary>
    private async Task<bool> AppendAsync(TeamMessage row, CancellationToken ct)
    {
        for (int attempt = 0; attempt < MaxAttempts; attempt++)
        {
            long last = await db.TeamMessages.AsNoTracking()
                .Where(m => m.ExecutionId == row.ExecutionId)
                .Select(m => (long?)m.Sequence).MaxAsync(ct) ?? 0;
            row.Sequence = last + 1;
            db.TeamMessages.Add(row);
            try
            {
                await db.SaveChangesAsync(ct);
                return true;
            }
            catch (DbUpdateException) when (attempt < MaxAttempts - 1)
            {
                db.Entry(row).State = EntityState.Detached;
            }
            catch (DbUpdateException)
            {
                db.Entry(row).State = EntityState.Detached;
                return false;
            }
        }
        return false;
    }

    /// <summary>Display names of the authors (each shown by name, never an id or an email); a missing or blank name reads "A teammate".</summary>
    private async Task<Dictionary<Guid, string>> NamesAsync(IEnumerable<Guid> userIds, CancellationToken ct)
    {
        Guid[] ids = [.. userIds.Distinct()];
        return await db.ApplicationUsers.AsNoTracking().Where(u => ids.Contains(u.Id))
            .ToDictionaryAsync(u => u.Id, u => string.IsNullOrWhiteSpace(u.DisplayName) ? FallbackName : u.DisplayName.Trim(), ct);
    }

    private const string FallbackName = "A teammate";

    private static TeamMessageResponse ToResponse(TeamMessage m, Guid userId, IReadOnlyDictionary<Guid, string> names) => new(
        m.Id, m.Sequence, m.Kind, m.Text, m.AnchorItemId, m.AnchorRevision, m.Status, m.UserId == userId,
        names.GetValueOrDefault(m.UserId, FallbackName), m.CreatedAt);

    private static TeamControlResponse ToControl(TeamMessage m) => new(m.Id, m.Sequence, m.Text, m.CreatedAt);

    private static TeamSteeringResult<TeamMessageResponse> Bad(string code, string message) =>
        TeamSteeringResult<TeamMessageResponse>.Refuse(400, code, message);
}
