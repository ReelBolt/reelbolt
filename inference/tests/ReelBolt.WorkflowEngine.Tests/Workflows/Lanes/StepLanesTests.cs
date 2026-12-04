using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.Lint;
using ReelBolt.Shared.Workflows.Replay;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.Shared.Workflows.RunTimeline.Tools;
using Moq;
using ReelBolt.WorkflowEngine.Agents;
using ReelBolt.WorkflowEngine.Execution;
using ReelBolt.WorkflowEngine.Execution.Caching;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Workflows.Lanes;

/// <summary>Lanes in step config: the declaration, the dependency edges, the cache key and the lint rules.</summary>
public class StepLanesTests
{
    private static WorkflowStep Step(int order, StepType type, string? lanes = null, string? config = null, bool narrow = false) => new()
    {
        Id = Guid.NewGuid(),
        StepOrder = order,
        StepType = type,
        AgentDefinitionId = Guid.NewGuid(),
        AgentDefinition = new AgentDefinition { Id = Guid.NewGuid(), AgentType = AgentType.VideoStoryEditor, Name = "A" },
        InputMappingJson = lanes is null ? null : $$"""{"lanes":{{lanes}}}""",
        AgentInputContextMode = narrow ? AgentInputContextMode.SelectedPriorSteps : AgentInputContextMode.FullWorkflow,
        SelectedPriorStepOrdersJson = narrow ? "[]" : null,
        VideoAnalyzeConfigJson = type == StepType.VideoAnalyze ? config ?? """{"version":1}""" : null
    };

    // ---- declaration ----

    [Fact]
    public void An_undeclared_step_reads_and_writes_every_lane()
    {
        foreach (string? json in new string?[] { null, "", "{}", """{"a":"b"}""", "not json", """{"lanes":3}""" })
        {
            StepLaneDeclaration d = StepLaneDeclaration.Parse(json);
            d.Declared.Should().BeFalse(json);
            d.Reads.Should().BeEquivalentTo(Enum.GetValues<TimelineLane>());
            d.Writes.Should().BeEquivalentTo(Enum.GetValues<TimelineLane>());
        }
    }

    [Fact]
    public void A_clip_anchored_lane_reads_cut_implicitly_and_unknown_names_are_reported()
    {
        StepLaneDeclaration d = StepLaneDeclaration.Parse("""{"lanes":{"reads":["Grade","bogus","7"],"writes":["grade"]}}""");

        d.Declared.Should().BeTrue();
        d.Reads.Should().BeEquivalentTo([TimelineLane.Grade, TimelineLane.Cut]);
        d.ExplicitReads.Should().BeEquivalentTo([TimelineLane.Grade]);
        d.Writes.Should().BeEquivalentTo([TimelineLane.Grade]);
        d.Unknown.Should().BeEquivalentTo(["bogus", "7"]);
    }

    [Fact]
    public void A_lane_name_matches_exactly_never_as_a_number_a_list_or_an_undefined_value()
    {
        StepLaneDeclaration d = StepLaneDeclaration.Parse("""{"lanes":{"writes":["grade,cut","99","Grade "," ","music"]}}""");

        d.Writes.Should().BeEquivalentTo([TimelineLane.Music]);
        d.Unknown.Should().HaveCount(4);
        StepLaneDeclaration.TryParseLane("COMPOSITION", out TimelineLane lane).Should().BeTrue();
        lane.Should().Be(TimelineLane.Composition);
        StepLaneDeclaration.TryParseLane("3", out _).Should().BeFalse();
    }

    [Fact]
    public void A_script_reader_does_not_read_cut()
    {
        StepLaneDeclaration.Parse("""{"lanes":{"reads":["script"],"writes":["direction"]}}""")
            .Reads.Should().BeEquivalentTo([TimelineLane.Script, TimelineLane.Direction], "a step reads the lanes it writes");
    }

    // ---- authority fails closed; one lane enum ----

    [Fact]
    public void An_undeclared_step_has_no_write_authority_while_the_graph_still_counts_it_as_writing_everything()
    {
        StepLaneDeclaration undeclared = StepLaneDeclaration.Parse(null);
        undeclared.WriteAuthority.Should().BeEmpty();
        undeclared.CanWriteTimeline.Should().BeFalse();
        undeclared.Writes.Should().HaveCount(Enum.GetValues<TimelineLane>().Length);

        StepLaneDeclaration readOnly = StepLaneDeclaration.Parse("""{"lanes":{"reads":["grade"]}}""");
        readOnly.CanWriteTimeline.Should().BeFalse();

        StepLaneDeclaration writer = StepLaneDeclaration.Parse("""{"lanes":{"writes":["grade"]}}""");
        writer.WriteAuthority.Should().BeEquivalentTo([TimelineLane.Grade]);
        writer.CanWriteTimeline.Should().BeTrue();
    }

    [Fact]
    public void Every_lane_word_in_the_code_comes_from_the_one_enum_and_every_lane_is_classified()
    {
        // The step card lists every lane of the enum, and every enum member parses back from its word.
        StepCatalog.LanesOf(StepType.Agent)!.Should().HaveCount(Enum.GetValues<TimelineLane>().Length);
        foreach (TimelineLane lane in Enum.GetValues<TimelineLane>())
        {
            StepLaneDeclaration.Parse($$$"""{"lanes":{"writes":["{{{lane.ToString().ToLowerInvariant()}}}"]}}""").Writes
                .Should().Contain(lane);
        }

        // A new lane must be put on one side or the other here: clip-anchored lanes read cut implicitly.
        HashSet<TimelineLane> notClipAnchored =
        [
            TimelineLane.Cut, TimelineLane.Notes, TimelineLane.Script, TimelineLane.Direction,
            TimelineLane.Plates, TimelineLane.Composition
        ];
        foreach (TimelineLane lane in Enum.GetValues<TimelineLane>())
            TimelineLanes.IsClipAnchored(lane).Should().Be(!notClipAnchored.Contains(lane), lane.ToString());
    }

    private static WorkflowStep Par(int order, string lanes, int agents)
    {
        WorkflowStep step = Step(order, StepType.Parallel, lanes);
        step.ParallelAgentIdsJson = "[" + string.Join(",", Enumerable.Range(0, agents).Select(i => $"\"a{i}\"")) + "]";
        return step;
    }

    // ---- dependency graph ----

    [Fact]
    public void A_declared_step_depends_on_the_writers_of_the_lanes_it_reads_and_on_the_analysis_only()
    {
        List<WorkflowStep> steps =
        [
            Step(1, StepType.VideoAnalyze),
            Step(2, StepType.Agent, """{"writes":["cut"]}""", narrow: true),
            Step(3, StepType.Agent, """{"reads":["captions"],"writes":["captions"]}""", narrow: true),
            Step(4, StepType.Agent, """{"reads":["grade"],"writes":["grade"]}""", narrow: true)
        ];

        WorkflowStepDependencyGraph graph = WorkflowStepDependencyGraph.Build(steps);

        // Step 4 reads grade and (implicitly) cut: the cut writer and the analysis, not the captions writer.
        graph.DependsOn(4).Keys.Should().BeEquivalentTo([1, 2]);
        graph.DependsOn(3).Keys.Should().BeEquivalentTo([1, 2]);
        graph.DownstreamOf(3).Should().BeEmpty();
        graph.DownstreamOf(2).Should().BeEquivalentTo([3, 4]);
    }

    [Fact]
    public void An_undeclared_writer_counts_as_writing_every_lane()
    {
        List<WorkflowStep> steps =
        [
            Step(1, StepType.VideoAnalyze),
            Step(2, StepType.Agent),
            Step(3, StepType.Agent, """{"reads":["music"],"writes":["music"]}""", narrow: true)
        ];

        WorkflowStepDependencyGraph.Build(steps).DependsOn(3).Keys.Should().BeEquivalentTo([1, 2]);
    }

    [Fact]
    public void A_declared_step_whose_prompt_reads_the_whole_workflow_keeps_every_earlier_edge()
    {
        List<WorkflowStep> steps =
        [
            Step(1, StepType.VideoAnalyze),
            Step(2, StepType.Agent),
            Step(3, StepType.Agent, """{"reads":["grade"],"writes":["grade"]}""")
        ];

        WorkflowStepDependencyGraph graph = WorkflowStepDependencyGraph.Build(steps);

        graph.DependsOn(3).Keys.Should().BeEquivalentTo([1, 2]);
        graph.DownstreamOf(2).Should().Contain(3);
    }

    [Fact]
    public void A_foreach_and_the_cut_writing_step_types_count_as_writers_of_every_lane_unless_declared()
    {
        foreach (StepType writer in new[] { StepType.ForEach, StepType.VideoCompile, StepType.Voiceover, StepType.VideoGenerate })
        {
            List<WorkflowStep> steps =
            [
                Step(1, StepType.VideoAnalyze),
                Step(2, writer),
                Step(3, StepType.Agent, """{"reads":["music"]}""", narrow: true)
            ];

            WorkflowStepDependencyGraph.Build(steps).DependsOn(3).Keys.Should().Contain(2, writer.ToString());
        }

        LaneWriters.IsWriterType(StepType.VideoAnalyze).Should().BeFalse();
        LaneWriters.IsWriterType(StepType.Extract).Should().BeFalse();
    }

    [Fact]
    public void An_undeclared_step_keeps_the_edges_it_had_before_lanes()
    {
        List<WorkflowStep> withoutLanes = [Step(1, StepType.VideoAnalyze), Step(2, StepType.Agent), Step(3, StepType.Agent)];

        WorkflowStepDependencyGraph.Build(withoutLanes).DependsOn(3).Keys.Should().BeEquivalentTo([1, 2]);
    }

    // ---- cache key ----

    [Fact]
    public void The_timeline_state_is_appended_only_when_set()
    {
        StepCacheKeyBuilder builder = new();
        Guid project = Guid.NewGuid();
        StepCacheKeyInputs Make(string? state) => new()
        {
            ProjectId = project,
            StepType = StepType.Agent,
            AgentType = AgentType.AuthorAgent,
            AgentDefinitionId = Guid.Empty,
            AgentInputContextMode = AgentInputContextMode.FullWorkflow,
            MaxIterations = 1,
            ProjectFileFingerprint = "fp",
            TimelineState = state
        };
        StepCacheKeyInputs plain = Make(null);
        StepCacheKeyInputs set = Make("abc");
        StepCacheKeyInputs other = Make("abd");

        builder.Build(set).Should().NotBe(builder.Build(plain));
        builder.Build(set).Should().NotBe(builder.Build(other));
        StepCacheKeyInputs.SchemaVersion.Should().Be("v13");
    }

    [Fact]
    public void A_lane_digest_moves_with_the_lanes_read_the_analysis_and_the_compiler_only()
    {
        IReadOnlySet<TimelineLane> reads = new HashSet<TimelineLane> { TimelineLane.Grade, TimelineLane.Cut };
        Dictionary<TimelineLane, string> content = new()
        {
            [TimelineLane.Cut] = "cut-1",
            [TimelineLane.Grade] = "grade-1",
            [TimelineLane.Captions] = "captions-1"
        };

        string baseline = TimelineLaneDigest.Compute(reads, content, "an", 3);

        content[TimelineLane.Captions] = "captions-2";
        TimelineLaneDigest.Compute(reads, content, "an", 3).Should().Be(baseline, "a grade step hits when only captions changed");

        content[TimelineLane.Cut] = "cut-2";
        TimelineLaneDigest.Compute(reads, content, "an", 3).Should().NotBe(baseline, "nothing clip-anchored hits after the cut changed");

        content[TimelineLane.Cut] = "cut-1";
        TimelineLaneDigest.Compute(reads, content, "an2", 3).Should().NotBe(baseline);
        TimelineLaneDigest.Compute(reads, content, "an", 4).Should().NotBe(baseline);
    }

    [Fact]
    public void A_stored_batch_is_a_hit_only_with_no_refusal_and_no_drop()
    {
        StepCachePolicy.IsTimelineBatchHit(new TimelineCommitResult(true, ["a"], [], 4)).Should().BeTrue();
        StepCachePolicy.IsTimelineBatchHit(new TimelineCommitResult(true, ["a"], [new TimelineActionDrop("b", TimelineDropReason.TargetGone)], 4)).Should().BeFalse();
        StepCachePolicy.IsTimelineBatchHit(TimelineCommitResult.Refused(TimelineRefusalReason.StaleBase, 4)).Should().BeFalse();
    }

    // ---- lint ----

    private static IReadOnlyList<LintFinding> Rule(IEnumerable<WorkflowStep> steps, string id) =>
        [.. StepGraphLinter.Evaluate(steps).Where(f => f.RuleId == id)];

    [Fact]
    public void WL035_fires_for_overlapping_member_writes_and_for_a_cut_class_writer_in_a_parallel()
    {
        Rule([Step(1, StepType.VideoAnalyze), Par(2, """{"members":[{"writes":["grade"]},{"writes":["grade"]}]}""", 2)], "WL035")
            .Should().ContainSingle().Which.StepOrder.Should().Be(2);
        Rule([Step(1, StepType.VideoAnalyze), Par(2, """{"members":[{"writes":["cut"]},{"writes":["music"]}]}""", 2)], "WL035")
            .Should().ContainSingle();
        Rule([Step(1, StepType.VideoAnalyze), Par(2, """{"members":[{"writes":["sound"]},{"writes":["music"]}]}""", 2)], "WL035")
            .Should().BeEmpty();
        Rule([Step(1, StepType.VideoAnalyze), Step(2, StepType.Parallel)], "WL035").Should().BeEmpty();
    }

    [Fact]
    public void WL035_also_fires_for_a_member_count_that_differs_from_the_agent_count_and_for_an_undeclared_parallel()
    {
        WorkflowStep two = Step(2, StepType.Parallel, """{"members":[{"writes":["grade"]}]}""");
        two.ParallelAgentIdsJson = "[\"a\",\"b\"]";
        Rule([Step(1, StepType.VideoAnalyze), two], "WL035").Should().ContainSingle().Which.MessageKey.Should().Be("WL035.members");

        WorkflowStep matching = Step(2, StepType.Parallel, """{"members":[{"writes":["grade"]},{"writes":["music"]}]}""");
        matching.ParallelAgentIdsJson = "[\"a\",\"b\"]";
        Rule([Step(1, StepType.VideoAnalyze), matching], "WL035").Should().BeEmpty();

        Rule([Step(1, StepType.VideoAnalyze), Step(2, StepType.Agent, """{"writes":["grade"]}"""), Step(3, StepType.Parallel)], "WL035")
            .Should().ContainSingle().Which.MessageKey.Should().Be("WL035.undeclared");
    }

    [Fact]
    public void WL038_fires_for_a_lane_name_that_does_not_exist()
    {
        Rule([Step(1, StepType.Agent, """{"reads":["gradee"]}""")], "WL038").Should().ContainSingle();
        Rule([Step(1, StepType.Agent, """{"reads":["grade,cut"]}""")], "WL038").Should().ContainSingle();
        Rule([Step(1, StepType.Agent, """{"reads":["grade"]}""")], "WL038").Should().BeEmpty();
    }

    [Fact]
    public void WL036_fires_for_a_writer_with_no_analysis_upstream()
    {
        Rule([Step(1, StepType.Agent, """{"writes":["grade"]}""")], "WL036").Should().ContainSingle();
        Rule([Step(1, StepType.VideoAnalyze), Step(2, StepType.Agent, """{"writes":["grade"]}""")], "WL036").Should().BeEmpty();
        Rule([Step(1, StepType.Agent, """{"reads":["grade"]}""")], "WL036").Should().BeEmpty();
        Rule([Step(1, StepType.Agent)], "WL036").Should().BeEmpty();
    }

    [Fact]
    public void WL037_fires_for_a_reader_of_a_lane_nobody_writes()
    {
        Rule([Step(1, StepType.VideoAnalyze), Step(2, StepType.Agent, """{"reads":["captions"]}""")], "WL037").Should().ContainSingle();
        Rule([Step(1, StepType.VideoAnalyze), Step(2, StepType.Agent, """{"writes":["captions"]}"""), Step(3, StepType.Agent, """{"reads":["captions"]}""")], "WL037").Should().BeEmpty();
        // An undeclared agent writes every lane; the cut is the film itself.
        Rule([Step(1, StepType.VideoAnalyze), Step(2, StepType.Agent), Step(3, StepType.Agent, """{"reads":["captions"]}""")], "WL037").Should().BeEmpty();
        Rule([Step(1, StepType.VideoAnalyze), Step(2, StepType.Agent, """{"reads":["cut"]}""")], "WL037").Should().BeEmpty();
    }

    // ---- step cards ----

    [Fact]
    public void Only_the_steps_that_can_declare_lanes_carry_them_on_their_card()
    {
        StepCatalog.Get(StepType.Agent)!.Lanes.Should().BeEquivalentTo(Enum.GetValues<TimelineLane>().Select(l => l.ToString().ToLowerInvariant()));
        StepCatalog.Get(StepType.Parallel)!.Lanes.Should().NotBeNull();
        if (StepCatalog.Get(StepType.VideoCompile) is { } compileCard)
            compileCard.Lanes.Should().BeNull();
    }

    // ---- executor wiring ----

    private sealed class FakeStore(RunTimelineHead? head, IReadOnlyList<TimelineBatch>? batches = null, bool quarantined = false) : IRunTimelineStore
    {
        public Task<RunTimelineHead?> GetHeadAsync(Guid executionId, System.Threading.CancellationToken ct) => Task.FromResult(head);
        public Task<RunTimelineHead?> GetSnapshotAsync(Guid executionId, long revision, System.Threading.CancellationToken ct) => Task.FromResult<RunTimelineHead?>(null);
        public Task<IReadOnlyList<TimelineBatch>> ListBatchesAsync(Guid executionId, bool includeSuperseded, System.Threading.CancellationToken ct) =>
            Task.FromResult(batches ?? []);
        public Task<bool> IsQuarantinedAsync(Guid executionId, System.Threading.CancellationToken ct) => Task.FromResult(quarantined);
    }

    private sealed class Services(object? store) : IServiceProvider
    {
        public object? GetService(Type serviceType) => serviceType == typeof(IRunTimelineStore) ? store : null;
    }

    private static TimelineBatch BatchOf(long seq, TimelineLane lane, string text) => new(
        Guid.NewGuid(), Guid.Empty, Guid.NewGuid(), null, null, null, null, null, TimelineBatchMode.Replace, seq - 1, seq, 1, seq,
        [new TimelineAction(TimelineActionKind.AddTitle, lane, ["a"], new Dictionary<string, string>(), text, "r", "agent", Guid.Empty)]);

    [Fact]
    public async Task The_executor_leaves_the_key_part_null_only_for_an_undeclared_step()
    {
        WorkflowExecution execution = new() { Id = Guid.NewGuid() };
        RunTimelineHead head = new(execution.Id, Guid.NewGuid(), 3, 1, "{}");

        (await WorkflowExecutorService.TimelineStateAsync(new Services(new FakeStore(head)), execution, Step(2, StepType.Agent), "an", default)).Should().BeNull();
    }

    [Fact]
    public async Task A_declared_step_always_has_a_state_even_with_no_store_or_no_head_and_it_does_not_depend_on_the_head_compiler_revision()
    {
        WorkflowExecution execution = new() { Id = Guid.NewGuid() };
        WorkflowStep declared = Step(2, StepType.Agent, """{"reads":["grade"]}""");

        string? noHead = await WorkflowExecutorService.TimelineStateAsync(new Services(new FakeStore(null)), execution, declared, "an", default);
        string? noStore = await WorkflowExecutorService.TimelineStateAsync(new Services(null), execution, declared, "an", default);
        string? nullServices = await WorkflowExecutorService.TimelineStateAsync(null, execution, declared, "an", default);
        noHead.Should().NotBeNull();
        noHead.Should().Be(noStore).And.Be(nullServices, "no timeline is empty lanes");

        string? revisionNine = await WorkflowExecutorService.TimelineStateAsync(
            new Services(new FakeStore(new RunTimelineHead(execution.Id, Guid.NewGuid(), 0, 9, "{}"))), execution, declared, "an", default);
        revisionNine.Should().Be(noHead, "the key uses TimelineCompilerRevision.Current, not the head's stored revision");
    }

    [Fact]
    public async Task A_held_run_gets_a_state_no_other_run_shares()
    {
        WorkflowExecution execution = new() { Id = Guid.NewGuid() };
        WorkflowStep declared = Step(2, StepType.Agent, """{"reads":["grade"]}""");
        Services held = new(new FakeStore(null, quarantined: true));

        string? first = await WorkflowExecutorService.TimelineStateAsync(held, execution, declared, "an", default);
        string? second = await WorkflowExecutorService.TimelineStateAsync(held, execution, declared, "an", default);

        first.Should().StartWith("held:");
        first.Should().NotBe(second);
    }

    [Fact]
    public void A_step_that_declares_lanes_is_not_cacheable_even_with_cache_mode_always()
    {
        StepCachePolicy policy = new();
        WorkflowStep declared = Step(2, StepType.Agent, """{"writes":["grade"]}""");
        declared.CacheMode = StepCacheMode.Always;

        policy.IsCacheable(declared).Should().BeFalse();
        policy.IsCacheable(Step(2, StepType.VideoAnalyze)).Should().BeTrue();
    }

    [Fact]
    public void The_projection_cannot_be_confused_by_ids_and_words_that_run_into_each_other()
    {
        static TimelineBatch One(string[] ids, Dictionary<string, string> words, string text) => new(
            Guid.NewGuid(), Guid.Empty, Guid.NewGuid(), null, null, null, null, null, TimelineBatchMode.Replace, 0, 1, 1, 1,
            [new TimelineAction(TimelineActionKind.AddTitle, TimelineLane.Captions, ids, words, text, "r", "agent", Guid.Empty)]);

        IReadOnlyDictionary<TimelineLane, string> a = TimelineLaneProjection.Project([One(["a,b"], [], "x")], 1, null);
        IReadOnlyDictionary<TimelineLane, string> b = TimelineLaneProjection.Project([One(["a", "b"], [], "x")], 1, null);
        IReadOnlyDictionary<TimelineLane, string> c = TimelineLaneProjection.Project([One(["a"], new() { ["k"] = "v|1:" }, "x")], 1, null);
        IReadOnlyDictionary<TimelineLane, string> d = TimelineLaneProjection.Project([One(["a"], new() { ["k"] = "v" }, "1:|x")], 1, null);

        new[] { a[TimelineLane.Captions], b[TimelineLane.Captions], c[TimelineLane.Captions], d[TimelineLane.Captions] }
            .Distinct().Should().HaveCount(4);
    }

    [Fact]
    public async Task The_executor_keys_a_declared_step_on_the_lanes_it_reads_only()
    {
        WorkflowExecution execution = new() { Id = Guid.NewGuid() };
        RunTimelineHead head = new(execution.Id, Guid.NewGuid(), 3, 1, "{}");
        WorkflowStep grade = Step(2, StepType.Agent, """{"reads":["grade"],"writes":["grade"]}""");

        async Task<string?> State(params TimelineBatch[] batches) =>
            await WorkflowExecutorService.TimelineStateAsync(new Services(new FakeStore(head, batches)), execution, grade, "an", default);

        string? baseline = await State(BatchOf(1, TimelineLane.Cut, "c"), BatchOf(2, TimelineLane.Grade, "g"));
        baseline.Should().NotBeNull();
        (await State(BatchOf(1, TimelineLane.Cut, "c"), BatchOf(2, TimelineLane.Grade, "g"), BatchOf(3, TimelineLane.Captions, "x"))).Should().Be(baseline);
        (await State(BatchOf(1, TimelineLane.Cut, "c2"), BatchOf(2, TimelineLane.Grade, "g"))).Should().NotBe(baseline);
        (await State(BatchOf(1, TimelineLane.Cut, "c"), BatchOf(2, TimelineLane.Grade, "g2"))).Should().NotBe(baseline);
    }

    [Fact]
    public void The_key_of_a_step_without_timeline_state_is_pinned()
    {
        StepCacheKeyInputs inputs = new()
        {
            ProjectId = Guid.Parse("11111111-1111-1111-1111-111111111111"),
            StepType = StepType.Agent,
            AgentType = AgentType.VideoStoryEditor,
            AgentDefinitionId = Guid.Parse("22222222-2222-2222-2222-222222222222"),
            AgentInputContextMode = AgentInputContextMode.FullWorkflow,
            MaxIterations = 1,
            ProjectFileFingerprint = "fp"
        };

        new StepCacheKeyBuilder().Build(inputs).Should().Be("fefc4b5969499da05be9e75a94b350698f9d5a32743c3080d664a643d42f9364");
    }

    // ---- the step end flushes the host ----

    private sealed class RecordingWriter : IRunTimelineWriter
    {
        public List<TimelineCommitRequest> Commits { get; } = [];

        public Task<RunTimelineHead> EnsureAsync(Guid executionId, string seedDocumentJson, System.Threading.CancellationToken ct) =>
            Task.FromResult(new RunTimelineHead(executionId, Guid.Empty, 0, 1, seedDocumentJson));

        public Task<TimelineCommitResult> CommitAsync(TimelineCommitRequest request, System.Threading.CancellationToken ct)
        {
            Commits.Add(request);
            return Task.FromResult(new TimelineCommitResult(true, [.. request.Actions.Select(_ => "k")], [], request.BaseRevision + 1));
        }

        public Task<TimelineSupersedeResult> SupersedeAsync(Guid executionId, Guid stepResultId, System.Threading.CancellationToken ct) =>
            Task.FromResult(new TimelineSupersedeResult(TimelineSupersedeOutcome.NothingToSupersede, 0, 0));
    }

    private sealed class ScriptedStep(StepStatus status, bool throws = false) : IStepExecutor
    {
        public StepType StepType => StepType.Agent;

        public async Task<StepExecutionResult> ExecuteAsync(StepExecutionContext context)
        {
            ITimelineHost host = TimelineStepAmbient.Host!;
            long head = await host.HeadRevisionAsync(default);
            await host.CommitAsync(
                [new TimelineAction(TimelineActionKind.SetLook, TimelineLane.Grade, ["c1"], new Dictionary<string, string>(), "", "r", "a", Guid.Empty)],
                head, default);
            if (throws)
                throw new InvalidOperationException("boom");
            return new StepExecutionResult { Output = "{}", NextStepIndex = 1, Status = status };
        }
    }

    private sealed class CountingPreview : IRunTimelinePreview
    {
        public int Calls { get; private set; }

        public Task<TimelineCommitResult> PreviewAsync(TimelineCommitRequest request, System.Threading.CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(new TimelineCommitResult(true, [], [], request.BaseRevision));
        }
    }

    private sealed class FakeGate(bool block = false, bool review = false) : ReelBolt.Shared.Moderation.IContentModerationGate
    {
        public Task<ReelBolt.Shared.Moderation.ModerationDecision> ModerateAsync(
            ReelBolt.Shared.Moderation.ModerationInput input, ReelBolt.Shared.Moderation.ModerationAttribution attribution, System.Threading.CancellationToken ct) =>
            Task.FromResult(new ReelBolt.Shared.Moderation.ModerationDecision(
                block ? ReelBolt.Shared.Moderation.ModerationAction.Block : review ? ReelBolt.Shared.Moderation.ModerationAction.Review : ReelBolt.Shared.Moderation.ModerationAction.Allow, true, false, null, "", "x"));

        public Task<bool> ScreenGenerationPromptAsync(string text, IReadOnlyList<ReelBolt.Shared.Moderation.ModerationImageInput> images, ReelBolt.Shared.Moderation.ModerationAttribution attribution, System.Threading.CancellationToken ct) => Task.FromResult(true);

        public Task<bool> ScreenGeneratedTextAsync(string text, string site, ReelBolt.Shared.Moderation.ModerationAttribution attribution, System.Threading.CancellationToken ct) => Task.FromResult(true);

        public Task<bool> ScreenPublishAsync(ReelBolt.Shared.Moderation.ModerationInput input, ReelBolt.Shared.Moderation.ModerationAttribution attribution, System.Threading.CancellationToken ct) => Task.FromResult(true);
    }

    private static (WorkflowExecutorService Service, RecordingWriter Writer, StepExecutionContext Context, WorkflowStep Step) Rig(
        string? lanes, bool hasTimeline = true, bool withGate = true, bool blockText = false, string document = "{}",
        IReadOnlyList<TimelineBatch>? batches = null, bool withPreview = true, CountingPreview? preview = null, IRunTimelineWriter? writer = null,
        WorkflowExecutionContextAccessor? accessor = null, ReelBolt.WorkflowEngine.Execution.RunTimeline.IRefusedRenderDiscarder? discarder = null)
    {
        RecordingWriter recording = new();
        writer ??= recording;
        Microsoft.Extensions.DependencyInjection.ServiceCollection services = new();
        Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton<IRunTimelineStore>(
            services, new FakeStore(hasTimeline ? new RunTimelineHead(Guid.Empty, Guid.Empty, 4, 1, document) : null, batches));
        if (withGate)
            Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton<ReelBolt.Shared.Moderation.IContentModerationGate>(services, new FakeGate(blockText));
        if (accessor is not null)
            Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton<IWorkflowExecutionContextAccessor>(services, accessor);
        if (discarder is not null)
            Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton(services, discarder);
        if (withPreview)
            Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton<IRunTimelinePreview>(services, preview ?? new CountingPreview());
        Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton<IRunTimelineWriter>(services, writer);
        Microsoft.Extensions.DependencyInjection.ServiceProvider provider =
            Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions.BuildServiceProvider(services);
        WorkflowExecutorService service = new(
            scopeFactory: Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>(provider),
            eventPublisher: null!,
            logger: Microsoft.Extensions.Logging.Abstractions.NullLogger<WorkflowExecutorService>.Instance,
            executors: [],
            rabbitHelper: new ReelBolt.WorkflowEngine.Services.Messaging.RabbitMqHelper(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build()),
            hardeningOptions: Microsoft.Extensions.Options.Options.Create(new WorkflowHardeningOptions()),
            cancellationRegistry: new ExecutionCancellationRegistry());
        WorkflowStep step = Step(2, StepType.Agent, lanes);
        step.Id = Guid.NewGuid();
        StepExecutionContext context = new()
        {
            Execution = new WorkflowExecution { Id = Guid.NewGuid() },
            Step = step,
            AllSteps = [step],
            AccumulatedOutput = string.Empty,
            StepOutputHistory = [],
            CurrentStepIndex = 0,
            IterationCount = 0,
            CorrelationId = "",
            StepResultId = Guid.NewGuid(),
            CancellationToken = System.Threading.CancellationToken.None
        };
        return (service, recording, context, step);
    }

    [Fact]
    public async Task A_declared_steps_actions_land_in_one_batch_at_the_end_of_the_step()
    {
        var (service, writer, context, step) = Rig("""{"writes":["grade"]}""");

        StepExecutionResult result = await service.ExecuteWithTimelineAsync(new ScriptedStep(StepStatus.Completed), context, step, default);

        result.Status.Should().Be(StepStatus.Completed);
        TimelineCommitRequest commit = writer.Commits.Should().ContainSingle().Which;
        commit.Actions.Should().ContainSingle().Which.Lane.Should().Be(TimelineLane.Grade);
        commit.StepResultId.Should().Be(context.StepResultId);
        commit.WritableLanes.Should().BeEquivalentTo([TimelineLane.Grade]);
    }

    [Fact]
    public async Task A_failed_or_throwing_attempt_commits_nothing()
    {
        var failed = Rig("""{"writes":["grade"]}""");
        await failed.Service.ExecuteWithTimelineAsync(new ScriptedStep(StepStatus.Failed), failed.Context, failed.Step, default);
        failed.Writer.Commits.Should().BeEmpty();

        var thrown = Rig("""{"writes":["grade"]}""");
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => thrown.Service.ExecuteWithTimelineAsync(new ScriptedStep(StepStatus.Completed, throws: true), thrown.Context, thrown.Step, default));
        thrown.Writer.Commits.Should().BeEmpty();
    }

    [Fact]
    public async Task A_step_without_lanes_or_a_run_without_a_timeline_gets_no_host()
    {
        // The scripted step needs the ambient host, so a step that gets none would throw on it: use a plain executor.
        var undeclared = Rig(null);
        (await undeclared.Service.ExecuteWithTimelineAsync(new PlainStep(), undeclared.Context, undeclared.Step, default)).Output.Should().Be("none");

        var noTimeline = Rig("""{"writes":["grade"]}""", hasTimeline: false);
        (await noTimeline.Service.ExecuteWithTimelineAsync(new PlainStep(), noTimeline.Context, noTimeline.Step, default)).Output.Should().Be("none");
        undeclared.Writer.Commits.Should().BeEmpty();
        noTimeline.Writer.Commits.Should().BeEmpty();
    }

    private sealed class PlainStep : IStepExecutor
    {
        public StepType StepType => StepType.Agent;

        public Task<StepExecutionResult> ExecuteAsync(StepExecutionContext context) =>
            Task.FromResult(new StepExecutionResult
            {
                Output = TimelineStepAmbient.Host is null ? "none" : "host",
                NextStepIndex = 1,
                Status = StepStatus.Completed
            });
    }

    // ---- Security wiring conditions ----

    private sealed class Probe(Func<ITimelineHost, Task<string>> body) : IStepExecutor
    {
        public StepType StepType => StepType.Agent;

        public async Task<StepExecutionResult> ExecuteAsync(StepExecutionContext context) =>
            new() { Output = await body(TimelineStepAmbient.Host!), NextStepIndex = 1, Status = StepStatus.Completed };
    }

    [Fact]
    public async Task A_host_with_no_lanes_refuses_every_write()
    {
        RecordingWriter writer = new();
        RunTimelineHost host = new(new FakeStore(new RunTimelineHead(Guid.Empty, Guid.Empty, 1, 1, "{}")), writer, Guid.Empty, Guid.NewGuid(), Guid.NewGuid(), "a", writableLanes: null);

        using (TimelineStepAmbient.Enter(host))
            (await new TimelineAgentTools().SetLook("warm", "e1")).Should().Contain("lane_not_writable");

        TimelineCommitResult direct = await host.CommitAsync(
            [new TimelineAction(TimelineActionKind.SetLook, TimelineLane.Grade, ["c"], new Dictionary<string, string>(), "", "r", "a", Guid.Empty)], 1, default);
        direct.Ok.Should().BeFalse();
        direct.Refusal.Should().Be(TimelineRefusalReason.LaneNotWritable);
        writer.Commits.Should().BeEmpty();
    }

    [Fact]
    public async Task The_wired_host_carries_the_runs_own_ids_and_a_moderator()
    {
        var rig = Rig("""{"writes":["grade","captions"]}""", document: """{"tracks":[{"items":[{"id":"e1"}]}]}""");
        ITimelineHost? seen = null;

        await rig.Service.ExecuteWithTimelineAsync(new Probe(h => { seen = h; return Task.FromResult("ok"); }), rig.Context, rig.Step, default);

        seen!.OfferedIds.Should().NotBeNull().And.Contain("e1");
        seen.Moderator.Should().NotBeNull();
        seen.ReadableLanes.Should().BeEquivalentTo([TimelineLane.Grade, TimelineLane.Captions, TimelineLane.Cut]);
        seen.WritableLanes.Should().BeEquivalentTo([TimelineLane.Grade, TimelineLane.Captions]);
    }

    [Fact]
    public async Task Without_a_moderation_gate_the_step_gets_no_timeline_tools()
    {
        var rig = Rig("""{"writes":["grade"]}""", withGate: false);
        bool hadHost = true;

        await rig.Service.ExecuteWithTimelineAsync(new Probe(h => Task.FromResult("x")), rig.Context, rig.Step, default);
        StepExecutionResult plain = await rig.Service.ExecuteWithTimelineAsync(new PlainStep(), rig.Context, rig.Step, default);
        hadHost = plain.Output != "none";

        hadHost.Should().BeFalse();
    }

    [Fact]
    public async Task A_blocked_text_is_refused_by_the_wired_moderator_and_nothing_is_committed()
    {
        var rig = Rig("""{"writes":["captions"]}""", blockText: true, document: """{"items":[{"id":"e1"}]}""");
        string answer = "";

        await rig.Service.ExecuteWithTimelineAsync(
            new Probe(async _ => answer = await new TimelineAgentTools().AddTitle("hello", "e1")), rig.Context, rig.Step, default);

        answer.Should().Contain("text_refused");
        rig.Writer.Commits.Should().BeEmpty();
    }

    [Fact]
    public async Task A_tool_id_that_is_not_one_of_the_runs_own_is_refused()
    {
        var rig = Rig("""{"writes":["grade"]}""", document: """{"items":[{"id":"e1"}]}""");
        string known = "", unknown = "";

        await rig.Service.ExecuteWithTimelineAsync(
            new Probe(async _ =>
            {
                known = await new TimelineAgentTools().SetLook("warm", "e1");
                unknown = await new TimelineAgentTools().SetLook("warm", "e9");
                return "ok";
            }), rig.Context, rig.Step, default);

        known.Should().NotContain("unknown_id");
        unknown.Should().Contain("unknown_id");
    }

    [Fact]
    public async Task An_agent_cannot_revise_or_remove_another_steps_item()
    {
        TimelineAction theirs = new(TimelineActionKind.SetLook, TimelineLane.Grade, ["e1"], new Dictionary<string, string>(), "", "r", "other", Guid.NewGuid());
        TimelineBatch batch = new(Guid.NewGuid(), Guid.Empty, Guid.NewGuid(), null, null, null, null, null, TimelineBatchMode.Replace, 0, 1, 1, 1, [theirs]);
        string key = TimelineItemKeys.KeysFor(batch.Actions, TimelineItemKeys.SaltFor(batch))[0];
        var rig = Rig("""{"writes":["grade"]}""", document: """{"items":[{"id":"e1"}]}""", batches: [batch]);
        string removed = "", revised = "";

        await rig.Service.ExecuteWithTimelineAsync(
            new Probe(async _ =>
            {
                removed = await new TimelineAgentTools().RemoveItem(key);
                revised = await new TimelineAgentTools().ReviseItem(key, intensity: "strong");
                return "ok";
            }), rig.Context, rig.Step, default);

        removed.Should().Contain("not_your_item");
        revised.Should().Contain("not_your_item");
        rig.Writer.Commits.Should().BeEmpty();
    }

    [Fact]
    public async Task The_run_timeline_service_is_the_preview_and_the_wired_host_uses_it_on_every_write()
    {
        typeof(IRunTimelinePreview).IsAssignableFrom(typeof(ReelBolt.WorkflowEngine.Execution.RunTimeline.RunTimelineService)).Should().BeTrue();

        CountingPreview preview = new();
        var rig = Rig("""{"writes":["grade"]}""", document: """{"items":[{"id":"e1"}]}""", preview: preview);
        await rig.Service.ExecuteWithTimelineAsync(
            new Probe(async _ => await new TimelineAgentTools().SetLook("warm", "e1")), rig.Context, rig.Step, default);
        preview.Calls.Should().Be(1);

        // No preview registered: the step gets no host rather than a host that skips the write-time refusals.
        var without = Rig("""{"writes":["grade"]}""", withPreview: false);
        (await without.Service.ExecuteWithTimelineAsync(new PlainStep(), without.Context, without.Step, default)).Output.Should().Be("none");
    }

    [Fact]
    public async Task A_second_flush_of_the_same_host_does_nothing()
    {
        RecordingWriter writer = new();
        RunTimelineHost host = new(
            new FakeStore(new RunTimelineHead(Guid.Empty, Guid.Empty, 1, 1, "{}")), writer, Guid.Empty, Guid.NewGuid(), Guid.NewGuid(), "a",
            new HashSet<TimelineLane> { TimelineLane.Grade });
        TimelineAction action = new(TimelineActionKind.SetLook, TimelineLane.Grade, ["c"], new Dictionary<string, string>(), "", "r", "a", Guid.Empty);

        (await host.CommitAsync([action], 1, default)).Ok.Should().BeTrue();
        (await host.FlushAsync(default))!.Ok.Should().BeTrue();
        (await host.CommitAsync([action], 1, default)).Ok.Should().BeTrue();
        (await host.FlushAsync(default)).Should().BeNull();

        writer.Commits.Should().ContainSingle();
    }

    [Fact]
    public async Task A_failed_flush_gives_back_what_the_calls_reserved_not_the_action_count()
    {
        FailingWriter writer = new();
        RunTimelineHost host = new(
            new FakeStore(new RunTimelineHead(Guid.Empty, Guid.Empty, 1, 1, "{}")), writer, Guid.Empty, Guid.NewGuid(), Guid.NewGuid(), "a",
            new HashSet<TimelineLane> { TimelineLane.Grade });
        TimelineAction action = new(TimelineActionKind.SetLook, TimelineLane.Grade, ["c"], new Dictionary<string, string>(), "", "r", "a", Guid.Empty);

        // One action that reserved 5 (an id list), all reserved, then the flush fails.
        host.TryReserveAction(5).Should().BeTrue();
        await host.CommitAsync([action], 1, default);
        (await host.FlushAsync(default))!.Ok.Should().BeFalse();

        // The whole 5 is back: the full budget of 200 can be taken again.
        host.TryReserveAction(TimelineCommitRequest.MaxActionsPerBatch).Should().BeTrue();
    }

    private sealed class FailingWriter(TimelineRefusalReason reason = TimelineRefusalReason.ValidatorRefused) : IRunTimelineWriter
    {
        public Task<RunTimelineHead> EnsureAsync(Guid executionId, string seedDocumentJson, System.Threading.CancellationToken ct) =>
            Task.FromResult(new RunTimelineHead(executionId, Guid.Empty, 0, 1, seedDocumentJson));

        public Task<TimelineCommitResult> CommitAsync(TimelineCommitRequest request, System.Threading.CancellationToken ct) =>
            Task.FromResult(TimelineCommitResult.Refused(reason, 1));

        public Task<TimelineSupersedeResult> SupersedeAsync(Guid executionId, Guid stepResultId, System.Threading.CancellationToken ct) =>
            Task.FromResult(new TimelineSupersedeResult(TimelineSupersedeOutcome.NothingToSupersede, 0, 0));
    }

    [Fact]
    public async Task A_re_dispatch_of_the_same_step_commits_a_replace_for_the_same_step_and_supersedes_the_earlier_batch()
    {
        var rig = Rig("""{"writes":["grade"]}""", document: """{"items":[{"id":"e1"}]}""");
        Guid stepResult = rig.Context.StepResultId;

        await rig.Service.ExecuteWithTimelineAsync(new ScriptedStep(StepStatus.Completed), rig.Context, rig.Step, default);
        await rig.Service.ExecuteWithTimelineAsync(new ScriptedStep(StepStatus.Completed), rig.Context, rig.Step, default);

        rig.Writer.Commits.Should().HaveCount(2);
        rig.Writer.Commits.Should().OnlyContain(c => c.Mode == TimelineBatchMode.Replace && c.StepResultId == stepResult && c.WorkflowStepId == rig.Step.Id);
        // A fake that honours Replace: the second batch of the same step result replaces the first, so one stays live.
        rig.Writer.Commits.GroupBy(c => (c.StepResultId, c.LoopSlot)).Should().ContainSingle();
    }

    [Fact]
    public void An_id_an_agent_wrote_into_its_output_is_not_offered_only_the_analysis_artifact_and_the_document_are()
    {
        WorkflowStep analyze = Step(1, StepType.VideoAnalyze);
        WorkflowStep agent = Step(2, StepType.Agent, """{"writes":["grade"]}""");
        WorkflowStep me = Step(3, StepType.Agent, """{"writes":["captions"]}""");
        StepExecutionContext context = new()
        {
            Execution = new WorkflowExecution(),
            Step = me,
            AllSteps = [analyze, agent, me],
            AccumulatedOutput = string.Empty,
            StepOutputHistory =
            [
                new StepOutputHistoryEntry(1, "a", """{"offeredEventIds":["e5"],"offeredMusicIds":["m1"]}"""),
                new StepOutputHistoryEntry(2, "b", """{"id":"e7","offeredEventIds":["e8"]}""")
            ],
            CurrentStepIndex = 0,
            IterationCount = 0,
            CorrelationId = "",
            CancellationToken = System.Threading.CancellationToken.None
        };

        IReadOnlySet<string> offered = WorkflowExecutorService.OfferedTimelineIds(
            context, me, new RunTimelineHead(Guid.Empty, Guid.Empty, 1, 1, """{"items":[{"id":"e1"}]}"""), []);

        offered.Should().BeEquivalentTo(["e5", "m1", "e1"]);
        offered.Should().NotContain(["e7", "e8"]);
    }

    [Fact]
    public async Task The_wired_moderator_refuses_a_review_verdict_as_well_as_a_block()
    {
        ReelBolt.WorkflowEngine.Execution.RunTimeline.GateTimelineTextModerator moderator = new(
            new FakeGate(review: true), new ReelBolt.Shared.Moderation.ModerationAttribution(
                Guid.Empty, null, null, null, null, ReelBolt.Shared.Moderation.ModerationSurface.GeneratedText, ReelBolt.Shared.Moderation.ModerationContentKind.Text));

        (await moderator.CheckAsync("hello", default)).Should().Be(TimelineTextVerdict.Refuse);
    }

    [Theory]
    [InlineData(TimelineRefusalReason.ValidatorRefused, FailureClass.PlatformInternal, false)]
    [InlineData(TimelineRefusalReason.TooManyActions, FailureClass.PlatformInternal, false)]
    [InlineData(TimelineRefusalReason.LaneNotWritable, FailureClass.PlatformInternal, false)]
    [InlineData(TimelineRefusalReason.ActionTooLong, FailureClass.PlatformInternal, false)]
    [InlineData(TimelineRefusalReason.EmptyBatch, FailureClass.PlatformInternal, false)]
    [InlineData(TimelineRefusalReason.RunTimelineFull, FailureClass.PlatformInternal, false)]
    [InlineData(TimelineRefusalReason.StaleBase, FailureClass.PlatformInternal, true)]
    [InlineData(TimelineRefusalReason.StoredDataUnreadable, FailureClass.PlatformInternal, true)]
    [InlineData(TimelineRefusalReason.LeaseLost, FailureClass.PlatformInternal, false)]
    public async Task A_refused_step_end_commit_fails_the_step_with_a_typed_code_and_the_right_class(
        TimelineRefusalReason reason, FailureClass expectedClass, bool retryable)
    {
        var rig = Rig("""{"writes":["grade"]}""", writer: new FailingWriter(reason));

        StepExecutionResult result = await rig.Service.ExecuteWithTimelineAsync(new ScriptedStep(StepStatus.Completed), rig.Context, rig.Step, default);

        result.Status.Should().Be(StepStatus.Failed);
        result.FailureCode.Should().Be("TIMELINE_COMMIT_REFUSED");
        result.FailureClass.Should().Be(expectedClass);
        result.Retryable.Should().Be(retryable);
        result.ErrorDetails.Should().Contain(reason.ToString());
    }

    [Fact]
    public void Declaring_lanes_does_not_drop_a_custom_input_mapping()
    {
        string? mapped = ExpressionEvaluator.ApplyInputMapping(
            """{"score":7,"title":"Hi"}""",
            """{"a":"$.score","b":"title","lanes":{"reads":["grade"],"writes":["grade"]},"n":5}""");

        mapped.Should().NotBeNull();
        mapped.Should().Contain("\"a\"").And.Contain("\"b\"").And.NotContain("lanes");
    }

    [Fact]
    public void WL035_checks_the_member_count_when_the_parallel_has_no_agent_list_and_WL038_reports_a_non_list()
    {
        Rule([Step(1, StepType.VideoAnalyze), Step(2, StepType.Parallel, """{"members":[{"writes":["grade"]}]}""")], "WL035")
            .Should().ContainSingle().Which.MessageKey.Should().Be("WL035.members");

        Rule([Step(1, StepType.Agent, """{"reads":"grade"}""")], "WL038").Should().ContainSingle();
        Rule([Step(1, StepType.Agent, """{"writes":{"grade":true}}""")], "WL038").Should().ContainSingle();
    }

    private sealed class LeakyStep : IStepExecutor
    {
        public StepType StepType => StepType.Agent;

        public async Task<StepExecutionResult> ExecuteAsync(StepExecutionContext context)
        {
            ITimelineHost host = TimelineStepAmbient.Host!;
            await host.CommitAsync(
                [new TimelineAction(TimelineActionKind.SetLook, TimelineLane.Grade, ["c1"], new Dictionary<string, string>(), "", "r", "a", Guid.Empty)],
                await host.HeadRevisionAsync(default), default);
            return new StepExecutionResult
            {
                Output = "SECRET-OUTPUT",
                NextStepIndex = 1,
                Status = StepStatus.Completed,
                OutputStorageKey = "secret-key",
                ArtifactStorageKey = "secret-artifact",
                ChatTranscriptJson = "secret-transcript",
                ToolCalls = [new AgentToolCallTrace { ToolName = "SetLook" }],
                Reasoning = ["secret reasoning"],
                TokensUsed = 123
            };
        }
    }

    [Theory]
    [InlineData(TimelineRefusalReason.ValidatorRefused)]
    [InlineData(TimelineRefusalReason.RunTimelineFull)]
    public async Task A_refused_flush_keeps_nothing_of_the_agents_work_and_is_refunded(TimelineRefusalReason reason)
    {
        var rig = Rig("""{"writes":["grade"]}""", writer: new FailingWriter(reason));

        StepExecutionResult result = await rig.Service.ExecuteWithTimelineAsync(new LeakyStep(), rig.Context, rig.Step, default);

        result.Status.Should().Be(StepStatus.Failed);
        result.FailureClass.Should().Be(FailureClass.PlatformInternal, "refunded");
        result.Output.Should().BeEmpty();
        result.OutputStorageKey.Should().BeNull();
        result.ArtifactStorageKey.Should().BeNull();
        result.ChatTranscriptJson.Should().BeNull();
        result.ToolCalls.Should().BeEmpty();
        result.Reasoning.Should().BeEmpty();
        result.TokensUsed.Should().Be(123, "the usage is still recorded");
        $"{result.ErrorDetails}{result.UserMessage}".ToLowerInvariant().Should().NotContain("secret");
    }

    [Fact]
    public async Task A_refused_flush_through_the_retry_wrapper_ends_in_a_failure_with_no_completed_result_to_cache_or_register()
    {
        var rig = Rig("""{"writes":["grade"]}""", writer: new FailingWriter(TimelineRefusalReason.RunTimelineFull));

        InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => rig.Service.ExecuteStepWithRetryAsync(new LeakyStep(), rig.Context, rig.Step, default));

        // The executor never gets a Completed result back: the cache store and the output registration both need one.
        ex.Message.ToLowerInvariant().Should().NotContain("secret");
    }

    private sealed class RecordingDiscarder : ReelBolt.WorkflowEngine.Execution.RunTimeline.IRefusedRenderDiscarder
    {
        public List<string> Discarded { get; } = [];

        public Task DiscardAsync(Guid projectId, Guid executionId, Guid stepResultId, string storageKey, System.Threading.CancellationToken ct)
        {
            Discarded.Add(storageKey);
            return Task.CompletedTask;
        }
    }

    /// <summary>Goes through the real AgentStepExecutor, whose own BeginScope holds the render tool's context.</summary>
    private static (StepExecutionContext Context, AgentStepExecutor Executor, string Key) RealAgentStep(WorkflowExecutionContextAccessor accessor)
    {
        StepExecutionContext context = AuthorFinalRenderReminderTests.Context(AgentType.DirectorAgent);
        context.Step.InputMappingJson = """{"lanes":{"writes":["grade"]}}""";
        context.StepResultId = Guid.NewGuid();
        string key = $"projects/{context.Execution.ProjectId}/outputFiles/{context.Execution.Id}/{context.StepResultId:N}/film.mp4";
        IReelBoltAgent agent = AuthorFinalRenderReminderTests.Agent(AgentType.DirectorAgent, (_, _) =>
        {
            ITimelineHost host = TimelineStepAmbient.Host!;
            host.CommitAsync(
                [new TimelineAction(TimelineActionKind.SetLook, TimelineLane.Grade, ["c1"], new Dictionary<string, string>(), "", "r", "a", Guid.Empty)],
                host.HeadRevisionAsync(default).GetAwaiter().GetResult(), default).GetAwaiter().GetResult();
            // What the render tool does: it writes the attempt's OWN context, the one AgentStepExecutor opened.
            accessor.Current!.PendingOutputStorageKey = key;
            return new AgentRunResult { Output = "{}", TokensUsed = 10 };
        });
        return (context, AuthorFinalRenderReminderTests.Executor(agent, accessor), key);
    }

    [Fact]
    public async Task A_film_the_real_agent_executor_uploaded_in_a_refused_attempt_is_deleted()
    {
        WorkflowExecutionContextAccessor accessor = new();
        RecordingDiscarder discarder = new();
        var rig = Rig("""{"writes":["grade"]}""", writer: new FailingWriter(TimelineRefusalReason.RunTimelineFull), accessor: accessor, discarder: discarder);
        var (context, executor, key) = RealAgentStep(accessor);

        StepExecutionResult result = await rig.Service.ExecuteWithTimelineAsync(executor, context, context.Step, default);

        result.Status.Should().Be(StepStatus.Failed);
        result.OutputStorageKey.Should().BeNull();
        discarder.Discarded.Should().Equal(key);
    }

    [Fact]
    public async Task A_film_the_real_agent_executor_uploaded_in_an_accepted_attempt_stays()
    {
        WorkflowExecutionContextAccessor accessor = new();
        RecordingDiscarder discarder = new();
        var rig = Rig("""{"writes":["grade"]}""", accessor: accessor, discarder: discarder);
        var (context, executor, key) = RealAgentStep(accessor);

        StepExecutionResult result = await rig.Service.ExecuteWithTimelineAsync(executor, context, context.Step, default);

        result.Status.Should().Be(StepStatus.Completed);
        result.OutputStorageKey.Should().Be(key);
        discarder.Discarded.Should().BeEmpty();
    }

    [Fact]
    public async Task The_discarder_only_deletes_the_step_results_own_render()
    {
        Guid project = Guid.NewGuid(), execution = Guid.NewGuid(), stepResult = Guid.NewGuid();
        List<string> deleted = [];
        Mock<Amazon.S3.IAmazonS3> s3 = new();
        s3.Setup(c => c.DeleteObjectAsync(It.IsAny<Amazon.S3.Model.DeleteObjectRequest>(), It.IsAny<System.Threading.CancellationToken>()))
            .Callback((Amazon.S3.Model.DeleteObjectRequest r, System.Threading.CancellationToken _) => deleted.Add(r.Key))
            .ReturnsAsync(new Amazon.S3.Model.DeleteObjectResponse());
        ReelBolt.WorkflowEngine.Execution.RunTimeline.RefusedRenderDiscarder discarder = new(
            s3.Object, new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<ReelBolt.WorkflowEngine.Execution.RunTimeline.RefusedRenderDiscarder>.Instance);

        // The legacy key with no step-result segment is shared by every attempt: refused.
        await discarder.DiscardAsync(project, execution, stepResult, $"projects/{project}/outputFiles/{execution}/film.mp4", default);
        // Another step result's, another project's, and a traversal: refused.
        await discarder.DiscardAsync(project, execution, stepResult, $"projects/{project}/outputFiles/{execution}/{Guid.NewGuid():N}/film.mp4", default);
        await discarder.DiscardAsync(project, execution, stepResult, $"projects/{Guid.NewGuid()}/outputFiles/{execution}/{stepResult:N}/film.mp4", default);
        await discarder.DiscardAsync(project, execution, stepResult, $"projects/{project}/outputFiles/{execution}/{stepResult:N}/../x/film.mp4", default);
        deleted.Should().BeEmpty();

        string own = $"projects/{project}/outputFiles/{execution}/{stepResult:N}/film.mp4";
        await discarder.DiscardAsync(project, execution, stepResult, own, default);
        deleted.Should().Contain(own);
    }

    [Fact]
    public void Only_ids_of_the_validators_shape_are_offered_from_the_head_document()
    {
        IReadOnlySet<string> offered = ReelBolt.WorkflowEngine.Execution.RunTimeline.TimelineOfferedIds.Collect(
            """{"items":[{"id":"e1"},{"id":"not an id"},{"id":"1b4e28ba-2fa1-11d2-883f-0016d3cca427"},{"id":"0123456789abcdef"}]}""", [], []);

        offered.Should().BeEquivalentTo(["e1", "0123456789abcdef"]);
    }
}
