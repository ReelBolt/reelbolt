#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Data;
using ReelBolt.WorkflowEngine.Services;
using ReelBolt.WorkflowEngine.Execution.RunTimeline;
using ReelBolt.WorkflowEngine.Services.Video.Timeline;
using ReelBolt.WorkflowEngine.Services.Video.Timeline.Anchors;
using Xunit;
using Task = System.Threading.Tasks.Task;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>Per-run anchors: the engine fold gets the run's anchors from the resolver, once per commit.</summary>
public class RunTimelineAnchorsTests
{
    private sealed class FixedPart(ITimelineAnchors anchors) : ITimelineAnchorsPart
    {
        public Task<ITimelineAnchors?> TryResolveAsync(Guid executionId, Guid projectId, CancellationToken ct) =>
            Task.FromResult<ITimelineAnchors?>(anchors);
    }

    private sealed class NoPart : ITimelineAnchorsPart
    {
        public Task<ITimelineAnchors?> TryResolveAsync(Guid executionId, Guid projectId, CancellationToken ct) =>
            Task.FromResult<ITimelineAnchors?>(null);
    }

    private static async Task<(ServiceProvider Sp, ExecutionLeaseService Lease, Guid Project, Guid Exec)> SetupAsync()
    {
        ServiceCollection sc = new();
        string name = Guid.NewGuid().ToString();
        sc.AddDbContext<WorkflowEngineDbContext>(o => o.UseInMemoryDatabase(name));
        ServiceProvider sp = sc.BuildServiceProvider();
        ExecutionLeaseService lease = new(sp.GetRequiredService<IServiceScopeFactory>(), new ConfigurationBuilder().Build(), NullLogger<ExecutionLeaseService>.Instance);
        Guid project = Guid.NewGuid();
        Guid exec = Guid.NewGuid();
        using IServiceScope s = sp.CreateScope();
        WorkflowEngineDbContext db = s.ServiceProvider.GetRequiredService<WorkflowEngineDbContext>();
        db.Projects.Add(new Project { Id = project });
        db.WorkflowExecutions.Add(new WorkflowExecution { Id = exec, ProjectId = project, LeaseOwner = lease.InstanceId });
        foreach (Guid file in new[] { ShadowTimelineTests.SourceFile, ShadowTimelineTests.MusicFile })
            db.ProjectFiles.Add(new ProjectFile { Id = file, ProjectId = project });
        await db.SaveChangesAsync();
        return (sp, lease, project, exec);
    }

    private static RunTimelineService Service(ServiceProvider sp, ExecutionLeaseService lease, ITimelineFold fold, params ITimelineAnchorsPart[] parts) =>
        new(sp.GetRequiredService<IServiceScopeFactory>(), fold, lease, new TimelineAnchorsResolver(parts));

    private static async Task SeedAsync(RunTimelineService svc, Guid project, Guid exec)
    {
        EditTimeline seed = new(Guid.NewGuid(), project, "run",
            new EditTimelineSettings(1920, 1080, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0), [], []);
        await svc.EnsureAsync(exec, RunTimelineService.WriteDoc(seed), default);
    }

    private static TimelineAction Act(TimelineActionKind kind, params string[] ids) =>
        new(kind, TimelineActionKinds.DefaultLane(kind) ?? TimelineLane.Notes, ids, new Dictionary<string, string>(), "", "t", "agent", ShadowTimelineTests.Author.Step);

    [Fact]
    public async Task A_commit_of_keep_spans_and_music_folds_with_the_runs_anchors_and_nothing_drops()
    {
        (ServiceProvider sp, ExecutionLeaseService lease, Guid project, Guid exec) = await SetupAsync();
        RunTimelineService svc = Service(
            sp, lease, new TimelineFold(new TimelinePrimitives(), new NoTimelineAnchors()), new NoPart(), new FixedPart(ShadowTimelineTests.EditMyVideoAnchors()));
        await SeedAsync(svc, project, exec);

        TimelineCommitResult r = await svc.CommitAsync(
            new TimelineCommitRequest(
                exec, ShadowTimelineTests.Author.Step, null, null, null, null, null, TimelineBatchMode.Replace, 0,
                [Act(TimelineActionKind.KeepSpans, "s1", "s2"), Act(TimelineActionKind.PlaceMusic, "m1")]),
            default);

        r.Ok.Should().BeTrue(string.Join("; ", r.Violations ?? []));
        r.Dropped.Should().BeEmpty();
        r.Applied.Should().HaveCount(2);
        EditTimeline head = RunTimelineService.ReadDoc((await svc.GetHeadAsync(exec, default))!.DocumentJson);
        head.Tracks.Select(t => t.Name).Should().Contain(["V1", "A1", "Music"]);
    }

    [Fact]
    public async Task Without_a_resolver_part_the_commit_drops_anchored_actions_instead_of_guessing()
    {
        (ServiceProvider sp, ExecutionLeaseService lease, Guid project, Guid exec) = await SetupAsync();
        RunTimelineService svc = Service(sp, lease, new TimelineFold(new TimelinePrimitives(), new NoTimelineAnchors()), new NoPart());
        await SeedAsync(svc, project, exec);

        TimelineCommitResult r = await svc.CommitAsync(
            new TimelineCommitRequest(
                exec, ShadowTimelineTests.Author.Step, null, null, null, null, null, TimelineBatchMode.Replace, 0, [Act(TimelineActionKind.KeepSpans, "s1", "s2")]),
            default);

        r.Dropped.Should().ContainSingle().Which.Reason.Should().Be(TimelineDropReason.AnchorCutAway);
    }

    [Fact]
    public async Task The_footage_part_answers_nothing_for_a_run_with_no_analysis_artifact()
    {
        (ServiceProvider sp, _, Guid project, Guid exec) = await SetupAsync();
        FootageAnchorsPart part = new(sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<FootageAnchorsPart>.Instance);

        (await part.TryResolveAsync(exec, project, default)).Should().BeNull();
        (await new TimelineAnchorsResolver([part]).ForExecutionAsync(exec, project, default)).Should().BeOfType<NoTimelineAnchors>();
    }

    [Fact]
    public async Task The_footage_part_answers_nothing_for_a_quarantined_run_even_with_an_artifact()
    {
        (ServiceProvider sp, _, Guid project, Guid exec) = await SetupAsync();
        await AddAnalysisAsync(sp, exec);
        using (IServiceScope s = sp.CreateScope())
        {
            WorkflowEngineDbContext db = s.ServiceProvider.GetRequiredService<WorkflowEngineDbContext>();
            (await db.WorkflowExecutions.FindAsync(exec))!.FirstStartedAt = DateTime.UtcNow.AddHours(-2);
            (await db.Projects.FindAsync(project))!.ContentQuarantinedAt = DateTime.UtcNow;
            await db.SaveChangesAsync();
        }

        ArtifactPart part = new(sp.GetRequiredService<IServiceScopeFactory>());
        (await part.TryResolveAsync(exec, project, default)).Should().BeNull();
        part.Reads.Should().Be(0);
    }

    [Fact]
    public async Task The_footage_part_skips_a_superseded_artifact()
    {
        (ServiceProvider sp, _, Guid project, Guid exec) = await SetupAsync();
        await AddAnalysisAsync(sp, exec);
        using (IServiceScope s = sp.CreateScope())
        {
            WorkflowEngineDbContext db = s.ServiceProvider.GetRequiredService<WorkflowEngineDbContext>();
            foreach (WorkflowStepResult r in db.WorkflowStepResults) r.SupersededAt = DateTime.UtcNow;
            await db.SaveChangesAsync();
        }

        ArtifactPart part = new(sp.GetRequiredService<IServiceScopeFactory>());
        (await part.TryResolveAsync(exec, project, default)).Should().BeNull();
        part.Reads.Should().Be(0);
    }

    private sealed class ArtifactPart(IServiceScopeFactory scopes) : FootageAnchorsPart(scopes, NullLogger<FootageAnchorsPart>.Instance)
    {
        public int Reads { get; private set; }

        protected override Task<VideoAnalysisArtifact?> ReadArtifactAsync(IServiceProvider services, Guid projectId, string storageKey, CancellationToken ct)
        {
            Reads++;
            return Task.FromResult<VideoAnalysisArtifact?>(ShadowTimelineTests.EditMyVideoArtifact());
        }
    }

    private static async Task AddAnalysisAsync(ServiceProvider sp, Guid exec)
    {
        using IServiceScope s = sp.CreateScope();
        WorkflowEngineDbContext db = s.ServiceProvider.GetRequiredService<WorkflowEngineDbContext>();
        Guid step = Guid.NewGuid();
        db.WorkflowSteps.Add(new WorkflowStep { Id = step, StepType = StepType.VideoAnalyze });
        db.WorkflowStepResults.Add(new WorkflowStepResult
        {
            Id = Guid.NewGuid(),
            WorkflowExecutionId = exec,
            WorkflowStepId = step,
            Status = StepStatus.Completed,
            ArtifactStorageKey = "projects/p/analysis.json",
            ExecutedAt = DateTime.UtcNow
        });
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task The_footage_part_hands_the_compiles_kept_resolved_spans_to_the_anchors_it_serves()
    {
        (ServiceProvider sp, _, Guid project, Guid exec) = await SetupAsync();
        await AddAnalysisAsync(sp, exec);
        using (IServiceScope s = sp.CreateScope())
        {
            WorkflowEngineDbContext db = s.ServiceProvider.GetRequiredService<WorkflowEngineDbContext>();
            Guid step = Guid.NewGuid();
            db.WorkflowSteps.Add(new WorkflowStep { Id = step, StepType = StepType.VideoCompile });
            System.Text.Json.Nodes.JsonObject output = [];
            RunTimelineResolvedSpans.Write(output, [new AnchorResolvedSpan("rs0", AnchorResolvedSpanKinds.Footage, 0, 2, 7, 0, 1, ["s1"])]);
            db.WorkflowStepResults.Add(new WorkflowStepResult
            {
                Id = Guid.NewGuid(),
                WorkflowExecutionId = exec,
                WorkflowStepId = step,
                Status = StepStatus.Completed,
                OutputJson = output.ToJsonString(),
                ExecutedAt = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
        }

        ArtifactPart part = new(sp.GetRequiredService<IServiceScopeFactory>());
        ITimelineAnchors? anchors = await part.TryResolveAsync(exec, project, default);

        anchors!.Resolve("rs0").Should().Be(new AnchorSpan(AnchorDomain.Source, 2, 7));
        anchors.ResolvedSpans.Should().ContainSingle().Which.Id.Should().Be("rs0");
    }

    [Fact]
    public async Task The_footage_part_serves_the_artifact_anchors_and_reads_a_large_artifact_once()
    {
        (ServiceProvider sp, _, Guid project, Guid exec) = await SetupAsync();
        await AddAnalysisAsync(sp, exec);
        ArtifactPart part = new(sp.GetRequiredService<IServiceScopeFactory>());

        ITimelineAnchors? first = await part.TryResolveAsync(exec, project, default);
        ITimelineAnchors? second = await part.TryResolveAsync(exec, project, default);

        first.Should().BeOfType<FootageAnchors>();
        first!.Resolve("s1").Should().NotBeNull();
        second.Should().BeSameAs(first);
        part.Reads.Should().Be(1);
    }

    [Fact]
    public async Task A_flagged_file_with_no_stored_hold_date_still_holds_the_footage_part()
    {
        (ServiceProvider sp, _, Guid project, Guid exec) = await SetupAsync();
        await AddAnalysisAsync(sp, exec);
        using (IServiceScope s = sp.CreateScope())
        {
            WorkflowEngineDbContext db = s.ServiceProvider.GetRequiredService<WorkflowEngineDbContext>();
            db.ProjectFiles.Add(new ProjectFile { Id = Guid.NewGuid(), ProjectId = project, CsamStatus = CsamScanStatus.Quarantined });
            await db.SaveChangesAsync();
        }

        ArtifactPart part = new(sp.GetRequiredService<IServiceScopeFactory>());
        (await part.TryResolveAsync(exec, project, default)).Should().BeNull();
        (await new TimelineAnchorsResolver([part]).ForExecutionAsync(exec, project, default)).Should().BeOfType<NoTimelineAnchors>();
        part.Reads.Should().Be(0);
    }
}
