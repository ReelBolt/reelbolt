using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Data.OutputSchemas;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.Shared.Workflows.RunTimeline.Tools;
using ReelBolt.WorkflowEngine.Agents;
using ReelBolt.WorkflowEngine.Execution;
using ReelBolt.WorkflowEngine.Execution.Caching;
using ReelBolt.WorkflowEngine.Execution.RunTimeline;
using ReelBolt.WorkflowEngine.Services.Video.Timeline.Translators;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Workflows.Lanes;

/// <summary>Phase 5: the Colorist writes its look onto the run timeline. Off is byte-identical.</summary>
public class DirectWriteTests
{
    private static readonly IReadOnlySet<TimelineLane> GradeOnly = new HashSet<TimelineLane> { TimelineLane.Grade };
    private static readonly TranslatorAuthor Author = new(Guid.NewGuid(), "Colorist");

    private static AgentRunResult Run(string output = "free text") => new() { Output = output, TokensUsed = 3 };

    private static TimelineAction Look(string look, params (string K, string V)[] words) => new(
        TimelineActionKind.SetLook, TimelineLane.Grade, ["s1"], new[] { ("look", look) }.Concat(words).ToDictionary(w => w.Item1, w => w.Item2), "", "", "Colorist", Author.Step);

    [Fact]
    public async Task The_look_the_tool_writes_equals_the_translated_decision_for_the_same_input()
    {
        ColorGradePlanOutput plan = new() { Look = "Filmic", Strength = "Subtle", ShadowTone = "Lifted", HighlightTone = "Softened", Reason = "crushed shadows" };
        EditorScratchTimelineHost host = new(Guid.NewGuid(), "Colorist", GradeOnly);
        using (TimelineStepAmbient.Enter(host))
            await new TimelineAgentTools().SetLook(plan.Look, "s0", plan.Strength, plan.ShadowTone, plan.HighlightTone, plan.Reason);

        TimelineAction written = (await host.ListBatchesAsync(default)).Single().Actions.Single();
        TimelineAction translated = GradeTranslator.Translate(Author, plan).Actions.Single();

        written.Kind.Should().Be(translated.Kind);
        written.Lane.Should().Be(translated.Lane);
        written.Words.Should().BeEquivalentTo(translated.Words, "one key set across the tool, the translator and the fold");
        GradeTranslator.ToPlan(written).Should().BeEquivalentTo(plan, o => o.Excluding(p => p.PlanRationale));
    }

    [Fact]
    public async Task A_warm_look_with_shadow_and_highlight_words_comes_out_in_the_folded_document()
    {
        EditorScratchTimelineHost host = new(Guid.NewGuid(), "Colorist", GradeOnly);
        using (TimelineStepAmbient.Enter(host))
            await new TimelineAgentTools().SetLook("Warm", "s1", "Normal", "Lifted", "Brightened");
        TimelineAction withTones = (await host.ListBatchesAsync(default)).Single().Actions.Single();
        TimelineAction without = withTones with { Words = new Dictionary<string, string> { ["look"] = "warm", ["strength"] = "normal" } };

        string Folded(TimelineAction a) => JsonSerializer.Serialize(ShadowTimelineTests.Fold(ShadowTimelineTests.EditMyVideoAnchors(), a).Document, EditTimelineJson.Options);

        Folded(withTones).Should().NotBe(Folded(without), "the shadow and highlight tones reach the folded grade");
    }

    [Fact]
    public void A_look_with_only_a_look_word_comes_back_with_empty_tones()
    {
        TimelineAction action = GradeTranslator.Translate(Author, new ColorGradePlanOutput { Look = "None" }).Actions.Single();
        ColorGradePlanOutput? plan = GradeTranslator.ToPlan(action);
        plan!.Look.Should().Be("None");
        plan.Strength.Should().BeEmpty();
        GradeTranslator.ToPlan(action with { Kind = TimelineActionKind.AddNote }).Should().BeNull();
    }

    [Fact]
    public void Off_the_prompt_and_the_tools_are_the_same_instances()
    {
        IReadOnlyList<Microsoft.Extensions.AI.AIFunction> tools = [];
        TimelineWriteAmbient.Augment(tools, AgentType.Colorist).Should().BeSameAs(tools);
        TimelineWriteAmbient.Decorate("prompt", AgentType.Colorist).Should().BeSameAs("prompt");
        AgentRunResult own = Run();
        ColoristDirectWrite.Reconcile(own, []).Should().BeSameAs(own);
    }

    [Fact]
    public void Only_the_colour_agents_get_the_write_block_and_it_is_grade_only()
    {
        using (TimelineStepAmbient.Enter(new EditorScratchTimelineHost(Guid.NewGuid(), "Colorist", GradeOnly)))
        {
            TimelineWriteAmbient.Decorate("prompt", AgentType.Colorist).Should().StartWith("prompt").And.Contain(TimelineWriteGuidance.Marker).And.Contain("SetLook");
            TimelineWriteAmbient.Decorate("prompt", AgentType.ColorGradeDirector).Should().Contain(TimelineWriteGuidance.Marker);
            TimelineWriteAmbient.Decorate("prompt", AgentType.MotionGraphicsDirector).Should().Be("prompt", "the graphics room stays on its own plan");
            TimelineWriteAmbient.Augment([], AgentType.MotionGraphicsDirector).Should().BeEmpty();
            TimelineWriteAmbient.Allowed("SetLook", GradeOnly).Should().BeTrue();
            TimelineWriteAmbient.Allowed("KeepSpans", GradeOnly).Should().BeFalse();
            TimelineWriteAmbient.Allowed("ReadTimeline", GradeOnly).Should().BeTrue();
        }

        TimelineWriteAmbient.Decorate("prompt", AgentType.Colorist).Should().Be("prompt");
    }

    [Fact]
    public void The_receipt_carries_the_written_look_in_the_plan_form_the_compile_reads()
    {
        AgentRunResult result = ColoristDirectWrite.Reconcile(Run(), [Look("warm", ("strength", "normal"))]);
        result.Output.Should().Contain("\"look\":\"Warm\"").And.Contain("\"strength\":\"Normal\"");
        result.TokensUsed.Should().Be(3);
    }

    [Fact]
    public void A_later_remove_takes_the_look_back_out_of_the_receipt()
    {
        TimelineAction first = Look("warm");
        string key = TimelineItemKeys.KeysFor([first]).Single();
        TimelineAction remove = new(TimelineActionKind.RemoveItem, TimelineLane.Grade, [key], new Dictionary<string, string>(), "", "", "Colorist", Author.Step);
        ColoristDirectWrite.LastLook([first, remove]).Should().BeNull();
        ColoristDirectWrite.LastLook([first, remove, Look("cool")])!.Words["look"].Should().Be("cool");
        AgentRunResult own = Run();
        ColoristDirectWrite.Reconcile(own, [first, remove]).Should().BeSameAs(own);
    }

    [Fact]
    public async Task A_written_look_is_read_from_the_steps_host_and_a_step_without_one_reads_nothing()
    {
        (await ColoristDirectWrite.WrittenAsync()).Should().BeEmpty();
        EditorScratchTimelineHost host = new(Guid.NewGuid(), "Colorist", GradeOnly);
        using (TimelineStepAmbient.Enter(host))
            (await ColoristDirectWrite.WrittenAsync()).Should().BeEmpty("the scratch host holds no pending batch");
    }

    private sealed class FakeTimeline : IRunTimelineStore, IRunTimelineWriter
    {
        public Task<RunTimelineHead?> GetHeadAsync(Guid executionId, CancellationToken ct) =>
            Task.FromResult<RunTimelineHead?>(new RunTimelineHead(executionId, Guid.Empty, 0, 0, "{}"));
        public Task<RunTimelineHead?> GetSnapshotAsync(Guid executionId, long revision, CancellationToken ct) => Task.FromResult<RunTimelineHead?>(null);
        public Task<IReadOnlyList<TimelineBatch>> ListBatchesAsync(Guid executionId, bool includeSuperseded, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<TimelineBatch>>([]);
        public Task<bool> IsQuarantinedAsync(Guid executionId, CancellationToken ct) => Task.FromResult(false);
        public Task<RunTimelineHead?> EnsureAsync(Guid executionId, string seedDocumentJson, CancellationToken ct) => GetHeadAsync(executionId, ct);
        public Task<TimelineCommitResult> CommitAsync(TimelineCommitRequest request, CancellationToken ct) =>
            Task.FromResult(new TimelineCommitResult(true, TimelineItemKeys.KeysFor(request.Actions), [], 1));
        public Task<TimelineSupersedeResult> SupersedeAsync(Guid executionId, Guid stepResultId, CancellationToken ct) =>
            Task.FromResult(new TimelineSupersedeResult(TimelineSupersedeOutcome.NothingToSupersede, 0, 0));
    }

    [Fact]
    public async Task A_failing_first_attempt_leaves_one_set_of_items_after_the_retry()
    {
        FakeTimeline timeline = new();
        Guid step = Guid.NewGuid();
        RunTimelineHost host = new(timeline, timeline, Guid.NewGuid(), Guid.NewGuid(), step, "Director", GradeOnly);
        using (TimelineStepAmbient.Enter(host))
        {
            TimelineAgentTools tools = new();
            await tools.SetLook("Warm", "s1");
            (await ColoristDirectWrite.WrittenAsync()).Should().HaveCount(1);

            // The retry of the same step starts from nothing, never on top of the failed attempt.
            host.ResetPending();
            (await ColoristDirectWrite.WrittenAsync()).Should().BeEmpty();
            await tools.SetLook("Cool", "s1");
            IReadOnlyList<TimelineAction> written = await ColoristDirectWrite.WrittenAsync();
            written.Should().HaveCount(1);
            written[0].Words["look"].Should().Be("cool");
        }
    }

    [Fact]
    public void A_step_that_declares_lanes_is_never_served_from_the_cache_whatever_its_cache_mode()
    {
        WorkflowStep Colorist(string? lanes, StepCacheMode mode) => new()
        {
            Id = Guid.NewGuid(),
            StepType = StepType.Agent,
            CacheMode = mode,
            AgentDefinition = new AgentDefinition { Id = Guid.NewGuid(), AgentType = AgentType.Colorist, Name = "Colorist" },
            InputMappingJson = lanes
        };

        StepCachePolicy policy = new();
        policy.IsCacheable(Colorist("""{"lanes":{"writes":["grade"]}}""", StepCacheMode.Always)).Should().BeFalse();
        policy.IsCacheable(Colorist("""{"lanes":{"writes":["grade"]}}""", StepCacheMode.Default)).Should().BeFalse();
    }

    [Fact]
    public async Task A_room_hides_the_host_from_seats_and_the_solo_fallback_and_enters_it_again_only_for_the_director()
    {
        RunTimelineHost host = new(new FakeTimeline(), new FakeTimeline(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "Room", GradeOnly);
        using (TimelineStepAmbient.Enter(host))
        {
            ITimelineHost? writeHost = TimelineStepAmbient.Host;
            using (TimelineStepAmbient.Suspend())
            {
                // A seat (a Colorist) and the solo fallback run here: no host, so no tools and no block.
                TimelineStepAmbient.Host.Should().BeNull();
                TimelineWriteAmbient.Decorate("seat prompt", AgentType.Colorist).Should().BeSameAs("seat prompt");
                IReadOnlyList<Microsoft.Extensions.AI.AIFunction> seatTools = [];
                TimelineWriteAmbient.Augment(seatTools, AgentType.Colorist).Should().BeSameAs(seatTools);
                (await new TimelineAgentTools().SetLook("Warm", "s1")).Should().Contain("no_timeline");

                // The director's synthesis run: the host is entered again, and what a seat somehow wrote before it is dropped first.
                using (TimelineStepAmbient.Enter(writeHost!))
                {
                    writeHost!.ResetPending();
                    TimelineWriteAmbient.Decorate("director prompt", AgentType.ColorGradeDirector).Should().Contain(TimelineWriteGuidance.Marker);
                    (await new TimelineAgentTools().SetLook("Cool", "s1")).Should().Contain("\"ok\":true");
                    IReadOnlyList<TimelineAction> written = await ColoristDirectWrite.WrittenAsync();
                    written.Should().ContainSingle().Which.Words["look"].Should().Be("cool");
                }

                TimelineStepAmbient.Host.Should().BeNull("the policy retry and everything after the synthesis stay masked");
            }

            TimelineStepAmbient.Host.Should().BeSameAs(host, "leaving the room restores the step's host");
        }
    }

    [Fact]
    public void A_later_revise_of_the_look_is_folded_into_the_receipt()
    {
        TimelineAction first = Look("warm", ("strength", "normal"));
        string key = TimelineItemKeys.KeysFor([first]).Single();
        TimelineAction revise = new(
            TimelineActionKind.ReviseItem, TimelineLane.Grade, [key], new Dictionary<string, string> { ["intensity"] = "strong" }, "", "", "Colorist", Author.Step);

        TimelineAction look = ColoristDirectWrite.LastLook([first, revise])!;
        look.Words["look"].Should().Be("warm");
        look.Words["strength"].Should().Be("strong");
        ColoristDirectWrite.Reconcile(Run(), [first, revise]).Output.Should().Contain("\"strength\":\"Strong\"");
    }
}
