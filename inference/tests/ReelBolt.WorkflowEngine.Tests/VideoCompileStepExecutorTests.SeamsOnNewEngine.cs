#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Execution;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Billing;
using ReelBolt.WorkflowEngine.Services.Storage;
using ReelBolt.WorkflowEngine.Tests.Billing;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>
/// A seam the run timeline cannot place, through the real VideoCompile step: with the new rendering on (a following render of the run timeline) the step
/// fails with the refunded code and the plain sentence, and the credit hold is released, not settled; with it off the same input compiles and renders.
/// The store reports the seam as not placed (what the fold does for a seam into a stretch no kept span made; that cause is covered on its own).
/// </summary>
public partial class VideoCompileStepExecutorTests
{
    private sealed class SeamDroppingWriter : IRunTimelineWriter
    {
        public Task<RunTimelineHead> EnsureAsync(Guid executionId, string seedDocumentJson, CancellationToken ct) =>
            Task.FromResult(new RunTimelineHead(executionId, Guid.Empty, 0, 1, seedDocumentJson));

        public Task<TimelineCommitResult> CommitAsync(TimelineCommitRequest request, CancellationToken ct) =>
            Task.FromResult(new TimelineCommitResult(
                true, TimelineItemKeys.KeysFor(request.Actions),
                [new TimelineActionDrop(TimelineItemKeys.Key(request.WorkflowStepId, TimelineActionKind.SetSeam, ["s1"], 0), TimelineDropReason.SeamNotPlaced)],
                request.BaseRevision + 1));

        public Task<TimelineSupersedeResult> SupersedeAsync(Guid executionId, Guid stepResultId, CancellationToken ct) =>
            Task.FromResult(new TimelineSupersedeResult(TimelineSupersedeOutcome.NothingToSupersede, 0, 0));
    }

    private static (VideoCompileStepExecutor Executor, StepExecutionContext Context) SeamRun(bool newRendering)
    {
        VideoAnalysisArtifact artifact = BuildArtifact(
            shots: new[] { ("s0", 0.0, 4.0), ("s1", 6.0, 10.0) },
            offeredIds: new[] { "s0", "s1" });
        // The film the artifact describes is a project file, so the cut itself places cleanly and the seam is the only thing the store reports.
        artifact = artifact with { Sources = [new VideoAnalysisSourceInfo(0, "k", artifact.Media, ProjectFileId: Guid.NewGuid())] };
        StepExecutionContext context = CreateContext(
            artifact, BuildDecisionJson(("s0", "s0", "keep"), ("s1", "s1", "keep")), out Mock<IProjectFileWorkspace> workspace,
            configOverride: cfg => cfg with
            {
                TransitionPolicy = VideoTransitionPolicy.Auto,
                ShadowTimeline = true,
                ShadowOnly = newRendering,
                PrePaddingMs = 0,
                PostPaddingMs = 0
            });
        if (newRendering)
            context.AllSteps.Add(new WorkflowStep { Id = Guid.NewGuid(), StepOrder = 4, StepType = StepType.TimelineRender, TimelineRenderConfigJson = """{"version":1,"useRunTimeline":true}""" });

        ServiceCollection services = new();
        services.AddSingleton<IRunTimelineWriter>(new SeamDroppingWriter());
        IServiceScopeFactory scopes = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        return (CreateExecutor(workspace, scopeFactory: scopes), context);
    }

    private static string FailureText(StepExecutionResult result)
    {
        using JsonDocument doc = JsonDocument.Parse(result.Output);
        return doc.RootElement.GetProperty("error").GetProperty("message").GetString() ?? string.Empty;
    }

    [Fact]
    public async Task A_seam_the_run_timeline_cannot_place_fails_the_step_with_the_refunded_code_and_the_plain_sentence_and_releases_the_hold()
    {
        (VideoCompileStepExecutor executor, StepExecutionContext context) = SeamRun(newRendering: true);

        using UnsettledHoldTestKit kit = new();
        await kit.GrantAsync(100_000);
        CreditGate gate = kit.Gate();
        CreditReservation hold = await gate.ReserveAsync(kit.Org, context.Execution.Id, Guid.NewGuid(), UnsettledHoldTestKit.HoldMillis);
        hold.ReservationId.Should().NotBeNull();

        StepExecutionResult result = await executor.ExecuteAsync(context);

        // (1) the code and the refundable class; changing the code breaks this line.
        result.Status.Should().Be(StepStatus.Failed, because: result.Output);
        result.FailureCode.Should().Be("RENDER_PART_UNSUPPORTED");
        ErrorCode(result).Should().Be("RENDER_PART_UNSUPPORTED");
        result.FailureClass.Should().Be(FailureClass.PlatformInternal);
        CreditGate.IsRefundable(result.FailureClass).Should().BeTrue();

        // (3) the plain customer sentence: what cannot be rendered, what to do, none of our words.
        string text = FailureText(result);
        text.Should().StartWith("1 part(s) of this edit (a transition between two clips that cannot be made yet)").And.Contain("a transition between two clips that cannot be made yet").And.Contain("Pick another transition, or no transition, and run it again.");
        text.Should().NotContainEquivalentOf("switch").And.NotContainEquivalentOf("engine").And.NotContainEquivalentOf("RENDER_");

        // (2) the hold is released, not settled: the balance is whole and the ledger has a release and no settle.
        CreditSettlement settled = await gate.ReleaseAsync(hold.ReservationId, result.FailureClass);
        settled.Ok.Should().BeTrue();
        (await kit.BalanceAsync()).BalanceMillis.Should().Be(100_000, "a gap of ours is never charged");
        IReadOnlyList<ReelBolt.Shared.Data.Models.Billing.CreditLedgerEntry> entries = await kit.EntriesAsync();
        entries.Select(e => e.Kind).Should().Contain(ReelBolt.Shared.Data.Models.Billing.CreditLedgerEntryKind.Release)
            .And.NotContain(ReelBolt.Shared.Data.Models.Billing.CreditLedgerEntryKind.Settle);
    }

    [Fact]
    public async Task With_the_new_rendering_off_the_same_input_compiles_and_renders_the_film()
    {
        (VideoCompileStepExecutor executor, StepExecutionContext context) = SeamRun(newRendering: false);

        StepExecutionResult result = await executor.ExecuteAsync(context);

        result.Status.Should().Be(StepStatus.Completed, because: result.ErrorDetails ?? result.Output);
        result.FailureCode.Should().BeNull();
        using JsonDocument doc = JsonDocument.Parse(result.Output);
        doc.RootElement.TryGetProperty("error", out _).Should().BeFalse();
    }

    [Fact]
    public async Task A_cut_of_more_than_eighty_spans_on_the_single_pass_encoder_keeps_a_plan_that_lays_no_sound_ramp()
    {
        (string Id, double Start, double End)[] shots = [.. Enumerable.Range(0, 85).Select(i => ($"s{i}", i * 2.0, i * 2.0 + 1.0))];
        VideoAnalysisArtifact artifact = BuildArtifact(shots: shots, offeredIds: [.. shots.Select(s => s.Id)]);
        artifact = artifact with { Sources = [new VideoAnalysisSourceInfo(0, "k", artifact.Media, ProjectFileId: Guid.NewGuid())] };
        StepExecutionContext context = CreateContext(
            artifact, BuildDecisionJson([.. shots.Select(s => (s.Id, s.Id, "keep"))]), out Mock<IProjectFileWorkspace> workspace,
            configOverride: cfg => cfg with
            {
                Mode = VideoCompileMode.Reencode,
                TransitionPolicy = VideoTransitionPolicy.Auto,
                ShadowTimeline = true,
                ShadowOnly = true,
                PrePaddingMs = 0,
                PostPaddingMs = 0,
                MaxSegments = 200
            });

        StepExecutionResult result = await CreateExecutor(workspace).ExecuteAsync(context);

        result.Status.Should().Be(StepStatus.Completed, because: result.ErrorDetails ?? result.Output);
        using JsonDocument doc = JsonDocument.Parse(result.Output);
        JsonElement treatments = doc.RootElement.GetProperty("transitions").GetProperty("treatments");
        treatments.GetProperty("AudioOnly").GetInt32().Should().BeGreaterThan(64, "the density cap makes every seam audio-only");
        doc.RootElement.GetProperty("transitions").GetProperty("audioRampSkipped").GetBoolean().Should().BeTrue();
        doc.RootElement.TryGetProperty("programPlan", out JsonElement plan).Should().BeTrue("the compile kept a plan even though it laid nothing");
        plan.GetProperty("seams").GetArrayLength().Should().Be(0, "the single-pass encoder wrote no sound ramp, so the timeline lays plain audio cuts");
    }
}

