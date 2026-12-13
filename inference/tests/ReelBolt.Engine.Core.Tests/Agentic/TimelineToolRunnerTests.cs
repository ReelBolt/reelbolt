using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using ReelBolt.Engine.Agentic;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Editing.Proposals;
using ReelBolt.Shared.Workflows.RunTimeline;
using Xunit;

namespace ReelBolt.Engine.Core.Tests.Agentic;

public class TimelineToolRunnerTests
{
    private static readonly Guid Project = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
    private static readonly Guid TimelineId = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000002");
    private static readonly Guid User = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000003");
    private static readonly Guid ChangeSetId = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000004");
    private static readonly Guid ClipId = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000005");
    private const string Agent = "Claude";
    private static readonly DateTime Now = new(2026, 12, 9, 10, 0, 0, DateTimeKind.Utc);

    private static JsonObject Parse(string json) => JsonNode.Parse(json)!.AsObject();

    private static EditTimeline Document() =>
        new(TimelineId, Project, "t",
            new EditTimelineSettings(1920, 1080, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0),
            [new Track(Guid.NewGuid(), TrackKind.Video, "V1", null, 64, false, true, false, false, null,
                [TimelineActionTestKit.Clip(ClipId, 0, 90)])],
            []);

    private sealed class FakeStore : ITimelineToolStore
    {
        public List<TimelineStageRequest> Stages { get; } = [];
        public List<TimelineStoreCommitRequest> Commits { get; } = [];
        public TimelineStageOutcome StageResult { get; set; } = TimelineStageOutcome.Staged;
        public TimelineDecideOutcome DecideResult { get; set; } = TimelineDecideOutcome.Decided;
        public TimelineStoreCommitResult CommitResult { get; set; } = new(TimelineStoreCommitStatus.Committed, 2);
        public bool SlotTaken { get; set; } = true;
        public int? HeadRevision { get; set; } = 1;
        public TimelineToolChangeSet? ById { get; set; }
        public TimelineToolChangeSet? Requested { get; set; }

        public Task<TimelineToolDocument?> FindTimelineAsync(Guid projectId, Guid? timelineId, CancellationToken ct) =>
            Task.FromResult<TimelineToolDocument?>(new TimelineToolDocument(TimelineId, 1, "{}"));

        public Task<int?> ReadHeadRevisionAsync(Guid projectId, Guid timelineId, CancellationToken ct) => Task.FromResult(HeadRevision);

        public Task<TimelineToolChangeSet?> FindOpenChangeSetAsync(Guid projectId, Guid timelineId, Guid userId, string agent, DateTime now, CancellationToken ct) =>
            Task.FromResult<TimelineToolChangeSet?>(null);

        public Task<TimelineToolChangeSet?> FindChangeSetAsync(Guid projectId, Guid timelineId, Guid userId, string agent, Guid changeSetId, CancellationToken ct) =>
            Task.FromResult(Requested);

        public Task<TimelineToolChangeSet?> FindChangeSetByIdAsync(Guid changeSetId, CancellationToken ct) => Task.FromResult(ById);

        public Task<bool> WriteWindowFullAsync(Guid userId, Guid projectId, string agent, DateTime now, CancellationToken ct) => Task.FromResult(false);

        public Task<bool> TakeWriteSlotAsync(Guid userId, Guid projectId, Guid organizationId, string agent, DateTime now, bool ledger, CancellationToken ct) =>
            Task.FromResult(SlotTaken);

        public Task<TimelineStageOutcome> StageAsync(TimelineStageRequest request, CancellationToken ct)
        {
            Stages.Add(request);
            return Task.FromResult(StageResult);
        }

        public Task<TimelineDecideOutcome> DecideAsync(TimelineDecideRequest request, CancellationToken ct) => Task.FromResult(DecideResult);

        public Task<TimelineStoreCommitResult> CommitAsync(TimelineStoreCommitRequest request, CancellationToken ct)
        {
            Commits.Add(request);
            return Task.FromResult(CommitResult);
        }

        public Task<IReadOnlyList<TimelineAudioFile>> OfferedAudioAsync(Guid projectId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<TimelineAudioFile>>([]);

        public Task<TimelineProposalFacts> LoadProposalFactsAsync(Guid projectId, EditTimeline document, CancellationToken ct) =>
            Task.FromResult(new TimelineProposalFacts(null, false));
    }

    private sealed class Recorder
    {
        public List<IReadOnlyList<TimelineBatch>> CompileCalls { get; } = [];
        public List<TimelineAction> CompiledActions { get; } = [];
        public Func<EditTimeline, IReadOnlyList<TimelineProposalGroup>>? Groups { get; set; }
    }

    private static (TimelineToolRunner Runner, FakeStore Store, Recorder Recorder) Build()
    {
        FakeStore store = new();
        Recorder recorder = new();
        TimelineToolRunner runner = new(store, new TimelineToolDelegates(
            CompileAsync: (projectId, batches, document, view, fps, aliases, ct) =>
            {
                recorder.CompileCalls.Add(batches);
                recorder.CompiledActions.AddRange(batches.SelectMany(b => b.Actions));
                IReadOnlyList<TimelineProposalGroup> groups = recorder.Groups?.Invoke(document) ?? [];
                return Task.FromResult((groups, new List<string>()));
            },
            PrepareAnchorViewAsync: (projectId, document, view, actions, ct) =>
                Task.FromResult((view, new Dictionary<string, string>())),
            ReconcileAsync: (projectId, document, ct) => Task.FromResult(document),
            ValidateAsync: (projectId, document, ct) => Task.FromResult<IReadOnlyList<(string Path, string Message)>>([]),
            UnplacedAnchorsAsync: (projectId, document, ct) => Task.FromResult(new JsonArray())));
        return (runner, store, recorder);
    }

    private static TimelineProposalGroup Group(params TimelineProposalCut[] cuts) =>
        new("1 change", JsonSerializer.SerializeToElement(new List<JsonObject>()), [], false, null, cuts);

    private static TimelineProposalGroup GroupWithMarker(string name, long frame) =>
        new("1 change", JsonSerializer.SerializeToElement(new List<JsonObject> { MarkerOp(name, frame) }), [], false, null);

    private static JsonObject MarkerOp(string name, long frame) => new()
    {
        ["type"] = "addMarker",
        ["marker"] = new JsonObject { ["id"] = Guid.NewGuid().ToString(), ["frame"] = frame, ["name"] = name }
    };

    private static TimelineToolChangeSet Set(
        int baseRevision = 1,
        TimelineSetStatus status = TimelineSetStatus.Pending,
        IReadOnlyList<TimelineAction>? actions = null,
        IReadOnlyList<string?[]?>? bound = null,
        IReadOnlyList<int>? seqs = null,
        IReadOnlyList<IReadOnlyList<JsonObject>>? ops = null,
        int opsAfterSeq = int.MaxValue,
        string? outcomeJson = null,
        DateTime? expiresAt = null,
        Guid? id = null)
    {
        List<TimelineAction> a = [.. (actions ?? [])];
        return new TimelineToolChangeSet(
            id ?? ChangeSetId, Project, TimelineId, User, Guid.Empty, Agent, "label", baseRevision, status, Now, expiresAt,
            outcomeJson, a, bound, seqs ?? [.. Enumerable.Range(1, a.Count)], a.Count + 1,
            ops ?? [], opsAfterSeq, a.Count + (ops?.Sum(o => o.Count) ?? 0));
    }

    private static TimelineApplyRequest Apply(TimelineToolChangeSet set, int baseRevision = 1, int? seen = null, int timelineRevision = 1) =>
        new(Project, TimelineId, timelineRevision, Document(), TimelineActionTestKit.View(), 30, User, Guid.Empty, Agent, Now,
            null, baseRevision, seen, set);

    [Fact]
    public async Task Stage_with_no_open_row_asks_the_store_to_insert_and_marks_the_set_revision()
    {
        (TimelineToolRunner runner, FakeStore store, Recorder recorder) = Build();

        TimelineStageOutcome outcome = await runner.StageActionsAsync(new TimelineStageActionsRequest(
            Project, TimelineId, 1, Document(), TimelineActionTestKit.View(), 30, User, Guid.Empty, Agent, "label",
            ChangeSetId, Now, Open: null, KeptSeq: [], NextSeq: 1, AllActions: [], StagedActions: [], Dropped: [], AnchorAliases: null), default);

        outcome.Should().Be(TimelineStageOutcome.Staged);
        TimelineStageRequest request = store.Stages.Single();
        request.ChangeSetId.Should().Be(ChangeSetId);
        request.BaseRevision.Should().Be(1);
        request.Ledger.Should().BeFalse();
        request.CheckWriteWindow.Should().BeTrue();
        request.UpdateBaseRevision.Should().BeTrue();
        JsonObject body = Parse(request.OutcomeJson);
        body["mcpActions"]!.AsArray().Should().BeEmpty();
        body["mcpNextSeq"]!.GetValue<int>().Should().Be(1);
        body["mcpRevision"]!.GetValue<int>().Should().Be(0);
        body["summary"]!.GetValue<string>().Should().Be("0 change(s) to review.");
        recorder.CompileCalls.Should().ContainSingle();
    }

    [Fact]
    public async Task Stage_keeps_the_prior_op_groups_and_only_recent_write_times()
    {
        (TimelineToolRunner runner, FakeStore store, _) = Build();
        JsonObject prior = new()
        {
            ["mcpOps"] = new JsonArray(new JsonArray(new JsonObject { ["type"] = "setProperty" })),
            ["mcpWrites"] = JsonSerializer.SerializeToNode(new[] { Now.AddMinutes(-10), Now.AddMinutes(-2) }),
            ["mcpOpsAfterSeq"] = 4
        };

        await runner.StageActionsAsync(new TimelineStageActionsRequest(
            Project, TimelineId, 1, Document(), TimelineActionTestKit.View(), 30, User, Guid.Empty, Agent, "label",
            ChangeSetId, Now, Set(ops: [[new JsonObject { ["type"] = "setProperty" }]], opsAfterSeq: 4, outcomeJson: prior.ToJsonString()),
            KeptSeq: [], NextSeq: 5, AllActions: [], StagedActions: [], Dropped: [], AnchorAliases: null), default);

        JsonObject body = Parse(store.Stages.Single().OutcomeJson);
        JsonArray groups = body["groups"]!.AsArray();
        groups.Should().HaveCount(1);
        groups[0]!["label"]!.GetValue<string>().Should().Be("1 edit op(s)");
        body["mcpOpsAfterSeq"]!.GetValue<int>().Should().Be(4);
        List<DateTime> writes = body["mcpWrites"]!.AsArray().Select(n => n!.GetValue<DateTime>()).ToList();
        writes.Should().Equal(Now.AddMinutes(-2), Now);
        body["summary"]!.GetValue<string>().Should().Be("1 change(s) to review.");
    }

    [Fact]
    public async Task Stage_returns_the_store_outcome()
    {
        (TimelineToolRunner runner, FakeStore store, _) = Build();
        store.StageResult = TimelineStageOutcome.Conflict;
        (await StageEmpty(runner)).Should().Be(TimelineStageOutcome.Conflict);
        store.StageResult = TimelineStageOutcome.RateLimited;
        (await StageEmpty(runner)).Should().Be(TimelineStageOutcome.RateLimited);
    }

    private static Task<TimelineStageOutcome> StageEmpty(TimelineToolRunner runner) =>
        runner.StageActionsAsync(new TimelineStageActionsRequest(
            Project, TimelineId, 1, Document(), TimelineActionTestKit.View(), 30, User, Guid.Empty, Agent, null,
            ChangeSetId, Now, null, [], 1, [], [], [], null), default);

    private static Task<string> ApplyEmpty(TimelineToolRunner runner, TimelineToolChangeSet set, int baseRevision = 1, int? seen = null, int timelineRevision = 1) =>
        runner.ApplyAsync(Apply(set, baseRevision, seen, timelineRevision), default);

    [Fact]
    public async Task Apply_of_a_set_that_is_not_pending_answers_the_one_code()
    {
        (TimelineToolRunner runner, _, _) = Build();

        JsonObject answer = Parse(await ApplyEmpty(runner, Set(status: TimelineSetStatus.Rejected)));

        answer["code"]!.GetValue<string>().Should().Be("CHANGE_SET_NOT_PENDING");
        answer["state"]!.GetValue<string>().Should().Be("rejected");
    }

    [Fact]
    public async Task Apply_without_a_base_revision_answers_base_revision_required()
    {
        (TimelineToolRunner runner, _, _) = Build();

        JsonObject answer = Parse(await ApplyEmpty(runner, Set(), baseRevision: 0));

        answer["code"]!.GetValue<string>().Should().Be("BASE_REVISION_REQUIRED");
    }

    [Fact]
    public async Task Apply_names_the_timeline_stale_base_and_the_set_stale_base_separately()
    {
        (TimelineToolRunner runner, _, _) = Build();

        JsonObject timeline = Parse(await ApplyEmpty(runner, Set(), baseRevision: 1, timelineRevision: 2));
        JsonObject set = Parse(await ApplyEmpty(runner, Set(baseRevision: 1), baseRevision: 2, timelineRevision: 2));

        timeline["code"]!.GetValue<string>().Should().Be("STALE_BASE");
        set["code"]!.GetValue<string>().Should().Be("CHANGE_SET_STALE");
    }

    [Fact]
    public async Task Apply_refuses_a_bound_target_that_is_gone_as_dropped()
    {
        (TimelineToolRunner runner, _, _) = Build();
        TimelineAction action = TimelineActionTestKit.Action(TimelineActionKind.RemoveItem, "i1");
        TimelineToolChangeSet set = Set(actions: [action], bound: [["i:" + Guid.NewGuid()]]);

        JsonObject answer = Parse(await ApplyEmpty(runner, set));

        answer["code"]!.GetValue<string>().Should().Be("CHANGE_SET_DROPPED");
    }

    [Fact]
    public async Task Apply_refuses_a_seen_count_that_does_not_match_the_stored_set()
    {
        (TimelineToolRunner runner, _, _) = Build();
        TimelineAction action = TimelineActionTestKit.Action(TimelineActionKind.AddNote);

        JsonObject answer = Parse(await ApplyEmpty(runner, Set(actions: [action]), seen: 5));

        answer["code"]!.GetValue<string>().Should().Be("CHANGE_SET_SEEN_MISMATCH");
        answer["stagedActions"]!.GetValue<int>().Should().Be(1);
    }

    [Fact]
    public async Task Apply_is_rate_limited_when_the_write_slot_is_full()
    {
        (TimelineToolRunner runner, FakeStore store, _) = Build();
        store.SlotTaken = false;
        TimelineAction action = TimelineActionTestKit.Action(TimelineActionKind.AddNote);

        (await ApplyEmpty(runner, Set(actions: [action]))).Should().Be(TimelineToolRunner.RateLimited);
    }

    [Fact]
    public async Task Apply_of_an_empty_set_records_the_noop_accept()
    {
        (TimelineToolRunner runner, _, _) = Build();

        JsonObject answer = Parse(await ApplyEmpty(runner, Set()));

        answer["ok"]!.GetValue<bool>().Should().BeTrue();
        answer["applied"]!.GetValue<int>().Should().Be(0);
        answer["revision"]!.GetValue<int>().Should().Be(1);
    }

    [Fact]
    public async Task Apply_commits_a_compiled_change_and_reports_the_applied_count()
    {
        (TimelineToolRunner runner, FakeStore store, Recorder recorder) = Build();
        recorder.Groups = _ => [Group(new TimelineProposalCut(ClipId, 0, 1))];
        store.CommitResult = new TimelineStoreCommitResult(TimelineStoreCommitStatus.Committed, 2);
        TimelineAction action = TimelineActionTestKit.Action(TimelineActionKind.AddNote);

        JsonObject answer = Parse(await ApplyEmpty(runner, Set(actions: [action])));

        answer["ok"]!.GetValue<bool>().Should().BeTrue();
        answer["applied"]!.GetValue<int>().Should().Be(1);
        answer["revision"]!.GetValue<int>().Should().Be(2);
        answer.ContainsKey("unplacedAnchors").Should().BeTrue();
    }

    [Fact]
    public async Task Apply_maps_a_commit_conflict_to_stale_base_with_the_racing_revision()
    {
        (TimelineToolRunner runner, FakeStore store, Recorder recorder) = Build();
        recorder.Groups = _ => [Group(new TimelineProposalCut(ClipId, 0, 1))];
        store.CommitResult = new TimelineStoreCommitResult(TimelineStoreCommitStatus.Conflict, 9);
        TimelineAction action = TimelineActionTestKit.Action(TimelineActionKind.AddNote);

        JsonObject answer = Parse(await ApplyEmpty(runner, Set(actions: [action])));

        answer["code"]!.GetValue<string>().Should().Be("STALE_BASE");
        answer["currentRevision"]!.GetValue<int>().Should().Be(9);
    }

    [Fact]
    public async Task Apply_maps_a_lost_accept_on_commit_to_change_set_not_accepted()
    {
        (TimelineToolRunner runner, FakeStore store, Recorder recorder) = Build();
        recorder.Groups = _ => [Group(new TimelineProposalCut(ClipId, 0, 1))];
        store.CommitResult = new TimelineStoreCommitResult(TimelineStoreCommitStatus.NotAccepted, 0);
        store.ById = Set(status: TimelineSetStatus.Accepted, id: ChangeSetId);
        store.HeadRevision = 3;
        TimelineAction action = TimelineActionTestKit.Action(TimelineActionKind.AddNote);

        JsonObject answer = Parse(await ApplyEmpty(runner, Set(actions: [action])));

        answer["code"]!.GetValue<string>().Should().Be("CHANGE_SET_NOT_ACCEPTED");
        answer["state"]!.GetValue<string>().Should().Be("accepted");
        answer["currentRevision"]!.GetValue<int>().Should().Be(3);
        answer["stagedActions"]!.GetValue<int>().Should().Be(0);
        answer["message"]!.GetValue<string>().Should().Contain("was not accepted");
    }

    [Fact]
    public async Task Apply_surfaces_a_refused_stored_op_batch_as_op_refused()
    {
        (TimelineToolRunner runner, _, Recorder recorder) = Build();
        recorder.Groups = _ => [];
        List<JsonObject> storedOps = [new() { ["type"] = "setProperty" }];
        TimelineAction first = TimelineActionTestKit.Action(TimelineActionKind.AddNote);
        TimelineAction second = TimelineActionTestKit.Action(TimelineActionKind.AddNote);
        TimelineToolChangeSet set = Set(actions: [first, second], seqs: [1, 2], ops: [storedOps], opsAfterSeq: 1);

        JsonObject answer = Parse(await ApplyEmpty(runner, set));

        answer["code"]!.GetValue<string>().Should().Be("OP_REFUSED");
    }

    [Fact]
    public async Task Apply_puts_actions_before_the_stored_ops_before_the_actions_staged_after_them()
    {
        (TimelineToolRunner runner, FakeStore store, Recorder recorder) = Build();
        int compiled = 0;
        recorder.Groups = _ =>
        {
            compiled++;
            return [GroupWithMarker(compiled == 1 ? "before" : "after", compiled == 1 ? 10 : 30)];
        };
        List<JsonObject> storedOps = [MarkerOp("stored", 20)];
        TimelineAction first = TimelineActionTestKit.Action(TimelineActionKind.AddNote);
        TimelineAction second = TimelineActionTestKit.Action(TimelineActionKind.RemoveItem, "i1");
        TimelineToolChangeSet set = Set(actions: [first, second], seqs: [1, 2], ops: [storedOps], opsAfterSeq: 1);

        JsonObject answer = Parse(await ApplyEmpty(runner, set));

        answer["ok"]!.GetValue<bool>().Should().BeTrue();
        recorder.CompileCalls.Should().HaveCount(2);
        recorder.CompileCalls[0].SelectMany(batch => batch.Actions).Single().Kind.Should().Be(TimelineActionKind.AddNote);
        recorder.CompileCalls[1].SelectMany(batch => batch.Actions).Single().Kind.Should().Be(TimelineActionKind.RemoveItem);
        string[] program = [.. JsonNode.Parse(store.Commits.Single().OpsJson)!.AsArray()
            .Select(op => op!["marker"]!["name"]!.GetValue<string>())];
        program.Should().Equal("before", "stored", "after");
    }

    [Fact]
    public async Task Reject_is_idempotent_for_an_already_rejected_set()
    {
        (TimelineToolRunner runner, _, _) = Build();
        TimelineRejectRequest request = new(Project, TimelineId, User, Guid.Empty, Agent, Now, null, Set(status: TimelineSetStatus.Rejected));

        JsonObject answer = Parse(await runner.RejectAsync(request, default));

        answer["ok"]!.GetValue<bool>().Should().BeTrue();
        answer["already"]!.GetValue<bool>().Should().BeTrue();
    }

    [Fact]
    public async Task Reject_of_a_set_that_is_not_pending_answers_the_one_code()
    {
        (TimelineToolRunner runner, _, _) = Build();
        TimelineRejectRequest request = new(Project, TimelineId, User, Guid.Empty, Agent, Now, null, Set(status: TimelineSetStatus.Accepted));

        JsonObject answer = Parse(await runner.RejectAsync(request, default));

        answer["code"]!.GetValue<string>().Should().Be("CHANGE_SET_NOT_PENDING");
    }

    [Fact]
    public async Task Reject_without_a_set_answers_not_found()
    {
        (TimelineToolRunner runner, _, _) = Build();
        TimelineRejectRequest request = new(Project, TimelineId, User, Guid.Empty, Agent, Now, null, null);

        JsonObject answer = Parse(await runner.RejectAsync(request, default));

        answer["error"]!.GetValue<string>().Should().Be("not_found");
    }

    [Fact]
    public async Task Reject_decides_the_set_and_confirms_it()
    {
        (TimelineToolRunner runner, FakeStore store, _) = Build();
        store.DecideResult = TimelineDecideOutcome.Decided;
        TimelineRejectRequest request = new(Project, TimelineId, User, Guid.Empty, Agent, Now, null, Set());

        JsonObject answer = Parse(await runner.RejectAsync(request, default));

        answer["ok"]!.GetValue<bool>().Should().BeTrue();
        answer["state"]!.GetValue<string>().Should().Be("rejected");
        answer["already"]!.GetValue<bool>().Should().BeFalse();
    }
}
