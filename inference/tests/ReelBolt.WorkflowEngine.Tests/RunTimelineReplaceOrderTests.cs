using System;
using System.Collections.Generic;
using System.Linq;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Data;
using ReelBolt.WorkflowEngine.Execution.RunTimeline;
using ReelBolt.WorkflowEngine.Services;
using Xunit;
using Task = System.Threading.Tasks.Task;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>
/// Fable review item 11 (docs/design/shared-project-engine.md, replace batches): a Replace batch keeps the slot's original fold
/// position, so what is anchored on the cut (sound, captions) still finds it when the cut is written again by a Retry or a review
/// pass. A fork for a change request is built from the current compiler revision, a Retry inside a run from the run's stamped one.
/// </summary>
public sealed class RunTimelineReplaceOrderTests
{
    /// <summary>A cut action adds a track named for it; a sound or captions action is anchored on that track and drops when it is not there.</summary>
    private sealed class AnchoredFold : ITimelineFold
    {
        public bool Supports(int compilerRevision) => true;

        public TimelineFoldResult Fold(EditTimeline baseDocument, IReadOnlyList<TimelineBatch> batches)
        {
            EditTimeline doc = baseDocument;
            List<string> applied = [];
            List<TimelineActionDrop> dropped = [];
            foreach (TimelineAction a in batches.SelectMany(b => b.Actions))
            {
                string name = a.Kind + ":" + a.Ids[0];
                if (a.Kind != TimelineActionKind.KeepSpans && doc.Tracks.All(t => t.Name != "cut"))
                {
                    dropped.Add(new TimelineActionDrop(name, TimelineDropReason.TargetGone));
                    continue;
                }

                string trackName = a.Kind == TimelineActionKind.KeepSpans ? "cut" : name;
                doc = doc with { Tracks = [.. doc.Tracks, new Track(Guid.NewGuid(), TrackKind.Video, trackName, null, 1, false, true, false, false, null, [])] };
                applied.Add(name);
            }

            return new TimelineFoldResult(doc, applied, dropped);
        }
    }

    private static async System.Threading.Tasks.Task<(RunTimelineService Svc, Guid Exec, Guid CutStep)> SetupAsync()
    {
        ServiceCollection sc = new();
        string dbName = Guid.NewGuid().ToString();
        sc.AddDbContext<WorkflowEngineDbContext>(o => o.UseInMemoryDatabase(dbName));
        ServiceProvider sp = sc.BuildServiceProvider();
        ExecutionLeaseService lease = new(sp.GetRequiredService<IServiceScopeFactory>(), new ConfigurationBuilder().Build(), NullLogger<ExecutionLeaseService>.Instance);
        Guid project = Guid.NewGuid();
        Guid exec = Guid.NewGuid();
        EditTimeline seed = new(Guid.NewGuid(), project, "run",
            new EditTimelineSettings(1920, 1080, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0), [], []);
        string seedJson = RunTimelineService.WriteDoc(seed);
        using (IServiceScope s = sp.CreateScope())
        {
            WorkflowEngineDbContext db = s.ServiceProvider.GetRequiredService<WorkflowEngineDbContext>();
            db.Projects.Add(new Project { Id = project });
            db.WorkflowExecutions.Add(new WorkflowExecution { Id = exec, ProjectId = project, LeaseOwner = lease.InstanceId });
            db.RunTimelines.Add(new RunTimelineRow
            {
                ExecutionId = exec,
                ProjectId = project,
                DocumentJson = seedJson,
                SeedDocumentJson = seedJson,
                CompilerRevision = TimelineCompilerRevision.Current
            });
            db.RunTimelineSnapshots.Add(new RunTimelineSnapshotRow { ExecutionId = exec, Revision = 0, DocumentJson = seedJson, CompilerRevision = TimelineCompilerRevision.Current });
            await db.SaveChangesAsync();
        }

        return (new RunTimelineService(sp.GetRequiredService<IServiceScopeFactory>(), new AnchoredFold(), lease), exec, Guid.NewGuid());
    }

    private static TimelineAction Act(TimelineActionKind kind, TimelineLane lane, string id, Guid step) =>
        new(kind, lane, [id], new Dictionary<string, string>(), "", "why", "Agent", step);

    private static TimelineCommitRequest Req(Guid exec, Guid stepResult, Guid workflowStep, long baseRev, TimelineAction action) =>
        new(exec, stepResult, null, null, null, null, null, TimelineBatchMode.Replace, baseRev, [action], null, workflowStep);

    [Fact]
    public async Task A_cut_written_again_keeps_its_sound_and_its_captions()
    {
        (RunTimelineService svc, Guid exec, Guid cutStep) = await SetupAsync();
        Guid soundStep = Guid.NewGuid(), captionStep = Guid.NewGuid();
        TimelineCommitResult c1 = await svc.CommitAsync(Req(exec, Guid.NewGuid(), cutStep, 0, Act(TimelineActionKind.KeepSpans, TimelineLane.Cut, "s1", cutStep)), default);
        c1.Ok.Should().BeTrue($"{c1.Refusal} {string.Join("; ", c1.Violations ?? [])}");
        (await svc.CommitAsync(Req(exec, Guid.NewGuid(), soundStep, 1, Act(TimelineActionKind.PlaceSound, TimelineLane.Sound, "e1", soundStep)), default)).Ok.Should().BeTrue();
        (await svc.CommitAsync(Req(exec, Guid.NewGuid(), captionStep, 2, Act(TimelineActionKind.AddTitle, TimelineLane.Captions, "c1", captionStep)), default)).Ok.Should().BeTrue();

        // The cut step runs again (a Retry or a review pass: a NEW step-result row for the same workflow step).
        TimelineCommitResult again = await svc.CommitAsync(
            Req(exec, Guid.NewGuid(), cutStep, 3, Act(TimelineActionKind.KeepSpans, TimelineLane.Cut, "s2", cutStep)), default);

        again.Ok.Should().BeTrue();
        EditTimeline head = RunTimelineService.ReadDoc((await svc.GetHeadAsync(exec, default))!.DocumentJson);
        head.Tracks.Select(t => t.Name).Should().BeEquivalentTo(["cut", "PlaceSound:e1", "AddTitle:c1"],
            "the sound and the captions were placed on the cut and must survive its replacement");
        (await svc.ListBatchesAsync(exec, false, default)).Should().HaveCount(3, "the replaced batch left the fold, the other two stay");
    }
}
