using static ReelBolt.Engine.Agentic.TimelineAnswers;
using static ReelBolt.Engine.Agentic.TimelineApplyAnswers;
using static ReelBolt.Engine.Agentic.TimelineJson;
using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using ReelBolt.Engine.Agentic;
using static ReelBolt.Engine.Agentic.TimelineCompileKit;
using ReelBolt.Shared.Inference;
using ReelBolt.Inference.Api.Agents.Tools;
using ReelBolt.Inference.Api.Controllers;
using ReelBolt.Inference.Api.Controllers.Dto;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Auth;
using ReelBolt.Inference.Api.Services.Billing;
using ReelBolt.Inference.Api.Services.Outputs;
using ReelBolt.Inference.Api.Services.Editing;
using ReelBolt.Inference.Api.Services.EditTimelines;
using ReelBolt.Inference.Api.Services.Follow;
using ReelBolt.Inference.Api.Services.ObjectAnalysis;
using ReelBolt.Inference.Api.Services.Workflows;
using ReelBolt.Shared.Auth;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Editing.Proposals;
using ReelBolt.Shared.Tenancy;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.Shared.Workflows.RunTimeline.Tools;
using ValidationResult = ReelBolt.Shared.Editing.ValidationResult;

namespace ReelBolt.Inference.Api.Services.Assistant;

/// <summary>
/// The MCP host of the shared timeline tools: bound to one edit timeline of one project, re-authorized per call (View for reads,
/// Edit for writes; a foreign or unknown project or timeline is one "not_found" answer), and every write lands in the caller's one
/// open staged change set (<see cref="EditTimelineChangeSet"/>) for that timeline, never in the document. The tools themselves
/// are the S09 <see cref="TimelineAgentTools"/>, unchanged: ids and words only.
/// </summary>
public sealed class McpTimelineSessions
{
    /// <summary>The most write calls one user may make in one project per minute.</summary>
    public const int WritesPerMinute = TimelineToolStoreLimits.WritesPerMinute;

    /// <summary>The most read calls one user may make in one project per minute: generous, a guard against a runaway loop, not a quota.</summary>
    public const int ReadsPerMinute = 600;

    private readonly ConcurrentDictionary<(Guid User, Guid Project), Queue<DateTime>> _reads = new();

    /// <summary>Takes one read from the rolling minute of this user and project; false when the window is full.</summary>
    public bool TryTakeRead(Guid userId, Guid projectId, DateTime now)
    {
        Queue<DateTime> window = _reads.GetOrAdd((userId, projectId), _ => new Queue<DateTime>());
        lock (window)
        {
            while (window.Count > 0 && window.Peek() <= now.AddMinutes(-1))
                window.Dequeue();
            if (window.Count >= ReadsPerMinute)
                return false;
            window.Enqueue(now);
            return true;
        }
    }

    internal sealed class Session(StagedTimelineHost host, Guid changeSetId, DateTime now)
    {
        public StagedTimelineHost Host { get; } = host;
        public Guid ChangeSetId { get; } = changeSetId;
        public DateTime LastUsed { get; set; } = now;
        public SemaphoreSlim Gate { get; } = new(1, 1);
    }
}

/// <summary>Builds the MCP timeline tools for one call and runs them against the caller's session.</summary>
public sealed partial class McpTimelineToolFactory(
    InferenceApiDbContext db, IProjectAccessService access, McpTimelineSessions sessions, ILogger<McpTimelineToolFactory> logger,
    ReelBolt.Inference.Api.Services.Storage.IFileStorageService? storage = null,
    IEditorAgentLoop? specialistLoop = null,
    Microsoft.Extensions.Options.IOptionsMonitor<EditorAgentsOptions>? editorAgents = null,
    ReelBolt.Inference.Api.Services.Billing.INonWorkflowChargeService? charges = null,
    ReelBolt.Inference.Api.Services.Avatars.IMediaEgressCallPermission? egress = null,
    EditProposalRateLimiter? rateLimiter = null,
    IAgentChatClientProvider? chatClients = null,
    Microsoft.Extensions.Options.IOptionsMonitor<EditingRetentionOptions>? retention = null,
    IWorkflowExecutionService? executions = null,
    IOrganizationEntitlements? entitlements = null,
    IWorkflowCostEstimator? costEstimator = null,
    TimeProvider? clock = null,
    IOutputLinkService? outputLinks = null,
    ITimelineToolStore? toolStore = null,
    Microsoft.Extensions.Options.IOptions<ReelBolt.Shared.Analysis.ScreeningOptions>? screening = null)
{
    private readonly ITimelineToolStore _toolStore = toolStore ?? new EfTimelineToolStore(db, storage, logger, retention);

    private TimelineToolRunner CreateRunner() => new(_toolStore, new TimelineToolDelegates(
        CompileAsync: async (projectId, batches, document, view, fps, aliases, ct) =>
        {
            (List<EditProposalGroupResponse> groups, List<string> rejected) =
                await CompileAsync(db, storage, logger, projectId, batches, document, view, fps, ct, aliases);
            return ([.. groups.Select(ToProposalGroup)], rejected);
        },
        PrepareAnchorViewAsync: (projectId, document, view, actions, ct) =>
            PrepareAnchorViewAsync(db, projectId, document, view, actions, ct),
        ReconcileAsync: (projectId, document, ct) => TimelineAnchorAttachment.ReconcileAsync(db, projectId, document, ct),
        ValidateAsync: (projectId, document, ct) => ValidateDocumentAsync(projectId, document, ct),
        UnplacedAnchorsAsync: (projectId, document, ct) => UnplacedAnchorsJsonAsync(projectId, document, ct)));

    private static TimelineProposalGroup ToProposalGroup(EditProposalGroupResponse response) => new(
        response.Label, response.Ops, response.TouchedItemIds, response.TouchesUserOwned, response.Reason,
        response.Cuts?.Select(c => new TimelineProposalCut(c.ItemId, c.StartSec, c.EndSec)).ToList());

    private async Task<IReadOnlyList<(string Path, string Message)>> ValidateDocumentAsync(Guid projectId, EditTimeline document, CancellationToken ct)
    {
        EditTimelineValidationContext context =
            await new EditTimelineValidationContextBuilder(db, storage!, logger).BuildAsync(projectId, document, ct);
        ValidationResult validation = EditTimelineValidator.Validate(document, context);
        return [.. validation.Violations.Select(v => (v.Path, v.Message))];
    }
    public const string ReadTimelineDescription = TimelineToolShapes.ReadTimelineDescription;

    public const string ListTimelineChangesDescription = TimelineToolShapes.ListTimelineChangesDescription;

    public const string ApplyTimelineChangesDescription = TimelineToolShapes.ApplyTimelineChangesDescription;

    public const string RejectTimelineChangesDescription = TimelineToolShapes.RejectTimelineChangesDescription;

    public const string RenderTimelineDescription = TimelineToolShapes.RenderTimelineDescription;

    public const string GetTimelineRenderDescription = TimelineToolShapes.GetTimelineRenderDescription;

    public const string CreateEditTimelineDescription = TimelineToolShapes.CreateEditTimelineDescription;

    public const string FollowSubjectDescription = TimelineToolShapes.FollowSubjectDescription;

    public const string ApplyRegionEffectDescription = TimelineToolShapes.ApplyRegionEffectDescription;

    public const string CreateEditTimelineFromRunDescription = TimelineToolShapes.CreateEditTimelineFromRunDescription;

    /// <summary>When to consult, and how the cost is shown (published as the tool's description).</summary>
    public const string AskSpecialistDescription = TimelineToolShapes.AskSpecialistDescription;

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    /// <summary>The agent name of a change set staged over MCP (an agent kind, kept for old rows; the shown name is <c>ClientLabel</c>).</summary>
    public const string McpAgent = "Claude";

    private static readonly TimelineAgentTools Tools = new();

    private static readonly IReadOnlyDictionary<string, Func<AIFunction>> Builders = new Dictionary<string, Func<AIFunction>>(StringComparer.Ordinal)
    {
        ["ReadTimeline"] = () => AIFunctionFactory.Create(TimelineToolShapes.ReadTimelineShape, "ReadTimeline", ReadTimelineDescription),
        ["DescribeTimelineItem"] = () => AIFunctionFactory.Create(Tools.DescribeTimelineItem),
        ["ListTimelineChanges"] = () => AIFunctionFactory.Create(TimelineToolShapes.ListTimelineChangesShape, "ListTimelineChanges", ListTimelineChangesDescription),
        ["CheckTimeline"] = () => AIFunctionFactory.Create(Tools.CheckTimeline),
        [McpTimelineCatalog.CreateEditTimeline] = () => AIFunctionFactory.Create(TimelineToolShapes.CreateEditTimelineShape, McpTimelineCatalog.CreateEditTimeline, CreateEditTimelineDescription),
        [McpTimelineCatalog.CreateEditTimelineFromRun] = () => AIFunctionFactory.Create(TimelineToolShapes.CreateEditTimelineFromRunShape, McpTimelineCatalog.CreateEditTimelineFromRun, CreateEditTimelineFromRunDescription),
        [McpTimelineCatalog.ApplyTimelineChanges] = () => AIFunctionFactory.Create(TimelineToolShapes.ApplyTimelineChangesShape, McpTimelineCatalog.ApplyTimelineChanges, ApplyTimelineChangesDescription),
        [McpTimelineCatalog.RejectTimelineChanges] = () => AIFunctionFactory.Create(TimelineToolShapes.RejectTimelineChangesShape, McpTimelineCatalog.RejectTimelineChanges, RejectTimelineChangesDescription),
        [McpTimelineCatalog.RenderTimeline] = () => AIFunctionFactory.Create(TimelineToolShapes.RenderTimelineShape, McpTimelineCatalog.RenderTimeline, RenderTimelineDescription),
        [McpTimelineCatalog.GetTimelineRender] = () => AIFunctionFactory.Create(TimelineToolShapes.GetTimelineRenderShape, McpTimelineCatalog.GetTimelineRender, GetTimelineRenderDescription),
        [McpTimelineCatalog.ApplyTimelineOps] = () => AIFunctionFactory.Create(TimelineToolShapes.ApplyTimelineOpsShape, McpTimelineCatalog.ApplyTimelineOps, ApplyTimelineOpsDescription),
        ["KeepSpans"] = () => AIFunctionFactory.Create(Tools.KeepSpans),
        ["RemoveSpan"] = () => AIFunctionFactory.Create(Tools.RemoveSpan),
        ["PlaceMusic"] = () => AIFunctionFactory.Create(Tools.PlaceMusic),
        ["PlaceSound"] = () => AIFunctionFactory.Create(Tools.PlaceSound),
        ["AddTitle"] = () => AIFunctionFactory.Create(Tools.AddTitle),
        ["AddGraphicAsset"] = () => AIFunctionFactory.Create(Tools.AddGraphicAsset),
        ["SetLook"] = () => AIFunctionFactory.Create(Tools.SetLook),
        ["AddMove"] = () => AIFunctionFactory.Create(Tools.AddMove),
        ["AddRamp"] = () => AIFunctionFactory.Create(Tools.AddRamp),
        ["AddFlash"] = () => AIFunctionFactory.Create(Tools.AddFlash),
        [McpTimelineCatalog.FollowSubject] = () => AIFunctionFactory.Create(Tools.FollowSubject, McpTimelineCatalog.FollowSubject, FollowSubjectDescription),
        [McpTimelineCatalog.ApplyRegionEffect] = () => AIFunctionFactory.Create(Tools.ApplyRegionEffect, McpTimelineCatalog.ApplyRegionEffect, ApplyRegionEffectDescription),
        [McpTimelineCatalog.PinScreen] = () => AIFunctionFactory.Create(TimelineToolShapes.PinScreenShape, McpTimelineCatalog.PinScreen, PinScreenDescription),
        [McpTimelineCatalog.ApplySilenceTrim] = () => AIFunctionFactory.Create(TimelineToolShapes.ApplySilenceTrimShape, McpTimelineCatalog.ApplySilenceTrim, ApplySilenceTrimDescription),
        ["ReviseItem"] = () => AIFunctionFactory.Create(Tools.ReviseItem),
        ["RemoveItem"] = () => AIFunctionFactory.Create(Tools.RemoveItem),
        ["AddNote"] = () => AIFunctionFactory.Create(Tools.AddNote),
        [McpTimelineCatalog.AskSpecialist] = () => AIFunctionFactory.Create(TimelineToolShapes.AskSpecialistShape, McpTimelineCatalog.AskSpecialist, AskSpecialistDescription)
    };

    /// <summary>The test seam: every catalog tool's declaration, built exactly as <see cref="Create"/> builds it.</summary>
    internal static IReadOnlyDictionary<string, Func<AIFunction>> Declarations =>
        McpTimelineCatalog.All.ToDictionary(name => name, name => Builder(name), StringComparer.Ordinal);

    /// <summary>The thirty timeline tools, bound to this call's user and page context.</summary>
    public IReadOnlyList<AIFunction> Create(AssistantToolContext context) =>
        [.. McpTimelineCatalog.All.Select(name => (AIFunction)new McpTimelineFunction(BuilderFor(name)(), name, context, this))];

    private const string StagedKey = TimelineStagedSet.StagedKey;
    private const string WritesKey = TimelineStagedSet.WritesKey;
    internal const string RevisionKey = TimelineStagedSet.RevisionKey;
    internal const string ActionsKey = StagedKey;

    private static List<DateTime> WriteTimes(string? outcomeJson) => TimelineStagedSet.WriteTimes(outcomeJson);

    private static readonly JsonSerializerOptions StagedJson = TimelineStagedSet.StagedJson;

    internal static List<string?[]?>? StagedBoundOf(string? outcomeJson) => TimelineStagedSet.StagedBoundOf(outcomeJson);

    internal const string SeqKey = TimelineStagedSet.SeqKey;
    internal const string NextSeqKey = TimelineStagedSet.NextSeqKey;
    internal const string OpsAfterSeqKey = TimelineStagedSet.OpsAfterSeqKey;

    internal static int OpsAfterSeqOf(string? outcomeJson) => TimelineStagedSet.OpsAfterSeqOf(outcomeJson);

    internal static List<int> StagedSeqOf(string? outcomeJson, int count) => TimelineStagedSet.StagedSeqOf(outcomeJson, count);

    internal static int NextSeqOf(string? outcomeJson, List<int> seqs) => TimelineStagedSet.NextSeqOf(outcomeJson, seqs);

    private static List<TimelineAction>? ReadStaged(EditTimelineChangeSet? row) => TimelineStagedSet.ReadActions(row?.OutcomeJson);

    private const string Conflict = "\0conflict";
    private const string RateLimited = "\0rate";

    /// <summary>Test seam: runs after the open row was read and the tool ran, before the staged set is written.</summary>
    internal Func<Task>? BeforeStage { get; set; }

    internal async Task<string> RunAsync(AIFunction inner, string name, AssistantToolContext context, AIFunctionArguments arguments, CancellationToken ct)
    {
        // The staged row is guarded by optimistic concurrency: a write that lost a race re-reads the row and runs once more, then answers busy.
        for (int attempt = 0; attempt < 2; attempt++)
        {
            string answer = await RunOnceAsync(inner, name, context, arguments, ct);
            if (string.Equals(answer, RateLimited, StringComparison.Ordinal))
                return Fail("rate_limited");
            if (!string.Equals(answer, Conflict, StringComparison.Ordinal))
                return answer;
            db.ChangeTracker.Clear();
        }

        return Fail("busy");
    }

    private async Task<string> RunOnceAsync(AIFunction inner, string name, AssistantToolContext context, AIFunctionArguments arguments, CancellationToken ct)
    {
        bool write = !McpTimelineCatalog.IsRead(name);
        try
        {
            Guid? targetProject = context.ProjectId;
            if (name == McpTimelineCatalog.CreateEditTimelineFromRun && ReadString(arguments, "projectId") is { } givenProject)
            {
                if (!Guid.TryParse(givenProject, out Guid parsedProject))
                    return Fail("project_required");
                if (targetProject is { } openProject && openProject != parsedProject)
                    return Fail("not_found");
                targetProject = parsedProject;
            }

            if (targetProject is not { } projectId)
                return Fail("project_required");

            // The content gate runs first on every call, read or write: a project under a quarantine marker or an output hold, or one whose
            // marker cannot be read, is answered as absent (the same answer as a foreign project), never as a distinct refusal.
            try
            {
                // The same two checks the other assistant tools make: the project's quarantine marker, and the output hold (CSAM, or unreadable).
                DateTime? quarantinedAt = await db.Projects.IgnoreQueryFilters().AsNoTracking()
                    .Where(p => p.Id == projectId).Select(p => p.ContentQuarantinedAt).FirstOrDefaultAsync(ct);
                if (quarantinedAt is not null || (await OutputGate.ReadAsync(db, projectId, ct)).IsActive)
                    return Fail("not_found");
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
            {
                logger.LogWarning(ex, "The MCP timeline gate could not read the project marker.");
                return Fail("not_found");
            }

            // Re-authorized on this call: a foreign or unknown project, or too little access, is the same one answer.
            ProjectAccessResult granted = await access.GetAsync(projectId, write ? ProjectPermission.Edit : ProjectPermission.View, ct);
            if (!granted.IsFound)
                return Fail("not_found");

            DateTime now = DateTime.UtcNow;

            // The rate window is checked before any work: a read takes its slot from the rolling minute, a write looks at the staged rows.
            if (write ? await _toolStore.WriteWindowFullAsync(context.UserId, projectId, McpAgent, now, ct) : !sessions.TryTakeRead(context.UserId, projectId, now))
                return RateLimited;

            if (IsAnalysisTool(name))
                return await RunAnalysisAsync(name, projectId, arguments, context, ct);

            if (McpTimelineCatalog.CreatesTimeline(name))
                return await CreateTimelineAsync(name, projectId, context.UserId, granted.Project?.OrganizationId ?? Guid.Empty, now, arguments, ct);

            Guid? requested = null;
            AIFunctionArguments forwarded = new();
            foreach ((string key, object? value) in arguments)
            {
                if (string.Equals(key, McpTimelineCatalog.TimelineArgument, StringComparison.Ordinal))
                {
                    string? text = value is JsonElement { ValueKind: JsonValueKind.String } e ? e.GetString() : value as string;
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        if (!Guid.TryParse(text, out Guid parsed))
                            return Fail("not_found");
                        requested = parsed;
                    }

                    continue;
                }

                forwarded[key] = value;
            }

            // The argument wins; else the timeline the call's context has open; else the newest one of the project.
            Guid? wanted = requested ?? context.EditTimelineId;
            TimelineToolDocument? timeline = await _toolStore.FindTimelineAsync(projectId, wanted, ct);
            if (timeline is null)
                return Fail("not_found");

            Guid organizationId = granted.Project?.OrganizationId ?? Guid.Empty;

            if (name is McpTimelineCatalog.RenderTimeline or McpTimelineCatalog.GetTimelineRender or McpTimelineCatalog.ApplyTimelineOps)
            {
                EditTimelineEntity? entity = await db.EditTimelines.AsNoTracking()
                    .FirstOrDefaultAsync(t => t.Id == timeline.Id && t.ProjectId == projectId && t.DeletedAt == null, ct);
                if (entity is null)
                    return Fail("not_found");
                if (name == McpTimelineCatalog.RenderTimeline)
                    return await RenderTimelineAsync(projectId, entity, granted, arguments, context, ct);
                if (name == McpTimelineCatalog.GetTimelineRender)
                    return await GetTimelineRenderAsync(projectId, entity, arguments, context, ct);
                return await ApplyTimelineOpsAsync(
                    projectId, entity, forwarded, context.UserId, organizationId, context.ClientLabel, now, ct);
            }

            TimelineOpenSession opened = await CreateRunner().OpenAsync(timeline, projectId, context.UserId, McpAgent, now, ct);
            if (opened.Document is not { } document)
                return Fail("timeline_unreadable");

            double fps = opened.Fps;
            TimelineToolChangeSet? open = opened.Open;
            if (name == McpTimelineCatalog.ApplySilenceTrim)
            {
                EditTimelineEntity? entity = await db.EditTimelines.AsNoTracking()
                    .FirstOrDefaultAsync(t => t.Id == timeline.Id && t.ProjectId == projectId && t.DeletedAt == null, ct);
                if (entity is null)
                    return Fail("not_found");
                return await RunApplySilenceTrimAsync(
                    projectId, entity, document, open, opened.View!, forwarded, context.UserId,
                    organizationId, context.ClientLabel, now, ct);
            }
            (EditProposalView view, AIFunctionArguments anchorArguments, Dictionary<string, string> anchorAliases, string? anchorRefusal) =
                await ResolveAnchorArgumentsAsync(name, forwarded, projectId, document, opened.View!, fps, ct);
            if (anchorRefusal is not null)
                return anchorRefusal;
            // The stored actions are put on the document as it is now, by what they pointed at; one whose target is gone is dropped and reported.
            List<TimelineAction> stored = [.. opened.Stored];
            List<int> storedSeq = [.. opened.StoredSeq];
            int nextSeq = opened.NextSeq;
            (List<TimelineAction> staged, List<string> dropped, List<int> keptIndex) = TimelineActionBindings.Rebind(stored, opened.Bound, view);
            List<int> keptSeq = [.. keptIndex.Select(i => storedSeq[i])];
            McpTimelineSessions.Session session = new(new StagedTimelineHost(staged), open?.Id ?? Guid.NewGuid(), now);

            await session.Gate.WaitAsync(ct);
            try
            {
                int batchesBefore = (await session.Host.ListBatchesAsync(ct)).Count;

                if (McpTimelineCatalog.DecidesChangeSet(name))
                {
                    Guid? requestedChangeSetId = null;
                    if (ReadString(arguments, "changeSetId") is { Length: > 0 } rawChangeSetId)
                    {
                        if (!Guid.TryParse(rawChangeSetId, out Guid parsedChangeSet))
                            return Fail("not_found");
                        requestedChangeSetId = parsedChangeSet;
                    }

                    if (name == McpTimelineCatalog.ApplyTimelineChanges)
                    {
                        _ = TryReadInt(arguments, "baseRevision", out int baseRevision);
                        int? seen = TryReadInt(arguments, "changeSetSeen", out int changeSetSeen) ? changeSetSeen : null;
                        return await CreateRunner().ApplyAsync(new TimelineApplyRequest(
                            projectId, timeline.Id, timeline.Revision, document, view, fps, context.UserId, organizationId, McpAgent,
                            now, requestedChangeSetId, baseRevision, seen, open), ct);
                    }

                    return await CreateRunner().RejectAsync(new TimelineRejectRequest(
                        projectId, timeline.Id, context.UserId, organizationId, McpAgent, now, requestedChangeSetId, open), ct);
                }

                if (name == McpTimelineCatalog.AskSpecialist)
                {
                    EditTimelineEntity? entity = await db.EditTimelines.AsNoTracking()
                        .FirstOrDefaultAsync(t => t.Id == timeline.Id && t.ProjectId == projectId && t.DeletedAt == null, ct);
                    if (entity is null)
                        return Fail("not_found");
                    return await AskSpecialistAsync(session, open, projectId, entity, document, view, fps, dropped, keptSeq, nextSeq, context, granted, forwarded, now, ct);
                }

                object? raw;
                string text;
                if (name is McpTimelineCatalog.FollowSubject or McpTimelineCatalog.ApplyRegionEffect)
                {
                    text = await RunTrackToolAsync(name, session, document, view, forwarded, projectId, ct);
                }
                else if (name == McpTimelineCatalog.PinScreen)
                {
                    text = await RunPinScreenAsync(session, document, view, forwarded, projectId, ct);
                }
                else
                {
                    using (TimelineStepAmbient.Enter(session.Host))
                        raw = await inner.InvokeAsync(InnerArguments(name, anchorArguments), ct);
                    text = TimelineActionCap.NormalizeCap(raw switch
                    {
                        null => string.Empty,
                        string s => s,
                        JsonElement el when el.ValueKind == JsonValueKind.String => el.GetString() ?? string.Empty,
                        JsonElement el => el.GetRawText(),
                        _ => JsonSerializer.Serialize(raw)
                    });
                }
                foreach ((string alias, string anchorId) in anchorAliases)
                    text = text.Replace($"\"{alias}\"", $"\"{anchorId}\"", StringComparison.Ordinal);

                if (!write)
                    return await WithPendingAsync(name, text, forwarded, view, await session.Host.ListBatchesAsync(ct), document, fps, dropped, projectId, ct);

                if (!text.Contains("\"ok\":true", StringComparison.Ordinal))
                    return text;

                // A write that names an id the document does not offer is refused here, before anything is staged.
                IReadOnlyList<TimelineBatch> all = await session.Host.ListBatchesAsync(ct);
                (_, List<string> newRejected) = await CompileAsync(
                    db, storage, logger, projectId, all.Skip(batchesBefore).ToList(), document, view, fps, ct, anchorAliases);
                if (newRejected.Any(IsUnknownId))
                    return FailReason("unknown_id");
                // Any other reason the compile refused the change: answered, never staged and called ok.
                if (newRejected.Count > 0)
                    return new JsonObject
                    {
                        ["ok"] = false,
                        ["error"] = "not_applicable",
                        ["reason"] = "not_applicable",
                        ["detail"] = "<untrusted>" + OverlayTextSanitizer.Sanitize(newRejected[0], 200) + "</untrusted>"
                    }.ToJsonString();

                if (BeforeStage is { } hook)
                    await hook();
                List<TimelineAction> allActions = [.. all.SelectMany(batch => batch.Actions)];
                List<TimelineAction> stagedActions = WithAnchorWords(allActions, keptSeq.Count, anchorAliases ?? new Dictionary<string, string>());
                TimelineStageOutcome stageOutcome = await CreateRunner().StageActionsAsync(new TimelineStageActionsRequest(
                    projectId, timeline.Id, timeline.Revision, document, view, fps, context.UserId, organizationId, McpAgent,
                    context.ClientLabel, session.ChangeSetId, now, open, keptSeq, nextSeq, allActions, stagedActions, dropped, anchorAliases), ct);
                return stageOutcome switch
                {
                    TimelineStageOutcome.Staged => text,
                    TimelineStageOutcome.RateLimited => RateLimited,
                    _ => Conflict
                };
            }
            finally
            {
                session.Gate.Release();
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            logger.LogWarning(ex, "The MCP timeline tool {Tool} failed.", name);
            return Fail("internal");
        }
    }

    internal sealed class SpecialistHost(
        InferenceApiDbContext db, EditProposalRateLimiter? rateLimiter, string viewText, Guid? org, ReelBolt.Shared.Inference.ResolvedInferenceProvider? provider,
        EditTimelineEntity timeline, ITimelineHost sessionHost, bool viaApiKey = false) : ISpecialistHost
    {
        public async Task<bool> PaidToolsAllowedAsync(Guid userId, CancellationToken ct) =>
            viaApiKey || (await db.ApplicationUsers.AsNoTracking()
                .Where(u => u.Id == userId)
                .Select(u => (bool?)u.McpPaidToolsEnabled)
                .FirstOrDefaultAsync(ct) ?? false);

        public async Task<int> RunsTodayAsync(Guid userId, Guid projectId, CancellationToken ct)
        {
            DateTime since = DateTime.UtcNow.AddDays(-1);
            string[] agents = [EditProposalAgents.Grade, EditProposalAgents.Sfx, EditProposalAgents.Graphics];
            return await db.EditTimelineChangeSets.AsNoTracking().CountAsync(
                c => c.UserId == userId && c.ProjectId == projectId && c.CreatedAt > since && c.Status == EditChangeSetStatus.Expired && agents.Contains(c.Agent), ct);
        }

        public async Task<(bool Full, int RetryAfterSeconds)> PeekAttemptWindowAsync(Guid userId, Guid projectId, CancellationToken ct)
        {
            if (rateLimiter is null)
                return (true, 60); // no limiter: fail closed
            EditProposalRateState state = await rateLimiter.PeekAsync(db, userId, projectId, ct);
            return (state.Full, state.RetryAfterSeconds);
        }

        public Task<SpecialistTarget?> ResolveAsync(Guid projectId, Guid timelineId, string agent, IReadOnlyList<string> scopeIds, bool mediaAllowed, CancellationToken ct)
        {
            // Scope is ids only and must be aliases the person's own timeline view offers; anything else is absent.
            if (timelineId != timeline.Id || projectId != timeline.ProjectId)
                return Task.FromResult<SpecialistTarget?>(null);
            foreach (string id in scopeIds)
            {
                if (!System.Text.RegularExpressions.Regex.IsMatch(viewText, @"(?<![A-Za-z0-9])" + System.Text.RegularExpressions.Regex.Escape(id) + @"(?![A-Za-z0-9])"))
                    return Task.FromResult<SpecialistTarget?>(null);
            }

            string view = scopeIds.Count == 0 ? viewText : viewText + "\nFocus on these ids only: " + string.Join(", ", scopeIds);
            return Task.FromResult<SpecialistTarget?>(new SpecialistTarget(view, org, provider, timeline.Revision));
        }

        public async Task<(bool Acquired, int RetryAfterSeconds)> TryCountAttemptAsync(Guid userId, Guid projectId, Guid timelineId, string agent, CancellationToken ct)
        {
            if (rateLimiter is null)
                return (false, 60);
            int baseRevision = await db.EditTimelines.Where(t => t.Id == timelineId && t.ProjectId == projectId).Select(t => t.Revision).FirstOrDefaultAsync(ct);
            EditTimelineChangeSet counted = new()
            {
                Id = Guid.NewGuid(),
                ProjectId = projectId,
                TimelineId = timelineId,
                UserId = userId,
                Agent = agent.Length > 16 ? agent[..16] : agent,
                BaseRevision = baseRevision,
                Status = EditChangeSetStatus.Expired,
                OwnerInstance = EditChangeSets.InstanceId
            };
            (bool acquired, EditProposalRateState state, bool busy) = await rateLimiter.TryAcquireAsync(db, counted, ct);
            return (acquired && !busy, state.RetryAfterSeconds);
        }
    }

    private static string? Text(object? value) =>
        value is JsonElement { ValueKind: JsonValueKind.String } e ? e.GetString() : value as string;

    /// <summary>
    /// AskSpecialist: estimate (no confirm, nothing written), else hold, one bounded specialist turn on THIS session's host so its
    /// writes land in the same open change set, metered settle. Never retried on a staging conflict (that would spend twice).
    /// </summary>
    private async Task<string> AskSpecialistAsync(
        McpTimelineSessions.Session session, TimelineToolChangeSet? open, Guid projectId, EditTimelineEntity timeline, EditTimeline document,
        EditProposalView view, double fps, List<string> dropped, List<int> keptSeq, int nextSeq, AssistantToolContext context, ProjectAccessResult granted, AIFunctionArguments args, DateTime now, CancellationToken ct)
    {
        if (specialistLoop is null || editorAgents is null)
            return Fail("unavailable");

        string? craft = args.TryGetValue("craft", out object? c) ? Text(c) : null;
        string? instruction = args.TryGetValue("instruction", out object? i) ? Text(i) : null;
        string? quote = args.TryGetValue("quote", out object? q) ? Text(q) : null;
        List<string> scope = [];
        if (args.TryGetValue("scope", out object? sc) && sc is JsonElement { ValueKind: JsonValueKind.Array } arr)
            scope.AddRange(arr.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString() ?? string.Empty));

        string? agent = SpecialistCrafts.AgentOf(craft);
        ReelBolt.Shared.Inference.ResolvedInferenceProvider? provider = null;
        if (agent is not null && chatClients is not null)
        {
            try
            {
                provider = await chatClients.ResolveProviderAsync(EditProposalAgents.AgentTypeOf(agent), null, ct);
            }
            catch (ReelBolt.Shared.Inference.ModelUnpricedException)
            {
                provider = null;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                provider = null;
            }
        }

        SpecialistHost host = new(db, rateLimiter, view.Text, granted.Project?.OrganizationId, provider, timeline, session.Host, context.Initiator == ExecutionInitiator.Api);
        SpecialistAskService service = new(host, specialistLoop, editorAgents, charges, egress);
        SpecialistAskResult result;
        int batchesBeforeTurn = (await session.Host.ListBatchesAsync(ct)).Count;
        using (EditorAgentLoop.UseHost(session.Host))
            result = await service.AskAsync(projectId, timeline.Id, context.UserId, craft, instruction, scope, quote, ct,
                context.Initiator == ExecutionInitiator.Api ? ReelBolt.Inference.Api.Services.Avatars.MediaEgressVia.PublicApi : ReelBolt.Inference.Api.Services.Avatars.MediaEgressVia.Mcp);

        if (result.Status == SpecialistAskStatus.Done && result.StagedChanges > 0)
        {
            // The turn is paid for: a lost race or a full write window never drops it. Restage the same batches (no model call) from a fresh read of the open row.
            TimelineStageOutcome outcome = TimelineStageOutcome.Conflict;
            TimelineToolChangeSet? current = open;
            McpTimelineSessions.Session stageSession = session;
            List<string> stageDropped = dropped;
            List<int> stageKeptSeq = keptSeq;
            int stageNextSeq = nextSeq;
            List<TimelineAction> specialistActions = [.. (await session.Host.ListBatchesAsync(ct)).Skip(batchesBeforeTurn).SelectMany(b => b.Actions)];
            for (int attempt = 0; attempt < 4 && outcome != TimelineStageOutcome.Staged; attempt++)
            {
                if (attempt > 0)
                {
                    await Task.Delay(attempt * 250, ct);
                    db.ChangeTracker.Clear();
                    current = await _toolStore.FindOpenChangeSetAsync(projectId, timeline.Id, context.UserId, McpAgent, DateTime.UtcNow, ct);

                    // Rebuild from the fresh row: what a concurrent write staged in between stays as it is, with its numbers, and the
                    // specialist's actions go after it under new numbers. Nothing already staged is dropped or renumbered.
                    List<TimelineAction> freshStored = [.. (current?.Actions ?? [])];
                    List<int> freshSeq = [.. (current?.Seqs ?? TimelineStagedSet.StagedSeqOf(current?.OutcomeJson, freshStored.Count))];
                    stageNextSeq = current?.NextSeq ?? TimelineStagedSet.NextSeqOf(current?.OutcomeJson, freshSeq);
                    (List<TimelineAction> freshStaged, stageDropped, List<int> freshKept) = TimelineActionBindings.Rebind(freshStored, current?.Bound, view);
                    stageKeptSeq = [.. freshKept.Select(i => freshSeq[i])];
                    stageSession = new McpTimelineSessions.Session(new StagedTimelineHost([.. freshStaged, .. specialistActions]), current?.Id ?? session.ChangeSetId, DateTime.UtcNow);
                }

                List<TimelineAction> allActions = [.. (await stageSession.Host.ListBatchesAsync(ct)).SelectMany(b => b.Actions)];
                outcome = await CreateRunner().StageActionsAsync(new TimelineStageActionsRequest(
                    projectId, timeline.Id, timeline.Revision, document, view, fps, context.UserId, granted.Project?.OrganizationId ?? Guid.Empty,
                    McpAgent, context.ClientLabel, stageSession.ChangeSetId, DateTime.UtcNow, current, stageKeptSeq, stageNextSeq,
                    allActions, allActions, stageDropped, null), ct);
            }

            if (outcome != TimelineStageOutcome.Staged)
                return Fail(outcome == TimelineStageOutcome.RateLimited ? "rate_limited" : "busy");
        }

        return new JsonObject
        {
            ["ok"] = result.Status is SpecialistAskStatus.Estimate or SpecialistAskStatus.Done,
            ["status"] = result.Status.ToString().ToLowerInvariant(),
            ["code"] = result.Code,
            ["httpStatus"] = result.HttpStatus,
            ["message"] = result.Message,
            ["estimatedCredits"] = result.EstimatedCredits,
            ["creditsUsed"] = result.CreditsUsed,
            ["summary"] = result.Summary,
            ["staged"] = result.StagedChanges,
            ["quote"] = result.Quote,
            ["reasons"] = result.Reasons is null ? null : new JsonArray([.. result.Reasons.Select(r => (JsonNode?)JsonValue.Create(r))])
        }.ToJsonString();
    }


    /// <summary>True for a compile refusal that says an id the write named is not one the document offers.</summary>
    private static bool IsUnknownId(string rejection) =>
        rejection.EndsWith("is not an offered item", StringComparison.Ordinal)
        || rejection.EndsWith("is not an offered sound file", StringComparison.Ordinal)
        || rejection.EndsWith("is not an offered line", StringComparison.Ordinal)
        || rejection.EndsWith("is not an offered moment", StringComparison.Ordinal)
        || rejection.Contains("is not a line of", StringComparison.Ordinal)
        || rejection.Contains("is not an offered line:", StringComparison.Ordinal);

    /// <summary>Compiles actions into the groups the editor reviews: the one compile path, used for staging, for the unknown-id check and for reads.</summary>
    internal static async Task<(List<EditProposalGroupResponse> Groups, List<string> Rejected)> CompileAsync(
        InferenceApiDbContext db, ReelBolt.Inference.Api.Services.Storage.IFileStorageService? storage, ILogger logger, Guid projectId,
        IReadOnlyList<TimelineBatch> batches, EditTimeline document, EditProposalView view, double fps, CancellationToken ct,
        IReadOnlyDictionary<string, string>? aliasToAnchor = null)
    {
        Queue<(EditProposalGroup? Group, string? Why)> follows = new();
        foreach (TimelineAction action in batches.SelectMany(b => b.Actions).Where(a => a.Kind == TimelineActionKind.FollowSubject))
            follows.Enqueue(await CompileFollowSubjectAsync(db, storage, logger, projectId, action, document, view, ct));

        (List<TimelineProposalGroup> compiled, List<string> rejected) = TimelineActionCompile.Compile(
            batches, document, view, fps, FollowFallback(follows));

        List<EditProposalGroupResponse> groups = [.. compiled.Select(ToResponse)];
        StampAnchorIntents(groups, batches.SelectMany(b => b.Actions), view, aliasToAnchor ?? new Dictionary<string, string>());
        return (groups, rejected);
    }

    /// <summary>The hosted FollowSubject results, consumed only by a FollowSubject action so every other kind keeps its own position.</summary>
    internal static Func<TimelineAction, (EditProposalGroup? Group, string? Why)?> FollowFallback(
        Queue<(EditProposalGroup? Group, string? Why)> follows) =>
        action => action.Kind == TimelineActionKind.FollowSubject && follows.Count > 0 ? follows.Dequeue() : null;

    private static EditProposalGroupResponse ToResponse(TimelineProposalGroup g) => new(
        g.Label,
        g.Ops,
        g.TouchedItemIds,
        g.TouchesUserOwned,
        g.Reason,
        g.Cuts is { Count: > 0 } ? g.Cuts.Select(c => new EditProposalCutResponse(c.ItemId, c.StartSec, c.EndSec)).ToList() : null);

    private static readonly System.Text.RegularExpressions.Regex TrackIdPattern =
        new("^(r|g)([0-9]{1,6})$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private static string TrackFailure(string code, string message) =>
        new JsonObject { ["ok"] = false, ["error"] = code, ["message"] = message }.ToJsonString();

    /// <summary>
    /// The two tools whose data path needs the run's VideoAnalyze artifact: the caller names an engine track id (<c>r{n}</c> or
    /// <c>g{n}</c>) and this resolves the analysis result of the clip's own source, then stages the same action kind the run host
    /// would. A clip with no analysis, a track the analysis does not hold, or a track made from another video is its own sentence.
    /// </summary>
    private async Task<string> RunTrackToolAsync(
        string name, McpTimelineSessions.Session session, EditTimeline document, EditProposalView view,
        AIFunctionArguments arguments, Guid projectId, CancellationToken ct)
    {
        string? anchorAlias = ReadString(arguments, "anchor");
        if (string.IsNullOrWhiteSpace(anchorAlias))
            return Fail("id_required");
        if (!TryAnchor(anchorAlias, view, document, out Item anchor, out _))
            return Fail("unknown_id");
        if (anchor is not MediaClip clip)
            return TrackFailure("not_a_clip", $"{name}: {anchorAlias} is not a video clip.");
        string? reason = ReadString(arguments, "reason");

        if (name == McpTimelineCatalog.FollowSubject)
        {
            string? subject = ReadString(arguments, "subject");
            if (string.IsNullOrWhiteSpace(subject))
                return Fail("id_required");
            (Guid? stepResultId, string? code, string? message) = await ResolveAnalysisAsync(projectId, clip, subject, follow: true, ct);
            if (stepResultId is null)
                return TrackFailure(code!, message!);
            return await StageTrackActionAsync(
                session.Host, TimelineActionKind.FollowSubject, [subject.Trim(), anchorAlias, stepResultId.Value.ToString()],
                new Dictionary<string, string>(StringComparer.Ordinal), reason);
        }

        string? region = ReadString(arguments, "region");
        if (string.IsNullOrWhiteSpace(region))
            return Fail("id_required");
        string? effect = ReadString(arguments, "effect");
        string word = (effect ?? "").Trim().ToLowerInvariant();
        if (word.Length == 0)
            return Fail("effect_required");
        if (!EditTimelineValidator.RegionEffectWords.Contains(word))
            return TrackFailure("unknown_effect", $"ApplyRegionEffect: '{word}' is not an effect word.");
        (Guid? analysis, string? regionCode, string? regionMessage) = await ResolveAnalysisAsync(projectId, clip, region, follow: false, ct);
        if (analysis is null)
            return TrackFailure(regionCode!, regionMessage!);
        return await StageTrackActionAsync(
            session.Host, TimelineActionKind.ApplyRegionEffect, [region.Trim(), anchorAlias, analysis.Value.ToString()],
            new Dictionary<string, string>(StringComparer.Ordinal) { ["effect"] = word }, reason);
    }

    private static async Task<string> StageTrackActionAsync(
        ITimelineHost host, TimelineActionKind kind, IReadOnlyList<string> ids, IReadOnlyDictionary<string, string> words, string? reason)
    {
        TimelineLane? lane = TimelineActionKinds.DefaultLane(kind);
        if (lane is null)
            return Fail("no_lane");
        if (host.WritableLanes is not { } writable || !writable.Contains(lane.Value))
            return Fail("lane_not_writable");
        if (!host.TryReserveAction())
            return Fail("too_many_actions");

        string cleanReason = string.IsNullOrWhiteSpace(reason) ? "" : OverlayTextSanitizer.Sanitize(reason, TimelineAction.MaxReasonLength);
        TimelineAction action = new(kind, lane.Value, ids, words, "", cleanReason, host.AgentName, host.StepId);
        TimelineCommitResult result = await host.CommitAsync([action], await host.HeadRevisionAsync(CancellationToken.None), CancellationToken.None);
        if (!result.Ok)
        {
            host.RefundAction();
            return Fail(result.Refusal == TimelineRefusalReason.LaneNotWritable ? "lane_not_writable" : "not_staged");
        }

        return new JsonObject
        {
            ["ok"] = true,
            ["applied"] = new JsonArray([.. result.Applied.Select(a => (JsonNode?)JsonValue.Create(a))]),
            ["dropped"] = new JsonArray(),
            ["revision"] = result.Revision
        }.ToJsonString();
    }

    /// <summary>
    /// Finds the project's VideoAnalyze result whose artifact holds the named track for the clip's own source. Newest first, bounded,
    /// held results skipped; nothing is guessed when no artifact carries it.
    /// </summary>
    private async Task<(Guid? StepResultId, string? Code, string? Message)> ResolveAnalysisAsync(
        Guid projectId, MediaClip clip, string trackId, bool follow, CancellationToken ct)
    {
        string track = trackId.Trim();
        System.Text.RegularExpressions.Match match = TrackIdPattern.Match(track);
        if (!match.Success)
            return (null, "unknown_track", "Ids and words only: name a tracked subject or region id like r2 or g3.");
        bool insertRegion = match.Groups[1].Value == "r";
        if (!follow && insertRegion)
            return (null, "unknown_track", "That is not a segmentation region; name a segmentation track like g3.");
        if (storage is null)
            return (null, "analysis_unavailable", "The analysis could not be read right now. Try again in a moment.");

        string prefix = SegmentationTrackIdLookup.ArtifactPrefix(projectId);
        List<(Guid Id, string? Key)> rows = await db.WorkflowStepResults.AsNoTracking()
            .Where(r => r.WorkflowExecution.ProjectId == projectId
                && r.WorkflowStep.StepType == StepType.VideoAnalyze
                && r.ArtifactStorageKey != null
                && r.ArtifactStorageKey.StartsWith(prefix))
            .OrderByDescending(r => r.CompletedAt ?? r.ExecutedAt)
            .Take(16)
            .Select(r => new ValueTuple<Guid, string?>(r.Id, r.ArtifactStorageKey))
            .ToListAsync(ct);
        if (rows.Count == 0)
            return (null, "no_analysis", "This clip has no video analysis yet, so there is no tracked subject or region to use. Run a video analysis first.");

        foreach ((Guid id, string? key) in rows)
        {
            if (string.IsNullOrEmpty(key) || key.Contains("..", StringComparison.Ordinal))
                continue;
            if (await OutputGate.IsResultHeldAsync(db, id, ct))
                continue;

            VideoAnalysisArtifact? artifact;
            try
            {
                await using Stream stream = await storage.DownloadAsync(projectId, key, ct);
                artifact = await SegmentationTrackIdLookup.ParseAsync(stream, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
            {
                logger.LogWarning(ex, "Could not read the video-analysis artifact of project {ProjectId}", projectId);
                continue;
            }

            if (artifact is null)
                continue;
            int? sourceIndex = insertRegion
                ? (artifact.InsertRegions ?? [])
                    .FirstOrDefault(t => t.Id == track && (!follow || string.Equals(t.Method, "feature", StringComparison.OrdinalIgnoreCase)))?.SourceIndex
                : (artifact.SegmentationTracks ?? []).FirstOrDefault(t => t.Id == track)?.SourceIndex;
            if (sourceIndex is not { } index)
                continue;
            VideoAnalysisSourceInfo? source = (artifact.Sources ?? []).FirstOrDefault(s => s.SourceIndex == index);
            if (source is null)
                continue;
            bool sameSource = clip.AssetRef.Kind == AssetRefKind.ProjectFile
                ? clip.AssetRef.ProjectFileId is { } fileId && source.ProjectFileId == fileId
                : clip.AssetRef.StepResultId is { } stepResultId && source.StepResultId == stepResultId;
            if (!sameSource)
                continue;
            return (id, null, null);
        }

        return (null, "unknown_track", follow
            ? "That subject is not in this clip's analysis."
            : "That region is not in this clip's analysis.");
    }

    private static async Task<(EditProposalGroup? Group, string? Why)> CompileFollowSubjectAsync(
        InferenceApiDbContext db, ReelBolt.Inference.Api.Services.Storage.IFileStorageService? storage, ILogger logger, Guid projectId,
        TimelineAction action, EditTimeline document, EditProposalView view, CancellationToken ct)
    {
        string anchorAlias = action.Ids.Count > 1 ? action.Ids[1] : "";
        if (!TryAnchor(anchorAlias, view, document, out Item anchor, out _))
            return (null, $"FollowSubject: '{anchorAlias}' is not an offered item");
        if (anchor is not MediaClip clip)
            return (null, $"FollowSubject: {anchorAlias} is not a video clip");
        if (action.Ids.Count < 3 || !Guid.TryParse(action.Ids[2], out Guid analysis))
            return (null, "FollowSubject: no video analysis was resolved for this subject");
        if (storage is null)
            return (null, "FollowSubject: the analysis could not be read right now");

        FollowPathService service = new(db, storage, Microsoft.Extensions.Logging.Abstractions.NullLogger<FollowPathService>.Instance);
        ObjectAnalysisResult<FollowResponse> result = await service.ComputeAsync(
            projectId, document.Id,
            new FollowRequestBody(clip.Id, null, new FollowTrackBody(analysis, action.Ids[0]), null, null, null, null), ct);
        if (!result.Succeeded)
            return (null, "FollowSubject: " + RefusalMessage(result.Refusal));
        FollowResponse response = result.Value!;
        JsonObject? transform = FollowTransform(document, clip, response.Keys);
        if (transform is null)
            return (null, $"FollowSubject: no usable camera path over {anchorAlias}");

        List<JsonObject> ops = [StagedOp(new { type = "setProperty", itemId = clip.Id, key = "transform", value = transform })];
        return (StagedGroup($"Follow the subject over {anchorAlias}", ops, [clip.Id], EditProposalView.IsUserOwned(clip), action.Reason), null);
    }

    private static string RefusalMessage(ObjectAnalysisRefusal? refusal)
    {
        if (refusal?.Body is { } body && JsonSerializer.SerializeToNode(body, Web) is JsonObject node
            && node["message"]?.GetValue<string>() is { Length: > 0 } message)
            return message;
        return "that track cannot be followed here";
    }

    /// <summary>The follow path's SOURCE-second keys as the clip's ordinary position and scale keyframes, as the editor writes them.</summary>
    private static JsonObject? FollowTransform(EditTimeline document, MediaClip clip, IReadOnlyList<FollowKeyResponse> keys)
    {
        if (clip.Hold)
            return null;
        double fps = document.Settings.Rate.Den > 0 ? document.Settings.Rate.Num / (double)document.Settings.Rate.Den : 30;
        double speed = clip.PlaybackRate > 0 && double.IsFinite(clip.PlaybackRate) ? clip.PlaybackRate : 1;
        SortedDictionary<long, FollowKeyResponse> byFrame = [];
        foreach (FollowKeyResponse key in keys)
        {
            double offset = key.SourceSec * fps - clip.SourceIn;
            double at = clip.Reverse ? clip.RecordOut - offset / speed : clip.RecordIn + offset / speed;
            if (!double.IsFinite(at))
                continue;
            long frame = (long)Math.Round(at, MidpointRounding.AwayFromZero);
            if (frame == clip.RecordOut)
                frame = clip.RecordOut - 1;
            if (frame < clip.RecordIn || frame >= clip.RecordOut)
                continue;
            byFrame[frame] = key;
        }

        if (byFrame.Count == 0)
            return null;

        long[] frames = [.. byFrame.Keys];
        Keyframed<double> Channel(Func<FollowKeyResponse, double> read) =>
            new(read(byFrame[frames[0]]), [.. frames.Select(f => new Keyframe<double>(f, read(byFrame[f]), InterpKind.Linear))]);
        JsonObject transform = clip.Transform is { } existing
            ? (JsonObject)JsonSerializer.SerializeToNode(existing, EditTimelineJson.Options)!
            : [];
        transform["positionX"] = JsonSerializer.SerializeToNode(Channel(k => k.PositionX), EditTimelineJson.Options);
        transform["positionY"] = JsonSerializer.SerializeToNode(Channel(k => k.PositionY), EditTimelineJson.Options);
        transform["scale"] = JsonSerializer.SerializeToNode(Channel(k => k.Scale), EditTimelineJson.Options);
        return transform;
    }

    /// <summary>
    /// Reads see the head document plus the pending set: the staged actions are compiled by the same path the editor review uses and
    /// laid over the answer as the changes the person will be asked about, by item id. The answer stays ids and words, fenced.
    /// </summary>
    private async Task<string> WithPendingAsync(
        string name, string readAnswer, AIFunctionArguments forwarded, EditProposalView view, IReadOnlyList<TimelineBatch> batches,
        EditTimeline document, double fps, List<string> dropped, Guid projectId, CancellationToken ct)
    {
        try
        {
            if (JsonNode.Parse(readAnswer) is not JsonObject o)
                return readAnswer;

            if (dropped.Count > 0)
                o["dropped"] = new JsonArray([.. dropped.Select(d => (JsonNode?)JsonValue.Create("<untrusted>" + OverlayTextSanitizer.Sanitize(d, 200) + "</untrusted>"))]);

            if (name == "DescribeTimelineItem" && o["ok"]?.GetValue<bool>() == false && o["error"]?.ToString() == "unknown_item")
                o = DescribeDocumentItem(forwarded, view, document) ?? o;

            (view, Dictionary<string, string> readAnchors) = await PrepareAnchorViewAsync(
                db, projectId, document, view, [.. batches.SelectMany(b => b.Actions)], ct);
            (List<EditProposalGroupResponse> groups, _) = batches.Count > 0
                ? await CompileAsync(db, storage, logger, projectId, batches, document, view, fps, ct, readAnchors)
                : ([], []);

            if (name == "DescribeTimelineItem")
                o["unplacedAnchors"] = await UnplacedAnchorsJsonAsync(projectId, document, ct);

            if (name == "CheckTimeline")
            {
                int stagedItems = o["items"]?.GetValue<int>() ?? 0;
                int documentItems = document.Tracks.Sum(t => t.Items.Count);
                o["stagedItems"] = stagedItems;
                o["documentItems"] = documentItems;
                o["items"] = stagedItems + documentItems;
                JsonObject tracks = new();
                foreach (IGrouping<TrackKind, Track> g in document.Tracks.GroupBy(t => t.Kind))
                    tracks[g.Key.ToString().ToLowerInvariant()] = g.Count();
                o["tracks"] = tracks;

                EditTimeline? overlay = groups.Count == 0 ? document : ApplyStagedGroups(document, groups, fps).Document;
                if (overlay is null)
                {
                    o["violations"] = new JsonArray();
                    o["overlay"] = "not_applicable";
                }
                else
                {
                    o["overlayItems"] = new JsonArray([.. AllItems(overlay).Select(item => (JsonNode?)new JsonObject
                    {
                        ["id"] = item.Id.ToString(),
                        ["recordIn"] = item.RecordIn,
                        ["recordOut"] = item.RecordOut,
                        ["graded"] = item is MediaClip { Grade: not null }
                    })]);
                    try
                    {
                        EditTimelineValidationContext context =
                            await new EditTimelineValidationContextBuilder(db, storage!, logger).BuildAsync(projectId, overlay, ct);
                        ValidationResult validation = EditTimelineValidator.Validate(overlay, context);
                        o["violations"] = new JsonArray([.. validation.Violations.Select(v => (JsonNode?)new JsonObject
                        {
                            ["path"] = v.Path,
                            ["message"] = Fence(v.Message, 300)
                        })]);
                        if (!validation.IsValid)
                        {
                            o["ok"] = false;
                            o["error"] = "invalid_document";
                            o["code"] = "DOCUMENT_INVALID";
                        }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
                    {
                        logger.LogWarning(ex, "CheckTimeline could not validate the timeline.");
                        o["ok"] = false;
                        o["error"] = "validation_unavailable";
                        o["violations"] = new JsonArray();
                    }
                }

                o["unplacedAnchors"] = await UnplacedAnchorsJsonAsync(projectId, overlay ?? document, ct);
            }

            if (name == "ReadTimeline")
            {
                o["unplacedAnchors"] = await UnplacedAnchorsJsonAsync(projectId, document, ct);
                o["document"] = "<untrusted>" + OverlayTextSanitizer.Sanitize(view.Text, 6000) + "</untrusted>";
                o["documentNote"] = "The document is read-only here. Ids in the document view (i1.., e1.., x1..) are the ids the write tools take; your writes are staged for the person to review.";

                (long From, long To, bool Invalid) window = WindowOf(forwarded, fps);
                if (window.Invalid)
                {
                    o["ok"] = false;
                    o["error"] = "invalid_window";
                }
                else if (window.From != 0 || window.To != long.MaxValue)
                {
                    EditTimeline effective = groups.Count == 0 ? document : ApplyStagedGroups(document, groups, fps).Document ?? document;
                    o["window"] = WindowAnswer(window.From, window.To, effective, view);
                }
            }

            if (name == "ListTimelineChanges")
            {
                JsonNode? diff = await RevisionDiffAsync(document, forwarded, view, ct);
                if (diff is not null)
                    o["diff"] = diff;
                o["unplacedAnchors"] = await UnplacedAnchorsJsonAsync(projectId, document, ct);
            }

            if (batches.Count == 0)
                return o.ToJsonString();

            Dictionary<Guid, string> aliasOf = view.ItemAliases.GroupBy(p => p.Value).ToDictionary(g => g.Key, g => g.First().Key);
            IEnumerable<(string Label, List<string> Items)> pending = groups.Select(g => (
                OverlayTextSanitizer.Sanitize(g.Label, 160),
                g.TouchedItemIds.Select(i => aliasOf.GetValueOrDefault(i)).OfType<string>().Distinct().ToList()));

            if (name == "DescribeTimelineItem")
            {
                HashSet<string> asked = forwarded.Values.Select(v => v is JsonElement { ValueKind: JsonValueKind.String } e ? e.GetString() : v as string)
                    .OfType<string>().ToHashSet(StringComparer.Ordinal);
                pending = pending.Where(p => p.Items.Any(asked.Contains));
            }

            List<(string Label, List<string> Items)> list = pending.ToList();
            if (list.Count == 0 && name == "DescribeTimelineItem")
                return o.ToJsonString();

            o["pending"] = new JsonArray([.. list.Select(p => (JsonNode)new JsonObject
            {
                ["change"] = "<untrusted>" + p.Label + "</untrusted>",
                ["items"] = new JsonArray([.. p.Items.Select(i => (JsonNode?)JsonValue.Create(i))])
            })]);
            if (name == "CheckTimeline")
            {
                o["pendingOverlaps"] = new JsonArray([.. list.SelectMany(p => p.Items).GroupBy(i => i).Where(g => g.Count() > 1)
                    .Select(g => (JsonNode?)JsonValue.Create(g.Key))]);
            }

            return o.ToJsonString();
        }
        catch (JsonException)
        {
            return readAnswer;
        }
    }

    private static AIFunctionArguments InnerArguments(string name, AIFunctionArguments forwarded)
    {
        bool strip = name is "ReadTimeline" or "ListTimelineChanges";
        if (!strip)
            return forwarded;

        AIFunctionArguments inner = new();
        foreach ((string key, object? value) in forwarded)
        {
            if (name == "ReadTimeline" && key is "fromFrame" or "toFrame" or "fromSec" or "toSec")
                continue;
            if (name == "ListTimelineChanges" && key == "sinceRevision")
                continue;
            inner[key] = value;
        }

        return inner;
    }

    /// <summary>
    /// The document with the compiled staged groups laid over it, applied exactly as <see cref="TimelineToolRunner.ApplyAsync"/>
    /// commits them: every group's cuts first, in group order, then every group's ops, in group order. A refused cut or op
    /// returns the refusal and leaves the document untouched.
    /// </summary>
    private static (EditTimeline? Document, PrimitiveRefusal? Refusal, List<JsonObject> Program) ApplyStagedGroups(
        EditTimeline document, List<EditProposalGroupResponse> groups, double fps) =>
        TimelineToolRunner.ApplyStagedGroups(document, [.. groups.Select(ToProposalGroup)], fps);

    private static (long From, long To, bool Invalid) WindowOf(AIFunctionArguments arguments, double fps)
    {
        bool hasFromFrame = TryReadLong(arguments, "fromFrame", out long fromFrame);
        bool hasToFrame = TryReadLong(arguments, "toFrame", out long toFrame);
        if (hasFromFrame || hasToFrame)
        {
            long from = hasFromFrame ? fromFrame : 0;
            long to = hasToFrame ? toFrame : long.MaxValue;
            return (from, to, from < 0 || (to != long.MaxValue && to < from));
        }

        bool hasFromSec = TryReadDouble(arguments, "fromSec", out double fromSec);
        bool hasToSec = TryReadDouble(arguments, "toSec", out double toSec);
        if (!hasFromSec && !hasToSec)
            return (0, long.MaxValue, false);

        if ((hasFromSec && (double.IsNaN(fromSec) || double.IsInfinity(fromSec) || fromSec < 0))
            || (hasToSec && (double.IsNaN(toSec) || double.IsInfinity(toSec) || toSec < 0)))
            return (0, 0, true);

        long fromFrameSec = hasFromSec ? (long)Math.Round(fromSec * fps) : 0;
        long toFrameSec = hasToSec ? (long)Math.Round(toSec * fps) : long.MaxValue;
        return (fromFrameSec, toFrameSec, toFrameSec != long.MaxValue && toFrameSec < fromFrameSec);
    }

    private static JsonObject WindowAnswer(long from, long to, EditTimeline document, EditProposalView view)
    {
        Dictionary<Guid, string> aliasOf = view.ItemAliases.GroupBy(p => p.Value).ToDictionary(g => g.Key, g => g.First().Key);
        JsonArray items = [];
        foreach (Track track in document.Tracks)
        {
            foreach (Item item in track.Items.Where(i => i.RecordIn < to && i.RecordOut > from))
            {
                JsonObject entry = new()
                {
                    ["id"] = item.Id.ToString(),
                    ["track"] = track.Kind.ToString().ToLowerInvariant(),
                    ["kind"] = item.GetType().Name,
                    ["recordIn"] = item.RecordIn,
                    ["recordOut"] = item.RecordOut
                };
                if (aliasOf.TryGetValue(item.Id, out string? alias))
                    entry["item"] = alias;
                if (SourceWindowOf(item) is { } source)
                {
                    entry["sourceIn"] = source.In;
                    entry["sourceOut"] = source.Out;
                    entry["playbackRate"] = source.Rate;
                    entry["reverse"] = source.Reverse;
                    entry["hold"] = source.Hold;
                }

                items.Add(entry);
            }
        }

        return new JsonObject
        {
            ["fromFrame"] = from,
            ["toFrame"] = to == long.MaxValue ? null : to,
            ["count"] = items.Count,
            ["items"] = items
        };
    }

    /// <summary>
    /// The source window an item reads, resolved the way the renderer resolves it: a hold reads one source frame; a forward or
    /// reversed clip reads <c>RecordOut - RecordIn</c> frames of source scaled by its playback rate (a reverse clip plays that
    /// window from its high edge down to <see cref="MediaClip.SourceIn"/>). A compound or multicam clip reads at 1x.
    /// </summary>
    private static (long In, long Out, double Rate, bool Reverse, bool Hold)? SourceWindowOf(Item item)
    {
        long recordLength = item.RecordOut - item.RecordIn;
        switch (item)
        {
            case MediaClip clip:
                {
                    double rate = clip.PlaybackRate > 0 && double.IsFinite(clip.PlaybackRate) ? clip.PlaybackRate : 1.0;
                    if (clip.Hold)
                        return (clip.SourceIn, clip.SourceIn + 1, rate, clip.Reverse, true);
                    long sourceLength = (long)Math.Round(recordLength * rate, MidpointRounding.AwayFromZero);
                    return (clip.SourceIn, clip.SourceIn + Math.Max(1, sourceLength), rate, clip.Reverse, false);
                }
            case CompoundClip compound:
                return (compound.SourceIn, compound.SourceIn + Math.Max(1, recordLength), 1.0, false, false);
            case MulticamClip multicam:
                return (multicam.SourceIn, multicam.SourceIn + Math.Max(1, recordLength), 1.0, false, false);
            default:
                return null;
        }
    }

    private static IEnumerable<Item> AllItems(EditTimeline document) =>
        document.Tracks.SelectMany(t => t.Items)
            .Concat((document.Sequences ?? []).SelectMany(s => s.Tracks).SelectMany(t => t.Items));

    private async Task<JsonNode?> RevisionDiffAsync(
        EditTimeline head, AIFunctionArguments arguments, EditProposalView view, CancellationToken ct)
    {
        int current = await db.EditTimelines.AsNoTracking()
            .Where(t => t.Id == head.Id)
            .Select(t => t.Revision)
            .FirstOrDefaultAsync(ct);
        if (current < 1)
            return null;

        bool hasSince = TryReadInt(arguments, "sinceRevision", out int since);
        if (hasSince && (since < 1 || since > current))
            return new JsonObject { ["ok"] = false, ["error"] = "invalid_since_revision", ["headRevision"] = current };

        int from = since;
        string? fromJson = null;
        if (hasSince)
        {
            fromJson = from == current
                ? null
                : await db.EditTimelineSnapshots.AsNoTracking()
                    .Where(s => s.TimelineId == head.Id && s.Revision == from)
                    .Select(s => s.DocumentJson)
                    .FirstOrDefaultAsync(ct);
            if (from != current && fromJson is null)
                return new JsonObject { ["ok"] = false, ["error"] = "revision_snapshot_missing", ["revision"] = from };
        }
        else
        {
            (int Revision, string DocumentJson)? previous = await db.EditTimelineSnapshots.AsNoTracking()
                .Where(s => s.TimelineId == head.Id && s.Revision < current)
                .OrderByDescending(s => s.Revision)
                .Select(s => (ValueTuple<int, string>?)new ValueTuple<int, string>(s.Revision, s.DocumentJson))
                .FirstOrDefaultAsync(ct);
            if (previous is not { } row)
                return new JsonObject { ["fromRevision"] = current, ["toRevision"] = current, ["added"] = new JsonArray(), ["removed"] = new JsonArray(), ["changed"] = new JsonArray() };
            from = row.Revision;
            fromJson = row.DocumentJson;
        }

        EditTimeline? before = from == current
            ? head
            : JsonSerializer.Deserialize<EditTimeline>(fromJson!, EditTimelineJson.Options);
        if (before is null)
            return new JsonObject { ["ok"] = false, ["error"] = "revision_unreadable", ["revision"] = from };

        Dictionary<Guid, (string Track, Item Item)> beforeItems = ItemsOf(before);
        Dictionary<Guid, (string Track, Item Item)> afterItems = ItemsOf(head);
        Dictionary<Guid, string> aliasOf = view.ItemAliases.GroupBy(p => p.Value).ToDictionary(g => g.Key, g => g.First().Key);

        JsonArray added = [];
        JsonArray removed = [];
        JsonArray changed = [];
        foreach ((Guid id, (string Track, Item Item)) in afterItems)
        {
            if (!beforeItems.TryGetValue(id, out (string Track, Item Item) prior))
            {
                added.Add(Entry(id, Track, aliasOf));
                continue;
            }

            List<string> fields = ChangedFields(prior.Item, Item);
            if (fields.Count > 0)
            {
                JsonObject entry = Entry(id, Track, aliasOf);
                entry["fields"] = new JsonArray([.. fields.Select(f => (JsonNode?)JsonValue.Create(f))]);
                changed.Add(entry);
            }
        }

        foreach ((Guid id, (string Track, Item Item)) in beforeItems)
        {
            if (!afterItems.ContainsKey(id))
                removed.Add(Entry(id, Track, aliasOf));
        }

        return new JsonObject
        {
            ["fromRevision"] = from,
            ["toRevision"] = current,
            ["added"] = added,
            ["removed"] = removed,
            ["changed"] = changed
        };
    }

    private static JsonObject Entry(Guid id, string track, IReadOnlyDictionary<Guid, string> aliasOf)
    {
        JsonObject entry = new()
        {
            ["id"] = id.ToString(),
            ["track"] = track.ToLowerInvariant()
        };
        if (aliasOf.TryGetValue(id, out string? alias))
            entry["item"] = alias;
        return entry;
    }

    private static Dictionary<Guid, (string Track, Item Item)> ItemsOf(EditTimeline document)
    {
        Dictionary<Guid, (string Track, Item Item)> items = [];
        IEnumerable<Track> tracks = document.Tracks.Concat((document.Sequences ?? []).SelectMany(s => s.Tracks));
        foreach (Track track in tracks)
        {
            foreach (Item item in track.Items)
                items.TryAdd(item.Id, (track.Kind.ToString(), item));
        }

        return items;
    }

    private static List<string> ChangedFields(Item before, Item after)
    {
        JsonObject? a = JsonSerializer.SerializeToNode(before, EditTimelineJson.Options) as JsonObject;
        JsonObject? b = JsonSerializer.SerializeToNode(after, EditTimelineJson.Options) as JsonObject;
        if (a is null || b is null)
            return [];

        return [.. a.Select(p => p.Key).Concat(b.Select(p => p.Key)).Distinct(StringComparer.Ordinal)
            .Where(key => !JsonNode.DeepEquals(a[key], b[key]))];
    }

    private static bool TryReadLong(AIFunctionArguments arguments, string key, out long value)
    {
        value = 0;
        if (!arguments.TryGetValue(key, out object? raw) || raw is null)
            return false;
        switch (raw)
        {
            case JsonElement { ValueKind: JsonValueKind.Number } element when element.TryGetInt64(out long parsed):
                value = parsed;
                return true;
            case int number:
                value = number;
                return true;
            case long number:
                value = number;
                return true;
            default:
                return long.TryParse(Convert.ToString(raw, System.Globalization.CultureInfo.InvariantCulture), out value);
        }
    }

    private static bool TryReadDouble(AIFunctionArguments arguments, string key, out double value)
    {
        value = 0;
        if (!arguments.TryGetValue(key, out object? raw) || raw is null)
            return false;
        switch (raw)
        {
            case JsonElement { ValueKind: JsonValueKind.Number } element when element.TryGetDouble(out double parsed):
                value = parsed;
                return true;
            case double number:
                value = number;
                return true;
            case int number:
                value = number;
                return true;
            case long number:
                value = number;
                return true;
            default:
                return double.TryParse(Convert.ToString(raw, System.Globalization.CultureInfo.InvariantCulture),
                    System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out value);
        }
    }

    /// <summary>The answer for an item that is in the document (named by its view id, i1..), when the staged set does not hold it.</summary>
    private static JsonObject? DescribeDocumentItem(AIFunctionArguments forwarded, EditProposalView view, EditTimeline document)
    {
        string? asked = forwarded.Values.Select(v => v is JsonElement { ValueKind: JsonValueKind.String } e ? e.GetString() : v as string)
            .FirstOrDefault(v => v is not null && view.ItemAliases.ContainsKey(v.Trim()))?.Trim();
        if (asked is null)
            return null;
        Guid id = view.ItemAliases[asked];
        foreach (Track track in document.Tracks)
        {
            Item? item = track.Items.FirstOrDefault(i => i.Id == id);
            if (item is null)
                continue;
            return new JsonObject
            {
                ["ok"] = true,
                ["item"] = asked,
                ["source"] = "document",
                ["kind"] = item.GetType().Name,
                ["track"] = track.Kind.ToString().ToLowerInvariant(),
                ["name"] = "<untrusted>" + OverlayTextSanitizer.Sanitize(item.Name, 120) + "</untrusted>"
            };
        }

        return null;
    }

    private const string DefaultTimelineName = "Untitled timeline";

    private static readonly IReadOnlyDictionary<string, TimelineRenderPreset> RenderPresets =
        new Dictionary<string, TimelineRenderPreset>(StringComparer.OrdinalIgnoreCase)
        {
            ["hd1080p16x9"] = TimelineRenderPreset.Hd1080p16x9,
            ["uhd4k16x9"] = TimelineRenderPreset.Uhd4k16x9,
            ["vertical9x16"] = TimelineRenderPreset.Vertical9x16,
            ["square1x1"] = TimelineRenderPreset.Square1x1,
            ["portrait4x5"] = TimelineRenderPreset.Portrait4x5,
            ["master"] = TimelineRenderPreset.Master,
            ["audioonly"] = TimelineRenderPreset.AudioOnly
        };

    private static readonly IReadOnlyDictionary<string, TimelineRenderCaptions> RenderCaptions =
        new Dictionary<string, TimelineRenderCaptions>(StringComparer.OrdinalIgnoreCase)
        {
            ["none"] = TimelineRenderCaptions.None,
            ["burnin"] = TimelineRenderCaptions.BurnIn,
            ["sidecar"] = TimelineRenderCaptions.Sidecar,
            ["both"] = TimelineRenderCaptions.Both
        };

    private static string RefusalJson(int status, object body)
    {
        JsonObject answer = JsonSerializer.SerializeToNode(body, Web) as JsonObject ?? [];
        answer["ok"] = false;
        answer["status"] = status;
        answer["error"] = answer["code"]?.GetValue<string>() ?? (status == StatusCodes.Status400BadRequest ? "invalid" : "refused");
        return answer.ToJsonString();
    }

    private static string EstimateUnavailable() => new JsonObject
    {
        ["ok"] = false,
        ["error"] = "estimate_unavailable",
        ["status"] = StatusCodes.Status503ServiceUnavailable,
        ["code"] = "ESTIMATE_UNAVAILABLE",
        ["message"] = "The cost estimate of this render is unavailable right now, so it cannot be started. Try again shortly."
    }.ToJsonString();

    private static string EstimateNotAccepted(EditTimelineRenderEstimateResponse estimate, double acceptFigure)
    {
        double credits = estimate.Credits ?? 0;
        var body = new
        {
            ok = false,
            error = "estimate_not_accepted",
            status = StatusCodes.Status409Conflict,
            code = "ESTIMATE_NOT_ACCEPTED",
            message = System.FormattableString.Invariant(
                $"This render is estimated at {credits:0.##} credits. Call RenderTimeline again with acceptEstimateCredits={acceptFigure:0.##} or more to start it."),
            acceptEstimateCredits = acceptFigure,
            credits,
            creditsLow = estimate.CreditsLow,
            creditsHigh = estimate.CreditsHigh,
            estimateSeconds = estimate.EstimateSeconds,
            balanceCredits = estimate.BalanceCredits,
            affordable = estimate.Affordable,
            estimate
        };
        return JsonSerializer.SerializeToNode(body, Web)?.ToJsonString() ?? "{}";
    }

    private static string InvalidArgument(string message) => new JsonObject
    {
        ["ok"] = false,
        ["error"] = "invalid_argument",
        ["message"] = message
    }.ToJsonString();

    private static bool TryReadRenderRange(object? raw, out TimelineRenderRange? range)
    {
        range = null;
        if (raw is null)
            return true;
        if (raw is TimelineRenderRange typed)
        {
            range = typed;
            return true;
        }
        if (raw is not JsonElement { ValueKind: JsonValueKind.Object } element)
            return false;

        long? inFrame = null, outFrame = null;
        foreach (JsonProperty property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, "inFrame", StringComparison.OrdinalIgnoreCase) && property.Value.TryGetInt64(out long i))
                inFrame = i;
            else if (string.Equals(property.Name, "outFrame", StringComparison.OrdinalIgnoreCase) && property.Value.TryGetInt64(out long o))
                outFrame = o;
        }

        if (inFrame is not { } start || outFrame is not { } end)
            return false;
        range = new TimelineRenderRange(start, end);
        return true;
    }

    /// <summary>
    /// RenderTimeline: pins the caller's revision, then queues the one hidden TimelineRender run through the same
    /// server-side start as <c>POST …/edit-timelines/{id}/render</c>. Nothing is written before the plan and credit gates.
    /// </summary>
    private async Task<string> RenderTimelineAsync(
        Guid projectId, EditTimelineEntity timeline, ProjectAccessResult granted, AIFunctionArguments arguments, AssistantToolContext context, CancellationToken ct)
    {
        if (executions is null)
            return Fail("unavailable");
        if (!TryReadInt(arguments, "baseRevision", out int baseRevision))
            return InvalidArgument("baseRevision must be the timeline revision you read");
        if (baseRevision != timeline.Revision)
        {
            return new JsonObject
            {
                ["ok"] = false,
                ["error"] = "conflict",
                ["status"] = StatusCodes.Status409Conflict,
                ["code"] = "STALE_BASE",
                ["baseRevision"] = baseRevision,
                ["currentRevision"] = timeline.Revision,
                ["message"] = $"The timeline is at revision {timeline.Revision}, not {baseRevision}. Re-read the timeline, then render against revision {timeline.Revision}."
            }.ToJsonString();
        }

        TimelineRenderPreset? preset = null;
        if (ReadString(arguments, "preset") is { Length: > 0 } presetName)
        {
            if (!RenderPresets.TryGetValue(presetName.Trim(), out TimelineRenderPreset chosen))
                return InvalidArgument("preset must be hd1080p16x9, uhd4k16x9, vertical9x16, square1x1, portrait4x5, master or audioOnly");
            preset = chosen;
        }

        TimelineRenderCaptions? captions = null;
        if (ReadString(arguments, "captions") is { Length: > 0 } captionsName)
        {
            if (!RenderCaptions.TryGetValue(captionsName.Trim(), out TimelineRenderCaptions chosen))
                return InvalidArgument("captions must be none, burnIn, sidecar or both");
            captions = chosen;
        }

        object? rawRange = arguments.TryGetValue("range", out object? rangeValue) ? rangeValue : null;
        if (!TryReadRenderRange(rawRange, out TimelineRenderRange? range))
            return InvalidArgument("range must be {inFrame, outFrame}");

        RenderEditTimelineRequest request = new(Revision: baseRevision, Range: range, Preset: preset, Captions: captions);
        TimeProvider time = clock ?? TimeProvider.System;

        (TimelineRenderStepConfig? prepared, int revision, string? invalidMessage, IReadOnlyList<string> invalidErrors) =
            await TimelineRenderQueue.PrepareAsync(db, time, timeline, request, ct);
        if (prepared is null)
            return RefusalJson(StatusCodes.Status400BadRequest, new { message = invalidMessage, errors = invalidErrors });

        if (await TimelineRenderQueue.CheckPlanAsync(db, entitlements, prepared, granted.Project, ct) is { } planViolation)
            return RefusalJson(planViolation.StatusCode, planViolation.ToBody());

        EditTimelineRenderEstimateResponse estimate = await TimelineRenderQueue.EstimateAsync(
            db, entitlements, charges, costEstimator, time, timeline, prepared, revision, granted.Project, ct);
        if (!TryReadDouble(arguments, "acceptEstimateCredits", out double acceptedCredits))
            acceptedCredits = double.NaN;
        if (estimate.BillingEnabled)
        {
            if (estimate.CreditsHigh is not { } high)
                return EstimateUnavailable();
            double acceptFigure = Math.Ceiling(high * 100 - 1e-9) / 100;
            if (double.IsNaN(acceptedCredits) || acceptedCredits + 1e-9 < acceptFigure)
                return EstimateNotAccepted(estimate, acceptFigure);
        }

        TimelineRenderQueue.StartResult result = await TimelineRenderQueue.QueueAsync(
            db, executions, entitlements, charges, costEstimator, time, logger,
            retention?.CurrentValue ?? new EditingRetentionOptions(), previewLimit: 0,
            projectId, timeline, granted.Project, context.UserId, context.Initiator, request, audioJobKind: null, ct);

        if (result.Status == StatusCodes.Status202Accepted && result.Body is RenderEditTimelineResponse accepted)
        {
            return new JsonObject
            {
                ["ok"] = true,
                ["executionId"] = accepted.ExecutionId.ToString()
            }.ToJsonString();
        }

        return RefusalJson(result.Status, result.Body);
    }

    /// <summary>
    /// GetTimelineRender: reads the render through the editor's one render read, then mints a short-lived output link
    /// for the finished file. No storage key, bucket or object-store URL is ever in the answer.
    /// </summary>
    private async Task<string> GetTimelineRenderAsync(
        Guid projectId, EditTimelineEntity timeline, AIFunctionArguments arguments, AssistantToolContext context, CancellationToken ct)
    {
        if (!Guid.TryParse(ReadString(arguments, "executionId"), out Guid executionId))
            return Fail("not_found");

        List<EditTimelineRenderResponse> renders = await EditTimelinesController.LoadRendersAsync(
            db, projectId, timeline.Id, c => c.AudioJobKind is null, ct);
        EditTimelineRenderResponse? render = renders.FirstOrDefault(r => r.ExecutionId == executionId);
        if (render is null)
            return Fail("not_found");

        bool failed = string.Equals(render.Status, nameof(ExecutionStatus.Failed), StringComparison.Ordinal);
        JsonObject answer = new()
        {
            ["ok"] = true,
            ["state"] = render.Status.ToLowerInvariant()
        };
        if (render.OutputFileId is { } outputFileId)
            answer["outputFileId"] = outputFileId.ToString();
        if (render.DurationSec is { } durationSec)
            answer["durationSec"] = durationSec;
        if (render.SizeBytes is { } sizeBytes)
            answer["sizeBytes"] = sizeBytes;
        if (!string.IsNullOrWhiteSpace(render.ErrorMessage))
            answer["message"] = Fence(render.ErrorMessage, 300);
        if (failed)
            answer["failureCode"] = "RENDER_FAILED";

        if (render.HasOutput && render.StepResultId is { } stepResultId && outputLinks is not null)
        {
            OutputLink link = outputLinks.Create(
                new OutputLinkTarget(projectId, OutputLinkKind.StepResult, stepResultId, null), context.UserId, TimeSpan.FromMinutes(15));
            answer["downloadUrl"] = link.Url;
            answer["expiresAt"] = link.ExpiresAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        }

        return answer.ToJsonString();
    }

    private async Task<string> CreateTimelineAsync(
        string name, Guid projectId, Guid userId, Guid organizationId, DateTime now, AIFunctionArguments arguments, CancellationToken ct)
    {
        EditTimelineSettings? settings = null;
        Guid? seedStepResultId = null;
        if (name == McpTimelineCatalog.CreateEditTimeline)
        {
            object? rawSettings = arguments.TryGetValue("settings", out object? value) ? value : null;
            if (!TimelineSettingsReader.TryReadSettings(rawSettings, out settings, out string? problem))
                return CreateFailure("invalid_settings", problem);
        }
        else
        {
            if (storage is null)
                return Fail("internal");
            if (!Guid.TryParse(ReadString(arguments, "stepResultId"), out Guid parsedStep))
                return CreateFailure("invalid_argument", "stepResultId must be a step result id");
            seedStepResultId = parsedStep;
        }

        string timelineName = ReadString(arguments, "name") is { Length: > 0 } given ? given : DefaultTimelineName;
        if (!await _toolStore.TakeWriteSlotAsync(userId, projectId, organizationId, McpAgent, now, ledger: true, ct))
            return Fail("rate_limited");

        EditTimelineCreateResult result = await EditTimelineCreationService.CreateAsync(
            db, storage!, logger, access, projectId, timelineName, settings, seedStepResultId,
            createdByUserId: null, TimeProvider.System, ct);
        string answer = CreateAnswer(result);
        if (result.Status != EditTimelineCreateStatus.Created || result.Document is not { } created)
            return answer;
        JsonObject createdAnswer = JsonNode.Parse(answer)!.AsObject();
        createdAnswer["unplacedAnchors"] = await UnplacedAnchorsJsonAsync(projectId, created, ct);
        return createdAnswer.ToJsonString();
    }

    private static bool TryReadInt(AIFunctionArguments arguments, string key, out int value)
    {
        value = 0;
        if (!arguments.TryGetValue(key, out object? raw) || raw is null)
            return false;

        static bool SetInt(int number, out int target)
        {
            target = number;
            return true;
        }

        return raw switch
        {
            JsonElement { ValueKind: JsonValueKind.Number } element when element.TryGetInt32(out value) => true,
            JsonElement { ValueKind: JsonValueKind.String } element when int.TryParse(element.GetString(), out value) => true,
            int number => SetInt(number, out value),
            long number when number is >= int.MinValue and <= int.MaxValue => SetInt((int)number, out value),
            double number when number == Math.Floor(number) && number is >= int.MinValue and <= int.MaxValue => SetInt((int)number, out value),
            _ => false
        };
    }

    private static string? ReadString(AIFunctionArguments arguments, string key)
    {
        if (!arguments.TryGetValue(key, out object? value) || value is null)
            return null;
        return value switch
        {
            JsonElement { ValueKind: JsonValueKind.String } element => element.GetString(),
            JsonElement { ValueKind: JsonValueKind.Null } => null,
            string text => text,
            Guid id => id.ToString(),
            _ => value.ToString()
        };
    }

    private static string CreateAnswer(EditTimelineCreateResult result)
    {
        switch (result.Status)
        {
            case EditTimelineCreateStatus.Created:
                JsonObject created = new()
                {
                    ["ok"] = true,
                    ["editTimelineId"] = result.Entity!.Id.ToString(),
                    ["revision"] = result.Entity.Revision
                };
                if (result.Unplaced is { Count: > 0 } unplaced)
                {
                    created["unplacedItems"] = new JsonArray([.. unplaced.Select(u => (JsonNode)new JsonObject
                    {
                        ["track"] = u.Track,
                        ["itemId"] = u.ItemId,
                        ["label"] = u.Label is null ? null : Fence(u.Label, 160),
                        ["reason"] = u.Reason
                    })]);
                }

                if (result.SeedWarning is { } seedWarning)
                {
                    created["seedWarning"] = seedWarning;
                }

                return created.ToJsonString();
            case EditTimelineCreateStatus.InvalidName:
                return CreateFailure("invalid_name", result.Message);
            case EditTimelineCreateStatus.InvalidSettings:
                return CreateFailure("invalid_settings", result.Message);
            case EditTimelineCreateStatus.MissingManifest:
                return CreateFailure("seed_no_manifest", result.Message);
            case EditTimelineCreateStatus.ManifestUnreadable:
                return CreateFailure("seed_unreadable", result.Message);
            case EditTimelineCreateStatus.StoredVersionNotFound:
                return CreateFailure("version_not_found", result.Message);
            case EditTimelineCreateStatus.CensoredSeed:
                return CreateFailure("seed_would_reveal_censored", result.Message);
            case EditTimelineCreateStatus.SeedInvalid:
                return CreateFailure("seed_invalid", result.Message);
            default:
                return Fail("not_found");
        }
    }

    /// <summary>The editor view with the stored analysis of the footage (spoken lines l1.., shots, moments), loaded the way the proposal route loads it.</summary>
    internal static async Task<EditProposalView> BuildViewAsync(
        InferenceApiDbContext db, ReelBolt.Inference.Api.Services.Storage.IFileStorageService? storage, ILogger logger,
        EditTimeline document, Guid projectId, List<(Guid Id, string Name)> audio, double fps, CancellationToken ct)
    {
        if (storage is null)
            return EditProposalView.Build(document, null, audio, fps);
        List<MediaClip> clips = document.Tracks.SelectMany(t => t.Items).OfType<MediaClip>().ToList();
        List<Guid> fileIds = clips.Select(c => c.AssetRef.ProjectFileId).OfType<Guid>().Distinct().ToList();
        List<Guid> stepIds = clips.Where(c => c.AssetRef.ProjectFileId is null && c.AssetRef.Kind == AssetRefKind.StepResult)
            .Select(c => c.AssetRef.StepResultId).OfType<Guid>().Distinct().ToList();
        ProposalFactsLoader.LoadResult loaded = await ProposalFactsLoader.LoadWithStatusAsync(db, storage, logger, projectId, fileIds, stepIds, ct);
        return EditProposalView.Build(document, null, audio, fps, loaded.Facts, ProposalFactText.DefaultMaxTranscriptChars);
    }

    /// <summary>The sound files the helpers may offer: the same servable-file filter the editor routes use (nothing quarantined).</summary>
    internal static async Task<List<(Guid Id, string Name)>> OfferedAudioAsync(InferenceApiDbContext db, Guid projectId, CancellationToken ct) =>
    [
        .. (await db.ProjectFiles.AsNoTracking()
            .Where(f => f.ProjectId == projectId && f.MimeType.StartsWith("audio/"))
            .Servable()
            .OrderBy(f => f.OriginalFileName)
            .Take(20)
            .Select(f => new { f.Id, f.OriginalFileName })
            .ToListAsync(ct)).Select(f => (f.Id, f.OriginalFileName))
    ];

    /// <summary>
    /// The body of a pending MCP set made of <paramref name="actions"/> alone, compiled against the current document: how the editor's
    /// accept keeps the actions that arrived after the person loaded the set as a set of their own.
    /// </summary>
    internal static async Task<JsonObject?> BuildBodyAsync(
        InferenceApiDbContext db, ReelBolt.Inference.Api.Services.Storage.IFileStorageService? storage, ILogger logger,
        Guid projectId, EditTimeline document, IReadOnlyList<TimelineAction> actions, IReadOnlyList<string?[]?>? bound, IReadOnlyList<int> seqs, Guid changeSetId, string? summary, CancellationToken ct)
    {
        double fps = document.Settings.Rate.Den > 0 ? document.Settings.Rate.Num / (double)document.Settings.Rate.Den : 30;
        EditProposalView view = await BuildViewAsync(db, storage, logger, document, projectId, await OfferedAudioAsync(db, projectId, ct), fps, ct);
        (view, Dictionary<string, string> anchorAliases) = await PrepareAnchorViewAsync(db, projectId, document, view, actions, ct);
        (List<TimelineAction> current, List<string> dropped, List<int> keptIndex) = TimelineActionBindings.Rebind(actions, bound, view);
        List<int> currentSeq = [.. keptIndex.Select(i => seqs[i])];
        IReadOnlyList<TimelineBatch> batches = await new StagedTimelineHost(current).ListBatchesAsync(ct);
        (List<EditProposalGroupResponse> groups, List<string> rejected) = await CompileAsync(
            db, storage, logger, projectId, batches, document, view, fps, ct, anchorAliases);
        rejected.AddRange(dropped);
        EditProposalResponse body = new(changeSetId, McpAgent, summary ?? $"{groups.Count} change(s) to review.", groups, rejected);
        JsonObject node = JsonSerializer.SerializeToNode(body, Web)!.AsObject();
        node[StagedKey] = JsonSerializer.SerializeToNode(current, StagedJson);
        node[TimelineActionBindings.BoundKey] = JsonSerializer.SerializeToNode(current.Select(a => TimelineActionBindings.BindingsFor(a, view)).ToList(), StagedJson);
        node[SeqKey] = JsonSerializer.SerializeToNode(currentSeq, StagedJson);
        node[NextSeqKey] = (seqs.Count == 0 ? 0 : seqs.Max()) + 1;
        node[RevisionKey] = currentSeq.Count == 0 ? 0 : currentSeq.Max();
        return node;
    }

    /// <summary>The actions staged on a row's outcome, in order (empty for a row that is not an MCP set).</summary>
    internal static List<TimelineAction> StagedActionsOf(string? outcomeJson) =>
        TimelineStagedSet.StagedActionsOf(outcomeJson);

    private static string StateWord(EditChangeSetStatus status) => status.ToString().ToLowerInvariant();

}

/// <summary>One published timeline tool: the shared tool plus the optional <c>editTimelineId</c> argument, run through the MCP host.</summary>
internal sealed class McpTimelineFunction(AIFunction inner, string name, AssistantToolContext context, McpTimelineToolFactory factory)
    : DelegatingAIFunction(inner)
{
    private JsonElement? _schema;

    public override JsonElement JsonSchema => _schema ??= TimelineToolShapes.WithTimelineArgument(base.JsonSchema);

    protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken) =>
        await factory.RunAsync(InnerFunction, name, context, arguments, cancellationToken);
}
