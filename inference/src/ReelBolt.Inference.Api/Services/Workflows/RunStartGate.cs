using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Observability;
using ReelBolt.Inference.Api.Services.Auth;
using ReelBolt.Inference.Api.Services.Billing;
using ReelBolt.Inference.Api.Services.DesignSystems;
using ReelBolt.Inference.Api.Services.History;
using ReelBolt.Shared.Auth;
using ReelBolt.Shared.Billing;
using ReelBolt.Shared.Briefs;
using ReelBolt.Shared.Metering;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.Apps;

namespace ReelBolt.Inference.Api.Services.Workflows;

/// <summary>The caller's authority to start a run in a project: the project, or the refusal to answer.</summary>
public sealed record RunStartAuthorization(Project? Project, ActionResult? Failure);

/// <summary>The plan triad's answer for a run start: <see cref="GateOutcome"/> and the first refusal, if any.</summary>
public sealed record RunPlanDecision(GateOutcome Outcome, PlanGateViolation? Violation);

/// <summary>The verdict of one gate step and the value it produced; unavailable carries no value.</summary>
public sealed record GateStepResult<T>(GateOutcome Outcome, T? Value) where T : class;

/// <summary>
/// A run start's closed verdict: <see cref="GateOutcome.Allow"/> with no refusal, or a refusal whose
/// <see cref="Outcome"/> is Denied or Unavailable. There is no null-means-allow and no bool-means-allow.
/// </summary>
public sealed record RunStartDecision(GateOutcome Outcome, ActionResult? Refusal, IReadOnlyList<TimelinePin>? TimelinePins = null)
{
    public static RunStartDecision Allow { get; } = new(GateOutcome.Allow, null);
}

/// <summary>
/// The existing run a Retry or Resume re-queues: the estimate gate then judges the run's OWN engine-taken snapshot (the steps that
/// will run), not the workflow as it is now. Null for Execute, which runs (and snapshots) the live workflow.
/// </summary>
public sealed record RunStartRun(Guid ExecutionId, Guid? SnapshotDefinitionId, IReadOnlyList<TimelinePin>? TimelinePins = null);

/// <summary>
/// What a run start is priced on: the workflow as saved (Execute: the B7 preflight loads it, and a workflow that
/// is not in the project is a 404), or an explicit step list (Retry: the run's own snapshot; Resume: the same with
/// only the steps from the frontier on charged).
/// </summary>
/// <param name="AgentModels">
/// The Chat models an app's <c>model</c> inputs chose for its agents (docs/design/app-inputs.md 8.4, 8.5): agent definition
/// id to capability id; their cold-start chat is priced at that model. Null (every run without such a choice) changes nothing.
/// </param>
public sealed record RunStartPricing(
    IReadOnlyList<WorkflowStep>? Steps,
    IReadOnlyCollection<int>? ChargedStepOrders,
    IReadOnlyDictionary<Guid, Guid>? AgentModels = null,
    IReadOnlySet<Guid>? StepModels = null)
{
    public static RunStartPricing SavedWorkflow { get; } = new(null, null);

    public static RunStartPricing AllOf(IReadOnlyList<WorkflowStep> steps) => new(steps, null);

    public static RunStartPricing Charged(IReadOnlyList<WorkflowStep> steps, IReadOnlyCollection<int> chargedStepOrders) =>
        new(steps, chargedStepOrders);
}

/// <summary>
/// The gate sequence every REST run start shares — Execute, Retry and Resume (T-004) — so the three cannot drift:
/// <list type="number">
/// <item><see cref="AuthorizeAsync"/>: C5's email verification (403 <c>EMAIL_NOT_VERIFIED</c>), then project
/// authority with Edit (foreign project 404, a role without Edit 403). The access service is passed by each
/// action, so every action visibly consults it (the tenant-boundary inventory counts one per action).</item>
/// <item><see cref="RefuseStaleProfileAsync"/>: QA T-102's 409 <c>PROFILE_WORKFLOW_OUTDATED</c> for a stale v1 copy
/// of the profile template, before anything is resolved, preflighted or held. Execute runs it right after the
/// authority; Retry and Resume right after loading the run (a foreign run is their 404 first).</item>
/// <item>(the route's own checks: the run, its status, its snapshot …)</item>
/// <item><see cref="RefuseAsync"/>: the plan's resolution cap (402 <c>PLAN_NOT_ENTITLED</c>), then (Execute only) its gated step types the run will certainly reach (the same 402), then its concurrent-run cap (429), then the estimate gate's
/// profile-build gate (409/503, #370), then the pre-run lint (409 <c>WORKFLOW_LINT_ERRORS</c> behind
/// <c>Workflows:Lint:Enforce</c>, otherwise warn-only telemetry; costs nothing and spends nothing), then B7's credit preflight (402 <c>INSUFFICIENT_CREDITS</c>), LAST because
/// it is the only one that reads the balance: every refusal that costs nothing wins over "top up".</item>
/// </list>
/// </summary>
public sealed class RunStartGate(
    InferenceApiDbContext db,
    ICurrentUser currentUser,
    IPlanGateService planGate,
    IWorkflowCostEstimator costEstimator,
    IDesignBuildEstimateGate designBuildGate,
    VideoSourceGate sourceGate,
    IProductHealthSignalDetector? signals = null,
    WorkflowLintGate? lintGate = null,
    IProjectHistoryService? history = null,
    IConfiguration? configuration = null)
{
    private readonly IProjectHistoryService? _history = history;

    // T-020: reporting only. The ambient detector observes a refusal and returns nothing; the refusal
    // itself is computed exactly as before and handed back untouched.
    private readonly IProductHealthSignalDetector _signals = signals ?? ProductHealthSignals.Ambient;

    /// <summary>Email verification, then Edit on the project.</summary>
    public async Task<RunStartAuthorization> AuthorizeAsync(IProjectAccessService projectAccess, Guid projectId, CancellationToken ct)
    {
        if (EmailVerificationGate.Check(currentUser) is { } unverified)
            return new RunStartAuthorization(null, unverified);

        // The route's project is verified here; the services behind it do not redo the check.
        ProjectAccessResult access = await projectAccess.GetAsync(projectId, ProjectPermission.Edit, ct);
        return access.Failure is { } denied
            ? new RunStartAuthorization(null, denied)
            : new RunStartAuthorization(access.Project!, null);
    }

    /// <summary>
    /// QA T-102: 409 <c>PROFILE_WORKFLOW_OUTDATED</c> when <paramref name="workflowId"/> is a stale v1 copy of the
    /// profile template (its product-only fallback also runs, and charges, the style extractor; the build route runs
    /// the current version), else null.
    /// </summary>
    public async Task<ActionResult?> RefuseStaleProfileAsync(Guid projectId, Guid workflowId, CancellationToken ct) =>
        await StaleProfileWorkflow.IsStaleAsync(db, projectId, workflowId, ct)
            ? new ConflictObjectResult(new { code = StaleProfileWorkflow.Code, message = StaleProfileWorkflow.Message })
            : null;

    /// <summary>
    /// The plan gate, the profile-build estimate gate and the credit preflight, in that order.
    /// <see cref="RunStartDecision.Outcome"/> is Allowed when the run may be queued; a missing or
    /// throwing gate answers Unavailable and a refused check answers Denied, never null-means-allow.
    /// </summary>
    /// <param name="acceptEstimateCredits">
    /// The figure the caller accepted for a profile-build estimate (whole credits; null = none). Ignored for
    /// any other workflow.
    /// </param>
    public async Task<RunStartDecision> RefuseAsync(
        Project project,
        Guid workflowId,
        int? outputResolution,
        RunStartPricing pricing,
        double? acceptEstimateCredits,
        CancellationToken ct,
        RunStartRun? run = null,
        RunBrief? brief = null,
        Guid? apiKeyId = null,
        bool? runHasPace = null)
    {
        List<(WorkflowStep Step, string? ConfigJson)> laidOn = [];
        try
        {
            return await RefuseCoreAsync(project, workflowId, outputResolution, pricing, acceptEstimateCredits, ct, run, brief, apiKeyId, runHasPace, laidOn);
        }
        finally
        {
            foreach ((WorkflowStep step, string? configJson) in laidOn)
                step.VideoAnalyzeConfigJson = configJson;
        }
    }

    private async Task<RunStartDecision> RefuseCoreAsync(
        Project project,
        Guid workflowId,
        int? outputResolution,
        RunStartPricing pricing,
        double? acceptEstimateCredits,
        CancellationToken ct,
        RunStartRun? run,
        RunBrief? brief,
        Guid? apiKeyId,
        bool? runHasPace,
        List<(WorkflowStep Step, string? ConfigJson)> laidOn)
    {
        if (planGate is null)
            return Unavailable(project, "plan");
        if (costEstimator is null)
            return Unavailable(project, "credit estimate");
        if (designBuildGate is null)
            return Unavailable(project, "profile-build estimate");
        if (sourceGate is null)
            return Unavailable(project, "video source");
        IPlanGateService plan = planGate;
        IWorkflowCostEstimator estimator = costEstimator;
        IDesignBuildEstimateGate estimateGate = designBuildGate;
        VideoSourceGate source = sourceGate;

        // A restore of this project is rewriting it: no run starts until it is done.
        if (await RestoreRunGate.IsHeldAsync(db, project.Id, ct))
            return Denied(RestoreRunGate.Refusal(), project, ProjectHistoryRestoreCodes.RestoreInProgress, "A project restore is in progress.");
        IReadOnlyList<WorkflowStep> sinkCandidates = await TimelineSinkCandidatesAsync(project, workflowId, pricing, ct);
        if (RefuseTimelineSink(sinkCandidates) is { } sinkRefusal)
            return Denied(sinkRefusal, project, AppsOnTimeline.SinkNotAvailableCode, AppsOnTimeline.SinkNotAvailableMessage);
        TimelineSourcePinning.Start timelineVerdict = await JudgeTimelineSourceAsync(project, workflowId, pricing, run, laidOn, ct);
        if (timelineVerdict.Refusal is { } timelineRefusal)
            return Denied(timelineRefusal.Result, project, timelineRefusal.Code, timelineRefusal.Message);
        if (timelineVerdict.PricedSteps is { } pinnedSteps)
            pricing = pricing with { Steps = pinnedSteps };
        // An app's chosen agent models price the run as it will run (docs/design/app-inputs.md 8.5); null = no scope change.
        using IDisposable chosenModels = AppAgentModelAmbient.Enter(pricing.AgentModels, pricing.StepModels);

        RunPlanDecision planDecision = await CheckPlanAsync(
            plan, project.OrganizationId, project.Id, workflowId, outputResolution,
            pricing.Steps, pricing.ChargedStepOrders, checkRunSteps: run is null, ct);
        if (planDecision.Outcome.Verdict == GateVerdict.Unavailable)
            return Unavailable(project, "plan");
        if (planDecision.Violation is { } planRefusal)
            return Denied(planRefusal.ToResult(), project, planRefusal.Code, planRefusal.Message);

        // the product-profile-from-code template gets the cap and accept-the-estimate check of
        // POST /design-system/builds (409 ESTIMATE_OVER_CAP / ESTIMATE_NOT_ACCEPTED, 503 ESTIMATE_UNAVAILABLE), after
        // the plan's caps and before the 402: a refusal that costs nothing wins over "top up". The template is
        // recognised by its step shape. Execute judges the live workflow (the definition being snapshotted). A Retry
        // or Resume judges the run's OWN engine-taken snapshot (QA-PR1-20, SQFU-S16): an edit of the workflow after
        // the run, or its delete (the run is then filed under its snapshot), can neither lift nor impose the cap. A
        // legacy run without one is judged on the live workflow. Any other workflow is untouched (never priced).
        GateStepResult<DesignBuildGateResult> estimateStep = await CheckEstimateAsync(
            estimateGate, currentUser.OrganizationId, project.Id, workflowId, run, acceptEstimateCredits, ct);
        if (estimateStep.Outcome.Verdict == GateVerdict.Unavailable || estimateStep.Value is null)
            return Unavailable(project, "profile-build estimate");
        DesignBuildGateResult buildGate = estimateStep.Value;
        if (buildGate.Refused)
            return Denied(buildGate.ToActionResult(), project, buildGate.Code, buildGate.Message);

        // The pre-run lint (docs/workflow-linter.md): after every refusal that costs nothing and answers more
        // specifically, before the only check that reads the balance. Enforcing it is a flag (default off); off, it
        // only records what it would have blocked. Never fails the request on its own.
        if (lintGate is not null
            && await lintGate.CheckAsync(project, workflowId, pricing.Steps, brief, pricing.ChargedStepOrders, ct) is { } lintRefusal)
            return Denied(lintRefusal, project, WorkflowLintGate.CodeOf(lintRefusal), "The workflow has lint errors.");

        // The footage itself: a source video the platform cannot edit is refused before a credit is looked at. Costs
        // nothing, so it answers ahead of "top up". Retry and Resume judge the run's own steps and brief.
        IReadOnlyList<WorkflowStep>? sourceSteps = pricing.Steps;
        GateStepResult<VideoSourceRefusal> sourceStep =
            await CheckSourceAsync(source, project, workflowId, sourceSteps, brief, pricing.ChargedStepOrders, ct);
        if (sourceStep.Outcome.Verdict == GateVerdict.Unavailable)
            return Unavailable(project, "video source");
        if (sourceStep.Value is { } tooBig)
            return Denied(tooBig.ToResult(), project, tooBig.Code, tooBig.Message);

        // Repeat refunded too-heavy runs: an organization at its daily limit of SOURCE_TOO_DEMANDING failures is refused
        // (429) for a run whose source is known to be heavy, before credits. Costs nothing, so it answers ahead of "top up".
        GateStepResult<ObjectResult> tooDemandingStep =
            await CheckTooDemandingAsync(source, project, workflowId, sourceSteps, brief, pricing.ChargedStepOrders, ct);
        if (tooDemandingStep.Outcome.Verdict == GateVerdict.Unavailable)
            return Unavailable(project, "video source");
        if (tooDemandingStep.Value is { } tooOften)
            return Denied(tooOften, project, VideoSourceGate.TooDemandingLimitCode, VideoSourceGate.TooDemandingLimitMessage);

        // The brief's chosen files price the open source slots and BriefFiles sources, as the engine's hold will.
        using IDisposable briefFootage = SourceFootageBrief.Enter(brief?.SourceFiles);
        using IDisposable briefAvatar = BriefAvatarPricing.Enter(brief?.Avatar?.AvatarId);
        // A DynamicsPlanner of a run with no pace is skipped by the engine, so the estimate leaves it out (the same rule).
        using IDisposable runPace = DynamicsPlannerPricing.Enter(runHasPace);
        GateStepResult<WorkflowExecutionPreflightResult> preflightStep = pricing.Steps is { } steps
            ? await GuardAsync("credit preflight", () => PriceStepsAsync(estimator, steps, pricing.ChargedStepOrders, outputResolution, ct))
            : await GuardAsync("credit preflight", () => new WorkflowExecutionPreflight(db, estimator)
                .CheckAsync(currentUser.OrganizationId, project.Id, workflowId, outputResolution, ct));
        if (preflightStep.Outcome.Verdict == GateVerdict.Unavailable || preflightStep.Value is null)
            return Unavailable(project, "credit preflight");
        WorkflowExecutionPreflightResult preflight = preflightStep.Value;
        if (preflight.WorkflowNotFound)
            return Denied(new NotFoundResult(), project, "WORKFLOW_NOT_FOUND", "The workflow was not found in this project.");
        if (preflight.Allowed)
        {
            // Over an API key's budget the run is refused before anything is captured.
            if (apiKeyId is { } keyId && costEstimator?.BillingEnabled == true
                && await RefuseOverApiKeyBudgetAsync(project, keyId, preflight.RequiredMillis, ct) is { } overBudget)
                return Denied(overBudget, project, "API_KEY_BUDGET_EXCEEDED", "This API key's budget would be exceeded.");
            // Contract section 9: the automatic beforeRun version, at the one point every REST start
            // path (Execute, Retry, Resume and the workflow-assistant execute) passes after its gates
            // succeeded and before the caller publishes. Best effort: TryCaptureAutoAsync owns the
            // 10 s timeout and swallows every failure, so a version can never stop the run.
            await ProjectHistoryAutoCapture.TryCaptureAsync(
                _history, project.Id, ProjectVersionCause.BeforeRun, currentUser.UserId, ct);
            return timelineVerdict.Pins is { Count: > 0 } ? new RunStartDecision(GateOutcome.Allow, null, timelineVerdict.Pins) : RunStartDecision.Allow;
        }

        return Denied(new ObjectResult(new
        {
            code = "INSUFFICIENT_CREDITS",
            message = CreditShortfallMessage.Build(preflight),
            required = preflight.Required,
            balance = preflight.Balance,
            missing = CreditShortfallMessage.MissingCredits(preflight),
            low = preflight.Low,
            high = preflight.High,
            hasHistory = preflight.HasHistory,
            typical = preflight.Typical,
            fixedMax = preflight.FixedMax
        })
        { StatusCode = StatusCodes.Status402PaymentRequired }, project, "INSUFFICIENT_CREDITS", CreditShortfallMessage.Build(preflight));
    }

    /// <summary>
    /// The key's caps against the run's estimate, after the balance check: 402 <c>API_KEY_BUDGET_EXCEEDED</c> for the
    /// tightest failing window. Advisory like the balance read (no lock); the ledger's locked reserve is the guarantee.
    /// With billing off no hold exists, so nothing is enforced (the caller skips this).
    /// </summary>
    private async Task<ActionResult?> RefuseOverApiKeyBudgetAsync(Project project, Guid apiKeyId, long requiredMillis, CancellationToken ct)
    {
        ApiKey? key = await db.ApiKeys.IgnoreQueryFilters().AsNoTracking().FirstOrDefaultAsync(k => k.Id == apiKeyId && k.OrganizationId == project.OrganizationId, ct);
        if (key is null)
            return null;

        DateTime now = DateTime.UtcNow;
        long[] used = (await ApiKeyBudgetWindows.UsedAsync(db, [apiKeyId], now, ct))[apiKeyId];
        ApiKeyBudgetRefusal? exceeded = ApiKeyBudgetWindows.FirstExceeded(key, used, requiredMillis, now);
        if (exceeded is null)
            return null;

        string window = ApiKeyBudgetWindows.Name(exceeded.Window);
        return Refused(new ObjectResult(new
        {
            code = "API_KEY_BUDGET_EXCEEDED",
            message = $"This API key's {window} limit of {exceeded.CapMillis / 1000m:0.##} credits would be exceeded: " +
                      $"{exceeded.UsedMillis / 1000m:0.##} used, this run needs about {requiredMillis / 1000m:0.##}. The limit resets at {exceeded.ResetsAt:yyyy-MM-dd HH:mm} UTC.",
            window,
            capCredits = exceeded.CapMillis / 1000m,
            usedCredits = exceeded.UsedMillis / 1000m,
            requiredCredits = requiredMillis / 1000m,
            resetsAt = exceeded.ResetsAt
        })
        { StatusCode = StatusCodes.Status402PaymentRequired }, project, "API_KEY_BUDGET_EXCEEDED");
    }

    /// <summary>The refusal of a run whose gate could not answer: a missing or throwing dependency denies, never allows.</summary>
    private RunStartDecision Unavailable(Project project, string dependency)
    {
        GateOutcome outcome = GateOutcome.Unavailable(dependency);
        var refusal = new ObjectResult(new { code = outcome.Code, message = outcome.Reason })
        { StatusCode = StatusCodes.Status503ServiceUnavailable };
        Refused(refusal, project, outcome.Code);
        return new RunStartDecision(outcome, refusal);
    }

    private bool TimelineSourceEnabled => configuration is not null && AppsOnTimeline.IsEnabled(configuration);

    private async Task<TimelineSourcePinning.Start> JudgeTimelineSourceAsync(
        Project project, Guid workflowId, RunStartPricing pricing, RunStartRun? run, List<(WorkflowStep Step, string? ConfigJson)> laidOn, CancellationToken ct) =>
        await new TimelineSourcePinning(db).StartAsync(project.Id, workflowId, pricing, run, TimelineSourceEnabled, laidOn, ct);

    private async Task<IReadOnlyList<WorkflowStep>> TimelineSinkCandidatesAsync(Project project, Guid workflowId, RunStartPricing pricing, CancellationToken ct) =>
        pricing.Steps
        ?? await db.WorkflowSteps.AsNoTracking()
            .Where(s => s.WorkflowDefinitionId == workflowId && s.WorkflowDefinition.ProjectId == project.Id && s.StepType == StepType.TimelineChangeSet)
            .ToListAsync(ct);

    /// <summary>The refusal of a run whose steps include one that sinks onto a timeline, whatever the switch says; null when none does.</summary>
    public static ObjectResult? RefuseTimelineSink(IEnumerable<WorkflowStep> steps) =>
        steps.Any(step => step.StepType == StepType.TimelineChangeSet)
            ? new ObjectResult(new { code = AppsOnTimeline.SinkNotAvailableCode, message = AppsOnTimeline.SinkNotAvailableMessage })
            { StatusCode = StatusCodes.Status400BadRequest }
            : null;

    /// <summary>The refusal of a run a gate denied, carrying the stable code and a reason.</summary>
    private RunStartDecision Denied(ActionResult refusal, Project project, string? code, string reason)
    {
        Refused(refusal, project, code);
        return new RunStartDecision(GateOutcome.Denied(code ?? "GATE_DENIED", reason), refusal);
    }

    /// <summary>
    /// The plan triad every run start shares, in order: the resolution cap, the gated step types (Execute
    /// only), then the concurrent-run cap. The REST gate and the assistant tool both call this one method,
    /// and a missing or throwing plan gate answers <see cref="GateVerdict.Unavailable"/>.
    /// </summary>
    public static async Task<RunPlanDecision> CheckPlanAsync(
        IPlanGateService? planGate,
        Guid organizationId,
        Guid projectId,
        Guid workflowId,
        int? outputResolution,
        IReadOnlyList<WorkflowStep>? steps,
        IReadOnlyCollection<int>? chargedStepOrders,
        bool checkRunSteps,
        CancellationToken ct)
    {
        if (planGate is null)
            return new RunPlanDecision(GateOutcome.Unavailable("plan"), null);
        try
        {
            if (await planGate.CheckResolutionAsync(organizationId, outputResolution, ct) is { } resolution)
                return new RunPlanDecision(GateOutcome.Denied(resolution.Code, resolution.Message), resolution);
            if (checkRunSteps
                && await planGate.CheckRunStepsAsync(organizationId, projectId, workflowId, steps, chargedStepOrders, ct) is { } stepRefusal)
                return new RunPlanDecision(GateOutcome.Denied(stepRefusal.Code, stepRefusal.Message), stepRefusal);
            if (await planGate.CheckExecuteAsync(organizationId, ct) is { } capacity)
                return new RunPlanDecision(GateOutcome.Denied(capacity.Code, capacity.Message), capacity);
            return new RunPlanDecision(GateOutcome.Allow, null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return new RunPlanDecision(GateOutcome.Unavailable("plan"), null);
        }
    }

    /// <summary>The profile-build estimate gate, as a closed step: missing or throwing is Unavailable.</summary>
    public static Task<GateStepResult<DesignBuildGateResult>> CheckEstimateAsync(
        IDesignBuildEstimateGate? gate,
        Guid? organizationId,
        Guid projectId,
        Guid workflowId,
        RunStartRun? run,
        double? acceptEstimateCredits,
        CancellationToken ct) =>
        gate is null
            ? Task.FromResult(new GateStepResult<DesignBuildGateResult>(GateOutcome.Unavailable("profile-build estimate"), null))
            : GuardAsync("profile-build estimate", () => run is null
                ? gate.CheckAsync(organizationId, projectId, workflowId, acceptEstimateCredits, ct)
                : gate.CheckRunAsync(organizationId, projectId, workflowId, run.ExecutionId, run.SnapshotDefinitionId, acceptEstimateCredits, ct));

    /// <summary>The video-source gate, as a closed step: missing or throwing is Unavailable.</summary>
    public static Task<GateStepResult<VideoSourceRefusal>> CheckSourceAsync(
        VideoSourceGate? gate,
        Project project,
        Guid workflowId,
        IReadOnlyList<WorkflowStep>? steps,
        RunBrief? brief,
        IReadOnlyCollection<int>? chargedStepOrders,
        CancellationToken ct) =>
        gate is null
            ? Task.FromResult(new GateStepResult<VideoSourceRefusal>(GateOutcome.Unavailable("video source"), null))
            : GuardAsync("video source", () => gate.CheckAsync(project, workflowId, steps, brief, chargedStepOrders, ct));

    /// <summary>The repeat-too-demanding daily limit, as a closed step: missing or throwing is Unavailable.</summary>
    public static Task<GateStepResult<ObjectResult>> CheckTooDemandingAsync(
        VideoSourceGate? gate,
        Project project,
        Guid workflowId,
        IReadOnlyList<WorkflowStep>? steps,
        RunBrief? brief,
        IReadOnlyCollection<int>? chargedStepOrders,
        CancellationToken ct) =>
        gate is null
            ? Task.FromResult(new GateStepResult<ObjectResult>(GateOutcome.Unavailable("video source"), null))
            : GuardAsync("video source", () => gate.CheckTooDemandingLimitAsync(project, workflowId, steps, brief, chargedStepOrders, ct));

    /// <summary>The credit preflight, as a closed step: missing or throwing is Unavailable.</summary>
    public static async Task<GateStepResult<WorkflowExecutionPreflightResult>> CheckPreflightAsync(
        IWorkflowExecutionPreflight? preflight,
        Func<Task<WorkflowExecutionPreflightResult>> call,
        CancellationToken ct)
    {
        if (preflight is null)
            return new GateStepResult<WorkflowExecutionPreflightResult>(GateOutcome.Unavailable("credit preflight"), null);
        return await GuardAsync("credit preflight", call);
    }

    /// <summary>Runs a gate, reporting a thrown (non-cancellation) failure as Unavailable rather than letting it through.</summary>
    public static async Task<GateStepResult<T>> GuardAsync<T>(string dependency, Func<Task<T?>> gate) where T : class
    {
        try
        {
            return new GateStepResult<T>(GateOutcome.Allow, await gate());
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return new GateStepResult<T>(GateOutcome.Unavailable(dependency), null);
        }
    }

    /// <summary>
    /// Hands a refusal to the ambient detectors and returns it <b>unchanged</b> (T-020). The detector's
    /// methods return <c>void</c>, so there is no value it could substitute for the caller's own refusal;
    /// a null result (the run may be queued) is not a refusal and reports nothing.
    /// </summary>
    private ActionResult? Refused(ActionResult? result, Project project, string? code)
    {
        if (result is not null)
        {
            _signals.ObserveRefusal(new RefusalObservation(
                "workflow.run_start",
                currentUser.OrganizationId ?? Guid.Empty,
                currentUser.UserId,
                project.Id,
                StatusOf(result),
                code));
        }

        return result;
    }

    /// <summary>The HTTP status an <see cref="ActionResult"/> will answer with; 200 for one that sets none.</summary>
    private static int StatusOf(ActionResult result) => result switch
    {
        ObjectResult objectResult => objectResult.StatusCode ?? StatusCodes.Status200OK,
        StatusCodeResult statusResult => statusResult.StatusCode,
        _ => StatusCodes.Status200OK
    };

    /// <summary>The B7 verdict over an explicit step list, converted exactly as <see cref="WorkflowExecutionPreflight"/> does.</summary>
    private async Task<WorkflowExecutionPreflightResult> PriceStepsAsync(
        IWorkflowCostEstimator estimator, IReadOnlyList<WorkflowStep> steps, IReadOnlyCollection<int>? chargedStepOrders, int? outputResolution, CancellationToken ct)
    {
        if (!estimator.BillingEnabled)
            return WorkflowExecutionPreflightResult.AllowedResult;

        WorkflowStep[] ordered = [.. steps.OrderBy(s => s.StepOrder)];
        WorkflowPreflightResult preflight = chargedStepOrders is null
            ? await estimator.PreflightAsync(currentUser.OrganizationId, ordered, outputResolution, ct)
            : await estimator.PreflightChargedAsync(currentUser.OrganizationId, ordered, chargedStepOrders, outputResolution, ct);
        if (!preflight.Refused)
            return WorkflowExecutionPreflightResult.AllowedResult with { RequiredMillis = preflight.Estimate.RequiredMillis };

        WorkflowCostEstimate cost = preflight.Estimate;
        return new WorkflowExecutionPreflightResult(
            false,
            false,
            ToCredits(cost.RequiredMillis),
            ToCredits(preflight.BalanceMillis),
            ToCredits(cost.LowMillis),
            ToCredits(cost.HighMillis),
            cost.HasHistory,
            ToCredits(cost.TypicalMillis),
            ToCredits(cost.FixedMaxMillis));
    }

    /// <summary>Millicredits to the whole-credit unit the billing endpoints report (as <c>WorkflowsController.ToCredits</c>).</summary>
    private static double ToCredits(long millis) => millis / 1000.0;
}
