using System.Text.Json;
using System.Text.Json.Nodes;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Editing.Proposals;
using ReelBolt.Shared.Workflows.RunTimeline;

namespace ReelBolt.Engine.Agentic;

/// <summary>One accept-or-reject unit as the runner builds it: the label, the op JSON it compiles to, the items it touches and its cuts.</summary>
public sealed record TimelineProposalGroup(
    string Label,
    JsonElement Ops,
    IReadOnlyList<Guid> TouchedItemIds,
    bool TouchesUserOwned,
    string? Reason,
    IReadOnlyList<TimelineProposalCut>? Cuts = null);

/// <summary>A content cut inside one clip, in source seconds.</summary>
public sealed record TimelineProposalCut(Guid ItemId, double StartSec, double EndSec);

/// <summary>The staged body JSON, shaped exactly like the hosted <c>EditProposalResponse</c> it replaces.</summary>
public sealed record TimelineProposalBody(
    Guid ProposalId,
    string Agent,
    string Summary,
    IReadOnlyList<TimelineProposalGroup> Groups,
    IReadOnlyList<string> Rejected,
    object? ModelLabel = null,
    object? Disclosure = null,
    object? Grounding = null,
    bool AnalysisAvailable = false,
    object? Did = null,
    object? Asked = null,
    int SwapsRefused = 0,
    object? NeedsAnalysis = null);

/// <summary>The callbacks the runner needs but that cannot move out of the hosted host: compile, anchor view, reconcile, validation and the unplaced-anchor read.</summary>
public sealed record TimelineToolDelegates(
    Func<Guid, IReadOnlyList<TimelineBatch>, EditTimeline, EditProposalView, double, IReadOnlyDictionary<string, string>?, CancellationToken, Task<(IReadOnlyList<TimelineProposalGroup> Groups, List<string> Rejected)>> CompileAsync,
    Func<Guid, EditTimeline, EditProposalView, IReadOnlyList<TimelineAction>, CancellationToken, Task<(EditProposalView View, Dictionary<string, string> Aliases)>> PrepareAnchorViewAsync,
    Func<Guid, EditTimeline, CancellationToken, Task<EditTimeline>> ReconcileAsync,
    Func<Guid, EditTimeline, CancellationToken, Task<IReadOnlyList<(string Path, string Message)>>> ValidateAsync,
    Func<Guid, EditTimeline, CancellationToken, Task<JsonArray>> UnplacedAnchorsAsync);

/// <summary>What opening a timeline produced: the parsed document and view, the open set, and the staged values the caller replays.</summary>
public sealed record TimelineOpenSession(
    Guid TimelineId,
    int TimelineRevision,
    EditTimeline? Document,
    double Fps,
    EditProposalView? View,
    TimelineToolChangeSet? Open,
    IReadOnlyList<TimelineAction> Stored,
    IReadOnlyList<int> StoredSeq,
    int NextSeq,
    IReadOnlyList<string?[]?>? Bound,
    IReadOnlyList<IReadOnlyList<JsonObject>> Ops,
    int OpsAfterSeq);

/// <summary>The inputs of a stage of the caller's staged actions.</summary>
public sealed record TimelineStageActionsRequest(
    Guid ProjectId,
    Guid TimelineId,
    int TimelineRevision,
    EditTimeline Document,
    EditProposalView View,
    double Fps,
    Guid UserId,
    Guid OrganizationId,
    string Agent,
    string? ClientLabel,
    Guid ChangeSetId,
    DateTime Now,
    TimelineToolChangeSet? Open,
    IReadOnlyList<int> KeptSeq,
    int NextSeq,
    IReadOnlyList<TimelineAction> AllActions,
    IReadOnlyList<TimelineAction> StagedActions,
    IReadOnlyList<string> Dropped,
    IReadOnlyDictionary<string, string>? AnchorAliases);

/// <summary>The inputs of an apply of the caller's own staged set.</summary>
public sealed record TimelineApplyRequest(
    Guid ProjectId,
    Guid TimelineId,
    int TimelineRevision,
    EditTimeline Document,
    EditProposalView View,
    double Fps,
    Guid UserId,
    Guid OrganizationId,
    string Agent,
    DateTime Now,
    Guid? RequestedChangeSetId,
    int BaseRevision,
    int? ChangeSetSeen,
    TimelineToolChangeSet? Open);

/// <summary>The inputs of a reject of the caller's own staged set.</summary>
public sealed record TimelineRejectRequest(
    Guid ProjectId,
    Guid TimelineId,
    Guid UserId,
    Guid OrganizationId,
    string Agent,
    DateTime Now,
    Guid? RequestedChangeSetId,
    TimelineToolChangeSet? Open);

/// <summary>The inputs of a noop accept (a set with nothing to apply).</summary>
public sealed record TimelineAcceptNoopRequest(
    Guid ProjectId,
    Guid TimelineId,
    Guid UserId,
    string Agent,
    Guid ChangeSetId,
    int TimelineRevision,
    DateTime Now,
    DateTime? ExpectedUpdatedAt);

/// <summary>
/// Runs the timeline tools' storage semantics on an <see cref="ITimelineToolStore"/>: open, stage, apply, reject and the
/// noop accept. The exact hosted order, codes and stored JSON are kept; only the pieces that need a database or storage
/// (compile, anchor view, reconcile, validation) ride in through <see cref="TimelineToolDelegates"/>.
/// </summary>
public sealed class TimelineToolRunner(ITimelineToolStore store, TimelineToolDelegates delegates)
{
    public const string Conflict = "\0conflict";
    public const string RateLimited = "\0rate";

    private static string StateWord(TimelineSetStatus status) => status.ToString().ToLowerInvariant();

    private static bool IsPending(TimelineToolChangeSet set, DateTime now) =>
        set.Status == TimelineSetStatus.Pending && (set.ExpiresAt is null || set.ExpiresAt > now);

    /// <summary>Resolves the timeline's document, audio and proposal view, the open set, and the stored actions/seqs/bound/ops.</summary>
    public async Task<TimelineOpenSession> OpenAsync(TimelineToolDocument timeline, Guid projectId, Guid userId, string agent, DateTime now, CancellationToken ct)
    {
        EditTimeline? document;
        try
        {
            document = JsonSerializer.Deserialize<EditTimeline>(timeline.DocumentJson, EditTimelineJson.Options);
        }
        catch (JsonException)
        {
            document = null;
        }

        if (document is null)
            return new TimelineOpenSession(timeline.Id, timeline.Revision, null, 0, null, null, [], [], 1, null, [], int.MaxValue);

        double fps = document.Settings.Rate.Den > 0 ? document.Settings.Rate.Num / (double)document.Settings.Rate.Den : 30;
        TimelineToolChangeSet? open = await store.FindOpenChangeSetAsync(projectId, timeline.Id, userId, agent, now, ct);
        IReadOnlyList<TimelineAudioFile> audio = await store.OfferedAudioAsync(projectId, ct);
        TimelineProposalFacts facts = await store.LoadProposalFactsAsync(projectId, document, ct);
        List<(Guid Id, string Name)> offered = [.. audio.Select(a => (a.Id, a.Name))];
        EditProposalView view = facts.Facts is null
            ? EditProposalView.Build(document, null, offered, fps)
            : EditProposalView.Build(document, null, offered, fps, facts.Facts, ProposalFactText.DefaultMaxTranscriptChars);

        List<TimelineAction> stored = [.. (open?.Actions ?? [])];
        List<int> storedSeq = [.. (open?.Seqs ?? TimelineStagedSet.StagedSeqOf(open?.OutcomeJson, stored.Count))];
        int nextSeq = open?.NextSeq ?? TimelineStagedSet.NextSeqOf(open?.OutcomeJson, storedSeq);
        return new TimelineOpenSession(
            timeline.Id, timeline.Revision, document, fps, view, open,
            stored, storedSeq, nextSeq, open?.Bound, open?.Ops ?? [], open?.OpsAfterSeq ?? int.MaxValue);
    }

    /// <summary>The exact hosted stage: compile all staged actions, append the prior op groups, then conditionally replace or insert the open row.</summary>
    public async Task<TimelineStageOutcome> StageActionsAsync(TimelineStageActionsRequest request, CancellationToken ct)
    {
        IReadOnlyList<TimelineBatch> batches = BatchesOf(request.AllActions);
        (IReadOnlyList<TimelineProposalGroup> groups, List<string> rejected) = await delegates.CompileAsync(
            request.ProjectId, batches, request.Document, request.View, request.Fps, request.AnchorAliases, ct);
        rejected.AddRange(request.Dropped);

        List<List<JsonObject>> priorOps = request.Open?.Ops.Select(batch => batch.ToList()).ToList() ?? [];
        List<TimelineProposalGroup> allGroups = [.. groups];
        foreach (List<JsonObject> batch in priorOps)
            allGroups.Add(new TimelineProposalGroup(
                $"{batch.Count} edit op(s)", JsonSerializer.SerializeToElement(batch, EditTimelineJson.Options), [], false, null));

        string summary = $"{allGroups.Count} change(s) to review.";
        JsonObject bodyNode = JsonSerializer.SerializeToNode(
            new TimelineProposalBody(request.ChangeSetId, request.Agent, summary, allGroups, rejected), TimelineStagedSet.Web)!.AsObject();
        bodyNode[TimelineStagedSet.WritesKey] = JsonSerializer.SerializeToNode(
            TimelineStagedSet.WriteTimes(request.Open?.OutcomeJson).Where(t => t > request.Now.AddMinutes(-5)).Append(request.Now).ToList(),
            TimelineStagedSet.StagedJson);
        bodyNode[TimelineStagedSet.StagedKey] = JsonSerializer.SerializeToNode(request.StagedActions, TimelineStagedSet.StagedJson);
        bodyNode[TimelineStagedSet.OpsKey] = JsonSerializer.SerializeToNode(priorOps, TimelineStagedSet.StagedJson);
        bodyNode[TimelineStagedSet.OpsAfterSeqKey] = request.Open?.OpsAfterSeq ?? int.MaxValue;
        bodyNode[TimelineActionBindings.BoundKey] = JsonSerializer.SerializeToNode(
            request.StagedActions.Select(a => TimelineActionBindings.BindingsFor(a, request.View)).ToList(), TimelineStagedSet.StagedJson);
        List<int> seqs = [.. request.KeptSeq, .. Enumerable.Range(request.NextSeq, Math.Max(0, request.StagedActions.Count - request.KeptSeq.Count))];
        bodyNode[TimelineStagedSet.SeqKey] = JsonSerializer.SerializeToNode(seqs, TimelineStagedSet.StagedJson);
        bodyNode[TimelineStagedSet.NextSeqKey] = seqs.Count == 0 ? request.NextSeq : Math.Max(request.NextSeq, seqs.Max() + 1);
        bodyNode[TimelineStagedSet.RevisionKey] = request.StagedActions.Count + priorOps.Sum(batch => batch.Count);
        string json = bodyNode.ToJsonString();

        return await store.StageAsync(new TimelineStageRequest(
            request.Open?.Id ?? request.ChangeSetId, request.ProjectId, request.TimelineId, request.UserId, request.OrganizationId,
            request.Agent, request.ClientLabel, request.TimelineRevision, request.Now, json, request.Open,
            CheckWriteWindow: true, Ledger: false, UpdateBaseRevision: true), ct);
    }

    /// <summary>The shared row write for an ops or silence-trim batch: ledger slot, no BaseRevision update.</summary>
    public Task<TimelineStageOutcome> StageOpsAsync(
        Guid projectId, Guid timelineId, Guid userId, Guid organizationId, string agent, string? clientLabel,
        int timelineRevision, DateTime now, string outcomeJson, TimelineToolChangeSet? open, Guid changeSetId, bool updateBaseRevision, CancellationToken ct) =>
        store.StageAsync(new TimelineStageRequest(
            changeSetId, projectId, timelineId, userId, organizationId, agent, clientLabel, timelineRevision, now, outcomeJson,
            open, CheckWriteWindow: true, Ledger: true, UpdateBaseRevision: updateBaseRevision), ct);

    /// <summary>The exact hosted apply: rebind, cut then ops then after-ops, validate, commit with accept-on-commit.</summary>
    public async Task<string> ApplyAsync(TimelineApplyRequest request, CancellationToken ct)
    {
        TimelineToolChangeSet? set = request.RequestedChangeSetId is { } id
            ? await store.FindChangeSetAsync(request.ProjectId, request.TimelineId, request.UserId, request.Agent, id, ct)
            : request.Open;
        if (set is null || !string.Equals(set.Agent, request.Agent, StringComparison.Ordinal))
            return TimelineAnswers.Fail("not_found");

        if (!IsPending(set, request.Now))
            return NotPendingAnswer(set);

        if (request.BaseRevision < 1)
            return new JsonObject
            {
                ["ok"] = false,
                ["error"] = "invalid_argument",
                ["code"] = "BASE_REVISION_REQUIRED",
                ["changeSetId"] = set.Id.ToString(),
                ["detail"] = "baseRevision is required: the revision the caller staged against (1 or more)"
            }.ToJsonString();

        if (request.TimelineRevision != request.BaseRevision)
            return TimelineApplyAnswers.StaleAnswer(set.Id, request.TimelineRevision, request.BaseRevision, setBehind: false);
        if (set.BaseRevision != request.BaseRevision)
            return TimelineApplyAnswers.StaleAnswer(set.Id, request.TimelineRevision, request.BaseRevision, setBehind: true);

        List<TimelineAction> stored = [.. set.Actions];
        List<List<JsonObject>> storedOps = set.Ops.Select(batch => batch.ToList()).ToList();
        int storedOpsCount = storedOps.Sum(batch => batch.Count);
        List<int> seqs = [.. set.Seqs];
        (EditProposalView view, Dictionary<string, string> anchorAliases) =
            await delegates.PrepareAnchorViewAsync(request.ProjectId, request.Document, request.View, stored, ct);
        (List<TimelineAction> kept, List<string> dropped, List<int> keptIndex) =
            TimelineActionBindings.Rebind(stored, set.Bound, view);
        List<int> keptSeq = [.. keptIndex.Select(i => seqs[i])];
        if (dropped.Count > 0)
            return TimelineApplyAnswers.DroppedAnswer(set.Id, request.TimelineRevision, dropped);

        if (request.ChangeSetSeen is { } seen && seen != stored.Count + storedOpsCount)
        {
            return new JsonObject
            {
                ["ok"] = false,
                ["error"] = "change_set_changed",
                ["code"] = "CHANGE_SET_SEEN_MISMATCH",
                ["changeSetId"] = set.Id.ToString(),
                ["currentRevision"] = request.TimelineRevision,
                ["stagedActions"] = stored.Count + storedOpsCount,
                ["changeSetSeen"] = seen,
                ["message"] = $"Change set {set.Id} holds {stored.Count} staged actions, not the {seen} you saw. Re-read the set, then apply the whole set."
            }.ToJsonString();
        }

        if (!await store.TakeWriteSlotAsync(request.UserId, request.ProjectId, request.OrganizationId, request.Agent, request.Now, ledger: true, ct))
            return RateLimited;

        if (kept.Count == 0 && storedOpsCount == 0)
            return await AcceptNoopAnswerAsync(new TimelineAcceptNoopRequest(
                request.ProjectId, request.TimelineId, request.UserId, request.Agent, set.Id, request.TimelineRevision, request.Now, set.UpdatedAt), ct);

        int opsAfterSeq = set.OpsAfterSeq;
        List<TimelineAction> beforeOps = kept;
        List<TimelineAction> afterOps = [];
        if (storedOpsCount > 0 && opsAfterSeq < int.MaxValue)
        {
            beforeOps = [];
            afterOps = [];
            for (int i = 0; i < kept.Count; i++)
                (keptSeq[i] <= opsAfterSeq ? beforeOps : afterOps).Add(kept[i]);
        }

        List<TimelineProposalGroup> beforeGroups = [];
        if (beforeOps.Count > 0)
        {
            (IReadOnlyList<TimelineProposalGroup> compiled, List<string> rejected) = await delegates.CompileAsync(
                request.ProjectId, BatchesOf(beforeOps), request.Document, view, request.Fps, anchorAliases, ct);
            if (rejected.Count > 0)
                return TimelineApplyAnswers.CompileRefusedAnswer(set.Id, rejected[0]);
            beforeGroups = [.. compiled];
        }

        List<TimelineProposalGroup> afterGroups = [];
        if (afterOps.Count > 0)
        {
            (IReadOnlyList<TimelineProposalGroup> compiled, List<string> rejected) = await delegates.CompileAsync(
                request.ProjectId, BatchesOf(afterOps), request.Document, view, request.Fps, anchorAliases, ct);
            if (rejected.Count > 0)
                return TimelineApplyAnswers.CompileRefusedAnswer(set.Id, rejected[0]);
            afterGroups = [.. compiled];
        }

        (EditTimeline? applied, PrimitiveRefusal? refused, List<JsonObject> program) = ApplyStagedGroups(request.Document, beforeGroups, request.Fps);
        if (refused is not null)
            return TimelineApplyAnswers.OpRefusedAnswer(set.Id, refused);

        EditTimeline? appliedOps = applied;
        List<JsonObject> programOps = [.. program];
        foreach (List<JsonObject> batch in storedOps)
        {
            OpBatchResult appliedBatch = new EditTimelineOpsApplier().ApplyBatch(appliedOps!, batch);
            if (!appliedBatch.Applied)
                return TimelineApplyAnswers.OpRefusedAnswer(set.Id, appliedBatch.Refusal!);
            appliedOps = appliedBatch.Document;
            programOps.AddRange(batch);
        }

        (EditTimeline? afterApplied, PrimitiveRefusal? afterRefused, List<JsonObject> afterProgram) = ApplyStagedGroups(appliedOps!, afterGroups, request.Fps);
        if (afterRefused is not null)
            return TimelineApplyAnswers.OpRefusedAnswer(set.Id, afterRefused);
        appliedOps = afterApplied;
        programOps.AddRange(afterProgram);

        EditTimeline next = await delegates.ReconcileAsync(request.ProjectId, appliedOps!, ct);

        if (programOps.Count == 0)
            return await AcceptNoopAnswerAsync(new TimelineAcceptNoopRequest(
                request.ProjectId, request.TimelineId, request.UserId, request.Agent, set.Id, request.TimelineRevision, request.Now, set.UpdatedAt), ct);

        List<(string Path, string Message)> violations = [];
        if (next.Id != request.TimelineId)
            violations.Add(("id", $"id must be this timeline's id {request.TimelineId}, found {next.Id}"));
        if (next.ProjectId != request.ProjectId)
            violations.Add(("projectId", $"projectId must be this timeline's project {request.ProjectId}, found {next.ProjectId}"));
        violations.AddRange(await delegates.ValidateAsync(request.ProjectId, next, ct));
        if (violations.Count > 0)
            return TimelineApplyAnswers.InvalidAnswer(set.Id, request.TimelineRevision, violations);

        string documentJson = JsonSerializer.Serialize(next, EditTimelineJson.Options);
        string opsJson = JsonSerializer.Serialize(programOps, EditTimelineJson.Options);
        TimelineStoreCommitResult commit = await store.CommitAsync(new TimelineStoreCommitRequest(
            request.ProjectId, request.TimelineId, request.UserId, set.Id, request.BaseRevision, documentJson, opsJson,
            request.Now, set.UpdatedAt), ct);

        if (commit.Status == TimelineStoreCommitStatus.NotAccepted)
            return await NotAcceptedAnswerAsync(request.ProjectId, request.TimelineId, set.Id, request.TimelineRevision, ct);
        if (commit.Status == TimelineStoreCommitStatus.Gone)
            return TimelineAnswers.Fail("not_found");
        if (commit.Status == TimelineStoreCommitStatus.Conflict)
            return TimelineApplyAnswers.StaleAnswer(set.Id, commit.Revision, request.BaseRevision, setBehind: false);

        JsonObject appliedAnswer = JsonNode.Parse(TimelineApplyAnswers.AppliedAnswer(
            request.TimelineId, set.Id, commit.Revision, kept.Count + storedOpsCount, []))!.AsObject();
        appliedAnswer["unplacedAnchors"] = await delegates.UnplacedAnchorsAsync(request.ProjectId, next, ct);
        return appliedAnswer.ToJsonString();
    }

    /// <summary>The exact hosted reject: idempotent for an already-rejected set, a write slot, then a conditional decide.</summary>
    public async Task<string> RejectAsync(TimelineRejectRequest request, CancellationToken ct)
    {
        TimelineToolChangeSet? set = request.RequestedChangeSetId is { } id
            ? await store.FindChangeSetAsync(request.ProjectId, request.TimelineId, request.UserId, request.Agent, id, ct)
            : request.Open;
        if (set is null || !string.Equals(set.Agent, request.Agent, StringComparison.Ordinal))
            return TimelineAnswers.Fail("not_found");

        if (set.Status == TimelineSetStatus.Rejected)
            return TimelineAnswers.RejectAnswer(set.Id, "rejected", already: true);
        if (set.Status != TimelineSetStatus.Pending)
            return NotPendingAnswer(set);

        if (!await store.TakeWriteSlotAsync(request.UserId, request.ProjectId, request.OrganizationId, request.Agent, request.Now, ledger: true, ct))
            return RateLimited;

        TimelineDecideOutcome decision = await store.DecideAsync(new TimelineDecideRequest(
            request.ProjectId, request.TimelineId, request.UserId, set.Id, Accept: false, request.Now, ExpectedUpdatedAt: null), ct);
        if (decision == TimelineDecideOutcome.NotFound)
            return TimelineAnswers.Fail("not_found");
        if (decision == TimelineDecideOutcome.NotPending)
        {
            TimelineToolChangeSet? row = await store.FindChangeSetByIdAsync(set.Id, ct);
            if (row is { Status: TimelineSetStatus.Rejected })
                return TimelineAnswers.RejectAnswer(set.Id, "rejected", already: true);
            return NotPendingAnswer(row, set.Id);
        }

        return TimelineAnswers.RejectAnswer(set.Id, "rejected", already: false);
    }

    /// <summary>The exact hosted noop accept: decide the set accepted, or say why it could not.</summary>
    public async Task<string> AcceptNoopAnswerAsync(TimelineAcceptNoopRequest request, CancellationToken ct)
    {
        TimelineDecideOutcome decision = await store.DecideAsync(new TimelineDecideRequest(
            request.ProjectId, request.TimelineId, request.UserId, request.ChangeSetId, Accept: true, request.Now, request.ExpectedUpdatedAt), ct);
        if (decision == TimelineDecideOutcome.NotFound)
            return TimelineAnswers.Fail("not_found");
        if (decision == TimelineDecideOutcome.NotPending)
        {
            TimelineToolChangeSet? row = await store.FindChangeSetByIdAsync(request.ChangeSetId, ct);
            if (row is { Status: TimelineSetStatus.Pending })
            {
                return new JsonObject
                {
                    ["ok"] = false,
                    ["error"] = "conflict",
                    ["status"] = TimelineOpsAnswers.ConflictStatus,
                    ["code"] = "CHANGE_SET_CHANGED",
                    ["changeSetId"] = request.ChangeSetId.ToString(),
                    ["currentRevision"] = request.TimelineRevision,
                    ["stagedActions"] = row.Actions.Count,
                    ["message"] = $"Change set {request.ChangeSetId} changed while this apply ran. Re-read it and the timeline at revision {request.TimelineRevision}."
                }.ToJsonString();
            }

            return NotPendingAnswer(row, request.ChangeSetId);
        }

        return TimelineApplyAnswers.AppliedAnswer(request.TimelineId, request.ChangeSetId, request.TimelineRevision, 0, []);
    }

    private async Task<string> NotAcceptedAnswerAsync(Guid projectId, Guid timelineId, Guid changeSetId, int fallbackRevision, CancellationToken ct)
    {
        TimelineToolChangeSet? current = await store.FindChangeSetByIdAsync(changeSetId, ct);
        int currentRevision = await store.ReadHeadRevisionAsync(projectId, timelineId, ct) ?? fallbackRevision;
        return TimelineApplyAnswers.NotAcceptedAnswer(
            changeSetId,
            current is null ? "unknown" : StateWord(current.Status),
            currentRevision,
            current?.Actions.Count);
    }

    /// <summary>
    /// Applies compiled groups to a document: all groups' cuts first in group order, then all groups' ops in group order. A
    /// refused cut or op returns the refusal and leaves the document untouched.
    /// </summary>
    public static (EditTimeline? Document, PrimitiveRefusal? Refusal, List<JsonObject> Program) ApplyStagedGroups(
        EditTimeline document, IReadOnlyList<TimelineProposalGroup> groups, double fps)
    {
        EditTimelineOpsApplier applier = new();
        EditTimeline next = document;
        List<JsonObject> program = [];

        foreach (TimelineProposalGroup group in groups.Where(g => g.Cuts is { Count: > 0 }))
        {
            List<EditProposalCut> contentCuts = [.. group.Cuts!.Select(c => new EditProposalCut(c.ItemId, c.StartSec, c.EndSec))];
            OpApplyResult cutResult = applier.ApplyCuts(next, contentCuts, fps, Guid.NewGuid, out List<JsonObject> cutProgram);
            if (!cutResult.Applied)
                return (null, cutResult.Refusal, program);
            next = cutResult.Document!;
            program.AddRange(cutProgram);
        }

        foreach (TimelineProposalGroup group in groups)
        {
            List<JsonObject> ops = group.Ops.ValueKind == JsonValueKind.Array
                ? group.Ops.Deserialize<List<JsonObject>>(EditTimelineJson.Options) ?? []
                : [];
            OpBatchResult batch = applier.ApplyBatch(next, ops);
            if (!batch.Applied)
                return (null, batch.Refusal, program);
            next = batch.Document!;
            program.AddRange(ops);
        }

        return (next, null, program);
    }

    private static IReadOnlyList<TimelineBatch> BatchesOf(IReadOnlyList<TimelineAction> actions) =>
        actions.Count == 0
            ? []
            : [new TimelineBatch(Guid.NewGuid(), Guid.Empty, Guid.Empty, null, null, null, null, null,
                TimelineBatchMode.Amend, 0, 1, TimelineCompilerRevision.Current, 1, actions)];

    private static string NotPendingAnswer(TimelineToolChangeSet set) => new JsonObject
    {
        ["ok"] = false,
        ["error"] = "change_set_not_pending",
        ["code"] = "CHANGE_SET_NOT_PENDING",
        ["changeSetId"] = set.Id.ToString(),
        ["state"] = StateWord(set.Status)
    }.ToJsonString();

    private static string NotPendingAnswer(TimelineToolChangeSet? row, Guid changeSetId) => new JsonObject
    {
        ["ok"] = false,
        ["error"] = "change_set_not_pending",
        ["code"] = "CHANGE_SET_NOT_PENDING",
        ["changeSetId"] = changeSetId.ToString(),
        ["state"] = row is null ? "unknown" : StateWord(row.Status)
    }.ToJsonString();
}
