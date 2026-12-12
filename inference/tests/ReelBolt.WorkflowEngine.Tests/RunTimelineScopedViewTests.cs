using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Execution.RunTimeline;
using Xunit;
using Task = System.Threading.Tasks.Task;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>A render scoped to one compile folds the seed with that compile's batches and the batches of steps that are no compile's, never the other compile's.</summary>
public class RunTimelineScopedViewTests
{
    private static async Task Commit(RunTimelineServiceTests.Env e, long baseRevision, Guid workflowStep, string anchor)
    {
        TimelineCommitRequest request = RunTimelineServiceTests.Req(e, Guid.NewGuid(), baseRevision, RunTimelineServiceTests.Act(workflowStep, anchor));
        request = request with { WorkflowStepId = workflowStep, Actions = [.. request.Actions.Select(a => a with { AuthorStep = workflowStep })] };
        (await e.Svc.CommitAsync(request, default)).Ok.Should().BeTrue();
    }

    private static List<string> TrackNames(EditTimeline document) => [.. document.Tracks.Select(t => t.Name)];

    [Fact]
    public async Task The_scoped_view_of_one_pair_holds_its_own_batches_and_the_shared_ones_but_not_the_other_pairs()
    {
        RunTimelineServiceTests.Env e = await RunTimelineServiceTests.SetupAsync();
        Guid shared = Guid.NewGuid(), firstResolve = Guid.NewGuid(), firstCompile = Guid.NewGuid(), secondResolve = Guid.NewGuid(), secondCompile = Guid.NewGuid();
        await Commit(e, 0, shared, "shared");
        await Commit(e, 1, firstResolve, "first-resolve");
        await Commit(e, 2, firstCompile, "first-compile");
        await Commit(e, 3, secondResolve, "second-resolve");
        await Commit(e, 4, secondCompile, "second-compile");
        RunTimelineHead head = (await e.Svc.GetHeadAsync(e.Exec, default))!;
        RunTimelineService.ReadDoc(head.DocumentJson).Tracks.Should().HaveCount(5);

        RunTimelineScopedView second = (await e.Svc.GetScopedAsync(e.Exec, new HashSet<Guid> { firstResolve, firstCompile }, default))!;
        RunTimelineScopedView first = (await e.Svc.GetScopedAsync(e.Exec, new HashSet<Guid> { secondResolve, secondCompile }, default))!;

        second.Refusal.Should().BeNull();
        RunTimelineService.ReadDoc(second.Head.DocumentJson).Tracks.Should().HaveCount(3);
        second.Batches.Should().HaveCount(3).And.NotContain(b => b.WorkflowStepId == firstResolve || b.WorkflowStepId == firstCompile);
        second.Head.Revision.Should().Be(head.Revision);
        RunTimelineService.ReadDoc(first.Head.DocumentJson).Tracks.Should().HaveCount(3);
        first.Batches.Select(b => b.WorkflowStepId).Should().Equal(shared, firstResolve, firstCompile);
        TrackNames(RunTimelineService.ReadDoc(first.Head.DocumentJson)).Intersect(TrackNames(RunTimelineService.ReadDoc(second.Head.DocumentJson)))
            .Should().HaveCount(1, "only the shared batch's track is in both films");
    }

    [Fact]
    public async Task The_committed_documents_of_a_scoped_view_are_the_fold_up_to_each_kept_batch()
    {
        RunTimelineServiceTests.Env e = await RunTimelineServiceTests.SetupAsync();
        Guid firstCompile = Guid.NewGuid(), secondCompile = Guid.NewGuid();
        await Commit(e, 0, firstCompile, "first");
        await Commit(e, 1, secondCompile, "second");

        RunTimelineScopedView second = (await e.Svc.GetScopedAsync(e.Exec, new HashSet<Guid> { firstCompile }, default))!;

        second.Batches.Should().ContainSingle();
        second.Committed.Should().ContainKey(2);
        second.Committed[2].Tracks.Should().HaveCount(1);
        TrackNames(second.Committed[2]).Should().Equal(TrackNames(RunTimelineService.ReadDoc(second.Head.DocumentJson)));
    }

    [Fact]
    public async Task A_view_that_leaves_nothing_out_is_the_head()
    {
        RunTimelineServiceTests.Env e = await RunTimelineServiceTests.SetupAsync();
        await Commit(e, 0, Guid.NewGuid(), "a");
        await Commit(e, 1, Guid.NewGuid(), "b");

        RunTimelineScopedView all = (await e.Svc.GetScopedAsync(e.Exec, new HashSet<Guid>(), default))!;

        TrackNames(RunTimelineService.ReadDoc(all.Head.DocumentJson)).Should().Equal(
            TrackNames(RunTimelineService.ReadDoc((await e.Svc.GetHeadAsync(e.Exec, default))!.DocumentJson)));
    }

    [Fact]
    public void The_left_out_steps_are_the_compiles_and_cut_only_resolves_outside_the_scope()
    {
        WorkflowStep Make(StepType type, string? config = null) => new() { Id = Guid.NewGuid(), StepType = type, PlanConfigJson = config };
        WorkflowStep agent = Make(StepType.Agent), cut = Make(StepType.ResolveRunTimeline), plan = Make(StepType.ResolveRunTimeline, "{\"shadowOnly\":true}");
        WorkflowStep otherCut = Make(StepType.ResolveRunTimeline), otherPlan = Make(StepType.ResolveRunTimeline, "{\"shadowOnly\":true}");

        IReadOnlySet<Guid> leftOut = RunTimelineScope.LeftOut([agent, cut, plan, otherCut, otherPlan], [cut.Id, plan.Id]);

        leftOut.Should().BeEquivalentTo([otherCut.Id, otherPlan.Id]);
    }
}
