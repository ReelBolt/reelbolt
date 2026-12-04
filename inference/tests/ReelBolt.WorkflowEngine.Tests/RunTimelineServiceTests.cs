using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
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

public sealed class RunTimelineServiceTests
{
    private static readonly DateTime Marker = new(2026, 10, 1, 12, 0, 0, DateTimeKind.Utc);

    /// <summary>
    /// Adds one empty audio track per action, named by the action's content key (salted per batch like a real fold). An
    /// action with the word <c>file</c> also gets a clip on that project file; text "bad" breaks the schema version.
    /// Records how many batches each call was handed, and runs an optional hook before answering.
    /// </summary>
    internal sealed class TrackPerActionFold : ITimelineFold
    {
        public List<int> BatchCounts { get; } = [];
        public Action? OnFold { get; set; }
        public HashSet<int> UnsupportedRevisions { get; } = [];

        public bool Supports(int compilerRevision) => !UnsupportedRevisions.Contains(compilerRevision);

        public TimelineFoldResult Fold(EditTimeline baseDocument, IReadOnlyList<TimelineBatch> batches)
        {
            BatchCounts.Add(batches.Count);
            OnFold?.Invoke();
            EditTimeline doc = baseDocument;
            List<string> applied = [];
            List<TimelineActionDrop> dropped = [];
            foreach (TimelineBatch b in batches)
            {
                IReadOnlyList<string> keys = TimelineItemKeys.KeysFor(b.Actions, TimelineItemKeys.SaltFor(b));
                for (int i = 0; i < b.Actions.Count; i++)
                {
                    if (b.Actions[i].Text == "drop")
                    {
                        dropped.Add(new TimelineActionDrop(keys[i], TimelineDropReason.TargetGone));
                        continue;
                    }

                    List<Item> items = [];
                    if (b.Actions[i].Words.TryGetValue("file", out string? file))
                    {
                        items.Add(new MediaClip(Guid.NewGuid(), "Clip", 0, 100, new AssetRef(AssetRefKind.ProjectFile, Guid.Parse(file))));
                    }

                    Track t = new(Guid.NewGuid(), TrackKind.Video, keys[i], null, 1, false, true, false, false, null, items);
                    doc = doc with { Tracks = doc.Tracks.Append(t).ToList() };
                    applied.Add(keys[i]);
                    if (b.Actions[i].Text == "bad")
                    {
                        doc = doc with { SchemaVersion = 99 };
                    }
                }
            }

            return new TimelineFoldResult(doc, applied, dropped);
        }
    }

    internal sealed class Env
    {
        public ServiceProvider Services { get; init; } = null!;
        public RunTimelineService Svc { get; init; } = null!;
        public TrackPerActionFold Fold { get; init; } = null!;
        public ExecutionLeaseService Lease { get; init; } = null!;
        public Guid Exec { get; init; }
        public Guid Project { get; init; }
        public string SeedJson { get; init; } = "";

        public async Task<T> WithDb<T>(Func<WorkflowEngineDbContext, Task<T>> f)
        {
            using IServiceScope s = Services.CreateScope();
            return await f(s.ServiceProvider.GetRequiredService<WorkflowEngineDbContext>());
        }

        public RunTimelineService Other() => new(Services.GetRequiredService<IServiceScopeFactory>(), Fold, Lease);
    }

    internal static async Task<Env> SetupAsync(
        DateTime? firstStarted = null, DateTime? quarantine = null, DateTime? csamHold = null, bool withLease = true, bool ownLease = true)
    {
        string name = Guid.NewGuid().ToString();
        ServiceCollection sc = new();
        sc.AddDbContext<WorkflowEngineDbContext>(o => o.UseInMemoryDatabase(name));
        ServiceProvider sp = sc.BuildServiceProvider();
        ExecutionLeaseService lease = new(sp.GetRequiredService<IServiceScopeFactory>(), new ConfigurationBuilder().Build(), NullLogger<ExecutionLeaseService>.Instance);
        Guid project = Guid.NewGuid();
        Guid exec = Guid.NewGuid();
        using (IServiceScope s = sp.CreateScope())
        {
            WorkflowEngineDbContext db = s.ServiceProvider.GetRequiredService<WorkflowEngineDbContext>();
            db.Projects.Add(new Project { Id = project, ContentQuarantinedAt = quarantine, CsamOutputHoldAt = csamHold });
            db.WorkflowExecutions.Add(new WorkflowExecution
            {
                Id = exec,
                ProjectId = project,
                FirstStartedAt = firstStarted,
                LeaseOwner = ownLease ? lease.InstanceId : "someone-else"
            });
            await db.SaveChangesAsync();
        }

        TrackPerActionFold fold = new();
        RunTimelineService svc = new(sp.GetRequiredService<IServiceScopeFactory>(), fold, withLease ? lease : null);
        EditTimeline seed = new(Guid.NewGuid(), project, "run",
            new EditTimelineSettings(1920, 1080, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0), [], []);
        string seedJson = RunTimelineService.WriteDoc(seed);
        using (IServiceScope s = sp.CreateScope())
        {
            WorkflowEngineDbContext db = s.ServiceProvider.GetRequiredService<WorkflowEngineDbContext>();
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

        return new Env { Services = sp, Svc = svc, Fold = fold, Lease = lease, Exec = exec, Project = project, SeedJson = seedJson };
    }

    internal static TimelineAction Act(Guid step, string anchor, TimelineLane lane = TimelineLane.Notes, string text = "", string? file = null) =>
        new(TimelineActionKind.AddNote, lane, [anchor],
            file is null ? new Dictionary<string, string>() : new Dictionary<string, string> { ["file"] = file },
            text, "why", "Agent", step);

    /// <summary>The actions are authored by the request's own step, as the store requires.</summary>
    internal static TimelineCommitRequest Req(Env e, Guid stepResult, long baseRev, params TimelineAction[] actions) =>
        new(e.Exec, stepResult, null, null, null, null, null, TimelineBatchMode.Replace, baseRev,
            actions.Select(a => a with { AuthorStep = stepResult }).ToArray());

    /// <summary>The same request written by a workflow step (the actions are authored by it).</summary>
    private static TimelineCommitRequest W(TimelineCommitRequest r, Guid workflowStep) =>
        r with { WorkflowStepId = workflowStep, Actions = r.Actions.Select(a => a with { AuthorStep = workflowStep }).ToArray() };

    [Fact]
    public async Task Commit_advances_revision_and_stores_batch_and_snapshot()
    {
        Env e = await SetupAsync();
        TimelineCommitResult r = await e.Svc.CommitAsync(Req(e, Guid.NewGuid(), 0, Act(Guid.NewGuid(), "e1")), default);
        r.Ok.Should().BeTrue();
        r.Revision.Should().Be(1);
        (await e.Svc.GetHeadAsync(e.Exec, default))!.Revision.Should().Be(1);
        (await e.Svc.GetSnapshotAsync(e.Exec, 1, default)).Should().NotBeNull();
        (await e.Svc.ListBatchesAsync(e.Exec, false, default)).Should().ContainSingle();
        (await e.WithDb(db => Task.FromResult(db.RunTimelineSnapshots.Count(s => s.ExecutionId == e.Exec)))).Should().Be(2);
    }

    [Fact]
    public async Task A_commit_folds_only_the_new_batch_onto_the_head()
    {
        Env e = await SetupAsync();
        await e.Svc.CommitAsync(Req(e, Guid.NewGuid(), 0, Act(Guid.NewGuid(), "e1")), default);
        await e.Svc.CommitAsync(Req(e, Guid.NewGuid(), 1, Act(Guid.NewGuid(), "e2")), default);
        await e.Svc.CommitAsync(Req(e, Guid.NewGuid(), 2, Act(Guid.NewGuid(), "e3")), default);
        e.Fold.BatchCounts.Should().OnlyContain(c => c == 1);
        RunTimelineService.ReadDoc((await e.Svc.GetHeadAsync(e.Exec, default))!.DocumentJson).Tracks.Should().HaveCount(3);
    }

    [Fact]
    public async Task Stale_base_is_a_typed_refusal_and_writes_nothing()
    {
        Env e = await SetupAsync();
        (await e.Svc.CommitAsync(Req(e, Guid.NewGuid(), 0, Act(Guid.NewGuid(), "e1")), default)).Ok.Should().BeTrue();
        TimelineCommitResult r = await e.Svc.CommitAsync(Req(e, Guid.NewGuid(), 0, Act(Guid.NewGuid(), "e2")), default);
        r.Refusal.Should().Be(TimelineRefusalReason.StaleBase);
        r.Revision.Should().Be(1);
        (await e.Svc.ListBatchesAsync(e.Exec, true, default)).Should().ContainSingle();
    }

    [Fact]
    public async Task A_commit_that_loses_a_race_is_a_typed_stale_base_not_a_db_exception()
    {
        Env e = await SetupAsync();
        RunTimelineService rival = e.Other();
        bool fired = false;
        e.Fold.OnFold = () =>
        {
            if (fired)
            {
                return;
            }

            fired = true;
            rival.CommitAsync(Req(e, Guid.NewGuid(), 0, Act(Guid.NewGuid(), "rival")), default).GetAwaiter().GetResult().Ok.Should().BeTrue();
        };
        TimelineCommitResult r = await e.Svc.CommitAsync(Req(e, Guid.NewGuid(), 0, Act(Guid.NewGuid(), "e1")), default);
        r.Ok.Should().BeFalse();
        r.Refusal.Should().Be(TimelineRefusalReason.StaleBase);
        r.Revision.Should().Be(1);
        (await e.Svc.GetHeadAsync(e.Exec, default))!.Revision.Should().Be(1);
    }

    [Fact]
    public async Task Lane_outside_the_declared_writes_is_refused()
    {
        Env e = await SetupAsync();
        TimelineCommitRequest req = Req(e, Guid.NewGuid(), 0, Act(Guid.NewGuid(), "e1", TimelineLane.Grade)) with
        {
            WritableLanes = new HashSet<TimelineLane> { TimelineLane.Notes }
        };
        (await e.Svc.CommitAsync(req, default)).Refusal.Should().Be(TimelineRefusalReason.LaneNotWritable);
    }

    [Fact]
    public async Task Validator_refusal_is_typed_and_leaves_the_head_alone()
    {
        Env e = await SetupAsync();
        TimelineCommitResult r = await e.Svc.CommitAsync(Req(e, Guid.NewGuid(), 0, Act(Guid.NewGuid(), "e1", text: "bad")), default);
        r.Refusal.Should().Be(TimelineRefusalReason.ValidatorRefused);
        r.Violations.Should().NotBeNullOrEmpty();
        (await e.Svc.GetHeadAsync(e.Exec, default))!.Revision.Should().Be(0);
        (await e.Svc.ListBatchesAsync(e.Exec, true, default)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_document_with_clips_validates_against_the_real_ownership_maps()
    {
        Env e = await SetupAsync();
        Guid own = Guid.NewGuid();
        Guid foreign = Guid.NewGuid();
        await e.WithDb(async db =>
        {
            db.ProjectFiles.Add(new ProjectFile { Id = own, ProjectId = e.Project });
            db.ProjectFiles.Add(new ProjectFile { Id = foreign, ProjectId = Guid.NewGuid() });
            await db.SaveChangesAsync();
            return 0;
        });
        TimelineCommitResult ok = await e.Svc.CommitAsync(Req(e, Guid.NewGuid(), 0, Act(Guid.NewGuid(), "e1", file: own.ToString())), default);
        ok.Ok.Should().BeTrue(string.Join("; ", ok.Violations ?? []));
        TimelineCommitResult bad = await e.Svc.CommitAsync(Req(e, Guid.NewGuid(), 1, Act(Guid.NewGuid(), "e2", file: foreign.ToString())), default);
        bad.Refusal.Should().Be(TimelineRefusalReason.ValidatorRefused);
    }

    [Fact]
    public async Task Supersede_drops_the_batch_from_the_fold_and_never_reuses_a_revision()
    {
        Env e = await SetupAsync();
        Guid stepA = Guid.NewGuid();
        Guid stepB = Guid.NewGuid();
        await e.Svc.CommitAsync(Req(e, stepA, 0, Act(Guid.NewGuid(), "e1")), default);
        await e.Svc.CommitAsync(Req(e, stepB, 1, Act(Guid.NewGuid(), "e2")), default);
        TimelineSupersedeResult r = await e.Svc.SupersedeAsync(e.Exec, stepA, default);
        r.Outcome.Should().Be(TimelineSupersedeOutcome.Superseded);
        r.Count.Should().Be(1);
        RunTimelineHead head = (await e.Svc.GetHeadAsync(e.Exec, default))!;
        head.Revision.Should().Be(3);
        RunTimelineService.ReadDoc(head.DocumentJson).Tracks.Should().HaveCount(1);
        (await e.Svc.ListBatchesAsync(e.Exec, false, default)).Should().ContainSingle(b => b.StepResultId == stepB);
        (await e.Svc.ListBatchesAsync(e.Exec, true, default)).Should().HaveCount(2);
    }

    [Fact]
    public async Task Nothing_to_supersede_is_told_apart_from_a_refused_supersede()
    {
        Env e = await SetupAsync();
        Guid step = Guid.NewGuid();
        await e.Svc.CommitAsync(Req(e, step, 0, Act(Guid.NewGuid(), "e1")), default);
        (await e.Svc.SupersedeAsync(e.Exec, Guid.NewGuid(), default)).Outcome.Should().Be(TimelineSupersedeOutcome.NothingToSupersede);
        await e.Svc.CommitAsync(Req(e, Guid.NewGuid(), 1, Act(Guid.NewGuid(), "e2")), default);
        e.Fold.UnsupportedRevisions.Add(TimelineCompilerRevision.Current);
        TimelineSupersedeResult refused = await e.Svc.SupersedeAsync(e.Exec, step, default);
        refused.Outcome.Should().Be(TimelineSupersedeOutcome.Refused);
        refused.Refusal.Should().Be(TimelineRefusalReason.CompilerRevisionUnavailable);
    }

    [Fact]
    public async Task A_supersede_that_would_leave_an_invalid_document_is_refused()
    {
        Env e = await SetupAsync();
        Guid good = Guid.NewGuid();
        // The remaining batch carries the bad schema version only once the superseded one is gone: seed it directly.
        await e.Svc.CommitAsync(Req(e, good, 0, Act(Guid.NewGuid(), "e1")), default);
        await e.WithDb(async db =>
        {
            RunTimelineBatchRow row = db.RunTimelineBatches.Single(b => b.ExecutionId == e.Exec);
            row.ActionsJson = JsonSerializer.Serialize(new[] { Act(Guid.NewGuid(), "e1", text: "bad") }, RunTimelineService.ActionJson);
            await db.SaveChangesAsync();
            return 0;
        });
        await e.Svc.CommitAsync(Req(e, Guid.NewGuid(), 1, Act(Guid.NewGuid(), "e2")) with { Mode = TimelineBatchMode.Amend }, default);
        Guid later = (await e.Svc.ListBatchesAsync(e.Exec, false, default)).Last().StepResultId;
        TimelineSupersedeResult r = await e.Svc.SupersedeAsync(e.Exec, later, default);
        r.Outcome.Should().Be(TimelineSupersedeOutcome.Refused);
        r.Refusal.Should().Be(TimelineRefusalReason.ValidatorRefused);
    }

    [Fact]
    public async Task Supersede_finds_batches_keyed_to_a_retried_container()
    {
        Env e = await SetupAsync();
        Guid container = Guid.NewGuid();
        TimelineCommitRequest r = Req(e, Guid.NewGuid(), 0, Act(Guid.NewGuid(), "e1")) with { ContainerStepResultId = container, TurnIndex = 0 };
        (await e.Svc.CommitAsync(r, default)).Ok.Should().BeTrue();
        TimelineSupersedeResult s = await e.Svc.SupersedeAsync(e.Exec, container, default);
        s.Outcome.Should().Be(TimelineSupersedeOutcome.Superseded);
        (await e.Svc.ListBatchesAsync(e.Exec, false, default)).Should().BeEmpty();
    }

    [Fact]
    public async Task Replace_matches_the_workflow_step_and_slot_across_new_step_result_rows()
    {
        Env e = await SetupAsync();
        Guid workflowStep = Guid.NewGuid();
        TimelineCommitRequest first = W(Req(e, Guid.NewGuid(), 0, Act(Guid.NewGuid(), "e1")), workflowStep) with { LoopSlot = 1 };
        TimelineCommitRequest retry = W(Req(e, Guid.NewGuid(), 1, Act(Guid.NewGuid(), "e2")), workflowStep) with { LoopSlot = 1 };
        TimelineCommitRequest otherSlot = W(Req(e, Guid.NewGuid(), 2, Act(Guid.NewGuid(), "e3")), workflowStep) with { LoopSlot = 2 };
        await e.Svc.CommitAsync(first, default);
        await e.Svc.CommitAsync(retry, default);
        (await e.Svc.ListBatchesAsync(e.Exec, false, default)).Should().ContainSingle();
        await e.Svc.CommitAsync(otherSlot, default);
        (await e.Svc.ListBatchesAsync(e.Exec, false, default)).Should().HaveCount(2);
        RunTimelineService.ReadDoc((await e.Svc.GetHeadAsync(e.Exec, default))!.DocumentJson).Tracks.Should().HaveCount(2);
    }

    [Fact]
    public async Task Amend_keeps_earlier_batches_and_item_ids_do_not_collide_across_turns()
    {
        Env e = await SetupAsync();
        Guid step = Guid.NewGuid();
        Guid author = Guid.NewGuid();
        await e.Svc.CommitAsync(Req(e, step, 0, Act(author, "e1")) with { Mode = TimelineBatchMode.Amend, TurnIndex = 0 }, default);
        await e.Svc.CommitAsync(Req(e, step, 1, Act(author, "e1")) with { Mode = TimelineBatchMode.Amend, TurnIndex = 1 }, default);
        (await e.Svc.ListBatchesAsync(e.Exec, false, default)).Should().HaveCount(2);
        RunTimelineService.ReadDoc((await e.Svc.GetHeadAsync(e.Exec, default))!.DocumentJson).Tracks.Select(t => t.Name).Distinct().Should().HaveCount(2);
    }

    [Fact]
    public async Task Unknown_run_empty_batch_cap_and_text_length_are_typed()
    {
        Env e = await SetupAsync();
        (await e.Svc.CommitAsync(Req(e, Guid.NewGuid(), 0, Act(Guid.NewGuid(), "e1")) with { ExecutionId = Guid.NewGuid() }, default))
            .Refusal.Should().Be(TimelineRefusalReason.UnknownRun);
        (await e.Svc.CommitAsync(Req(e, Guid.NewGuid(), 0), default)).Refusal.Should().Be(TimelineRefusalReason.EmptyBatch);
        TimelineAction[] many = Enumerable.Range(0, TimelineCommitRequest.MaxActionsPerBatch + 1).Select(i => Act(Guid.NewGuid(), $"e{i}")).ToArray();
        (await e.Svc.CommitAsync(Req(e, Guid.NewGuid(), 0, many), default)).Refusal.Should().Be(TimelineRefusalReason.TooManyActions);
        string longText = new('x', TimelineAction.MaxTextLength + 1);
        (await e.Svc.CommitAsync(Req(e, Guid.NewGuid(), 0, Act(Guid.NewGuid(), "e1", text: longText)), default))
            .Refusal.Should().Be(TimelineRefusalReason.ActionTooLong);
    }

    [Fact]
    public async Task A_preview_refuses_a_document_the_commit_would_refuse_as_full()
    {
        Env e = await SetupAsync();
        await e.WithDb(async db =>
        {
            RunTimelineRow row = db.RunTimelines.Single(r => r.ExecutionId == e.Exec);
            EditTimeline big = RunTimelineService.ReadDoc(row.DocumentJson) with { Name = new string('n', TimelineCommitRequest.MaxDocumentChars - 400) };
            row.DocumentJson = RunTimelineService.WriteDoc(big);
            await db.SaveChangesAsync();
            return 0;
        });
        TimelineCommitRequest request = Req(e, Guid.NewGuid(), 0, Enumerable.Range(0, 20).Select(i => Act(Guid.NewGuid(), $"e{i}")).ToArray());

        TimelineCommitResult preview = await e.Svc.PreviewAsync(request, default);
        TimelineCommitResult commit = await e.Svc.CommitAsync(request, default);

        commit.Refusal.Should().Be(TimelineRefusalReason.RunTimelineFull);
        preview.Ok.Should().BeFalse();
        preview.Refusal.Should().Be(commit.Refusal);
    }

    [Fact]
    public async Task Snapshot_growth_is_bounded_per_run()
    {
        Env e = await SetupAsync();
        await e.WithDb(async db =>
        {
            db.RunTimelines.Single(r => r.ExecutionId == e.Exec).Revision = TimelineCommitRequest.MaxRevisionsPerRun;
            await db.SaveChangesAsync();
            return 0;
        });
        (await e.Svc.CommitAsync(Req(e, Guid.NewGuid(), TimelineCommitRequest.MaxRevisionsPerRun, Act(Guid.NewGuid(), "e1")), default))
            .Refusal.Should().Be(TimelineRefusalReason.RunTimelineFull);
    }

    [Fact]
    public async Task Unparseable_stored_json_is_a_typed_refusal()
    {
        Env e = await SetupAsync();
        await e.WithDb(async db =>
        {
            db.RunTimelines.Single(r => r.ExecutionId == e.Exec).DocumentJson = "{not json";
            await db.SaveChangesAsync();
            return 0;
        });
        (await e.Svc.CommitAsync(Req(e, Guid.NewGuid(), 0, Act(Guid.NewGuid(), "e1")), default))
            .Refusal.Should().Be(TimelineRefusalReason.StoredDataUnreadable);
    }

    [Fact]
    public async Task Ensure_is_idempotent_and_answers_null_for_an_unknown_run()
    {
        Env e = await SetupAsync();
        (await e.Svc.EnsureAsync(e.Exec, "{}", default))!.Revision.Should().Be(0);
        (await e.Svc.EnsureAsync(Guid.NewGuid(), "{}", default)).Should().BeNull();
    }

    [Fact]
    public async Task Ensure_refuses_a_held_run_a_foreign_lease_and_an_oversized_seed()
    {
        Env fresh = await SetupAsync();
        await fresh.WithDb(async db =>
        {
            db.RunTimelines.RemoveRange(db.RunTimelines);
            db.RunTimelineSnapshots.RemoveRange(db.RunTimelineSnapshots);
            await db.SaveChangesAsync();
            return 0;
        });
        (await fresh.Svc.EnsureAsync(fresh.Exec, new string('x', TimelineCommitRequest.MaxDocumentChars + 1), default)).Should().BeNull();
        Env held = await SetupAsync(firstStarted: Marker.AddDays(-1), quarantine: Marker);
        await held.WithDb(async db => { db.RunTimelines.RemoveRange(db.RunTimelines); db.RunTimelineSnapshots.RemoveRange(db.RunTimelineSnapshots); await db.SaveChangesAsync(); return 0; });
        (await held.Svc.EnsureAsync(held.Exec, "{}", default)).Should().BeNull();
        Env foreign = await SetupAsync(ownLease: false);
        await foreign.WithDb(async db => { db.RunTimelines.RemoveRange(db.RunTimelines); db.RunTimelineSnapshots.RemoveRange(db.RunTimelineSnapshots); await db.SaveChangesAsync(); return 0; });
        (await foreign.Svc.EnsureAsync(foreign.Exec, "{}", default)).Should().BeNull();
        (await fresh.Svc.EnsureAsync(fresh.Exec, fresh.SeedJson, default)).Should().NotBeNull();
    }

    [Fact]
    public async Task A_json_null_document_a_null_text_and_oversized_ids_or_words_are_typed_refusals()
    {
        Env e = await SetupAsync();
        TimelineAction nullText = Act(Guid.NewGuid(), "e1") with { Text = null! };
        (await e.Svc.CommitAsync(Req(e, Guid.NewGuid(), 0, nullText), default)).Refusal.Should().Be(TimelineRefusalReason.InvalidAction);
        TimelineAction manyIds = Act(Guid.NewGuid(), "e1") with { Ids = Enumerable.Range(0, TimelineCommitRequest.MaxIdsPerAction + 1).Select(i => $"e{i}").ToList() };
        (await e.Svc.CommitAsync(Req(e, Guid.NewGuid(), 0, manyIds), default)).Refusal.Should().Be(TimelineRefusalReason.ActionTooLong);
        TimelineAction longWord = Act(Guid.NewGuid(), "e1") with { Words = new Dictionary<string, string> { ["k"] = new('w', TimelineCommitRequest.MaxTokenLength + 1) } };
        (await e.Svc.CommitAsync(Req(e, Guid.NewGuid(), 0, longWord), default)).Refusal.Should().Be(TimelineRefusalReason.ActionTooLong);
        await e.WithDb(async db =>
        {
            db.RunTimelines.Single(r => r.ExecutionId == e.Exec).DocumentJson = "null";
            await db.SaveChangesAsync();
            return 0;
        });
        (await e.Svc.CommitAsync(Req(e, Guid.NewGuid(), 0, Act(Guid.NewGuid(), "e1")), default)).Refusal.Should().Be(TimelineRefusalReason.StoredDataUnreadable);
    }

    [Fact]
    public async Task Bad_stored_actions_are_reported_on_read_not_thrown()
    {
        Env e = await SetupAsync();
        await e.Svc.CommitAsync(Req(e, Guid.NewGuid(), 0, Act(Guid.NewGuid(), "e1")), default);
        await e.WithDb(async db =>
        {
            db.RunTimelineBatches.Single().ActionsJson = "[null]";
            await db.SaveChangesAsync();
            return 0;
        });
        (await e.Svc.ListBatchesAsync(e.Exec, true, default)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_run_that_predates_the_quarantine_marker_is_not_served_or_written()
    {
        Env e = await SetupAsync(firstStarted: Marker.AddDays(-1), quarantine: Marker);
        (await e.Svc.GetHeadAsync(e.Exec, default)).Should().BeNull();
        (await e.Svc.ListBatchesAsync(e.Exec, true, default)).Should().BeEmpty();
        (await e.Svc.GetSnapshotAsync(e.Exec, 0, default)).Should().BeNull();
        (await e.Svc.CommitAsync(Req(e, Guid.NewGuid(), 0, Act(Guid.NewGuid(), "e1")), default)).Refusal.Should().Be(TimelineRefusalReason.Quarantined);
    }

    [Fact]
    public async Task A_run_that_predates_the_csam_output_hold_is_not_served_or_written()
    {
        Env e = await SetupAsync(firstStarted: Marker.AddDays(-1), csamHold: Marker);
        (await e.Svc.GetHeadAsync(e.Exec, default)).Should().BeNull();
        (await e.Svc.CommitAsync(Req(e, Guid.NewGuid(), 0, Act(Guid.NewGuid(), "e1")), default)).Refusal.Should().Be(TimelineRefusalReason.Quarantined);
    }

    [Fact]
    public async Task A_run_started_after_the_marker_is_served()
    {
        Env e = await SetupAsync(firstStarted: Marker.AddDays(1), quarantine: Marker, csamHold: Marker);
        (await e.Svc.GetHeadAsync(e.Exec, default)).Should().NotBeNull();
    }

    [Fact]
    public async Task Without_a_lease_service_or_without_owning_the_lease_a_commit_is_refused()
    {
        Env noService = await SetupAsync(withLease: false);
        (await noService.Svc.CommitAsync(Req(noService, Guid.NewGuid(), 0, Act(Guid.NewGuid(), "e1")), default))
            .Refusal.Should().Be(TimelineRefusalReason.LeaseLost);
        Env notOwner = await SetupAsync(ownLease: false);
        (await notOwner.Svc.CommitAsync(Req(notOwner, Guid.NewGuid(), 0, Act(Guid.NewGuid(), "e1")), default))
            .Refusal.Should().Be(TimelineRefusalReason.LeaseLost);
        Env handedOver = await SetupAsync();
        Guid step = Guid.NewGuid();
        (await handedOver.Svc.CommitAsync(Req(handedOver, step, 0, Act(step, "e1")), default)).Ok.Should().BeTrue();
        await handedOver.WithDb(async db =>
        {
            db.WorkflowExecutions.Single().LeaseOwner = "handed-over";
            await db.SaveChangesAsync();
            return 0;
        });
        (await handedOver.Svc.SupersedeAsync(handedOver.Exec, step, default)).Refusal.Should().Be(TimelineRefusalReason.LeaseLost);
    }

    [Fact]
    public void Item_keys_do_not_depend_on_position_in_the_batch()
    {
        Guid step = Guid.NewGuid();
        TimelineAction a = Act(step, "e1");
        TimelineAction b = Act(step, "e2");
        string keyOfB = TimelineItemKeys.KeysFor([a, b])[1];
        TimelineItemKeys.KeysFor([b])[0].Should().Be(keyOfB);
        TimelineItemKeys.KeysFor([a, a]).Distinct().Should().HaveCount(2);
        TimelineItemKeys.KeysFor([a], "a2")[0].Should().NotBe(TimelineItemKeys.KeysFor([a])[0]);
    }

    [Fact]
    public void Actions_carry_ids_and_words_only_no_numeric_property()
    {
        foreach (PropertyInfo p in typeof(TimelineAction).GetProperties())
        {
            Type t = p.PropertyType;
            bool ok = t == typeof(string) || t == typeof(Guid) || t.IsEnum
                || t == typeof(IReadOnlyList<string>) || t == typeof(IReadOnlyDictionary<string, string>);
            ok.Should().BeTrue($"{p.Name} must be an id, a word or text, never a number");
        }
    }

    [Fact]
    public void Action_json_round_trips_enums_by_name()
    {
        string json = JsonSerializer.Serialize(Act(Guid.NewGuid(), "e1"), RunTimelineService.ActionJson);
        json.Should().Contain("AddNote").And.Contain("Notes");
    }

    [Fact]
    public void Drop_reasons_serialise_snake_case_and_every_member_round_trips()
    {
        foreach (TimelineDropReason r in Enum.GetValues<TimelineDropReason>())
        {
            string json = JsonSerializer.Serialize(new TimelineActionDrop("k", r), RunTimelineService.ActionJson);
            json.Should().Contain($"\"{TimelineDropReasons.Word(r)}\"");
            JsonSerializer.Deserialize<TimelineActionDrop>(json, RunTimelineService.ActionJson)!.Reason.Should().Be(r);
        }

        TimelineDropReasons.Word(TimelineDropReason.AnchorCutAway).Should().Be("anchor_cut_away");
        Action unknown = () => JsonSerializer.Deserialize<TimelineActionDrop>("{\"id\":\"k\",\"reason\":\"from_the_future\"}", RunTimelineService.ActionJson);
        unknown.Should().Throw<Exception>();
        Action undefined = () => TimelineDropReasons.Word((TimelineDropReason)999);
        undefined.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void The_promo_action_kinds_are_appended_with_their_lanes()
    {
        TimelineActionKinds.DefaultLane(TimelineActionKind.WriteScene).Should().Be(TimelineLane.Script);
        TimelineActionKinds.DefaultLane(TimelineActionKind.ReorderScenes).Should().Be(TimelineLane.Script);
        TimelineActionKinds.DefaultLane(TimelineActionKind.RemoveScene).Should().Be(TimelineLane.Script);
        TimelineActionKinds.DefaultLane(TimelineActionKind.DirectScene).Should().Be(TimelineLane.Direction);
        ((int)TimelineActionKind.SnapCutsToBeat).Should().Be(20);
        ((int)TimelineActionKind.WriteScene).Should().Be(21);
    }

    [Fact]
    public async Task The_engine_provider_resolves_the_store_and_the_real_fold_replaces_the_refusing_default()
    {
        using CompositionRootHarness root = CompositionRootHarness.Build(
            "workflow-engine", (services, configuration) => services.AddWorkflowEngineServices(configuration));
        root.Services.GetRequiredService<IRunTimelineStore>().Should().NotBeNull();
        root.Services.GetRequiredService<IRunTimelineWriter>().Should().NotBeNull();
        ITimelineFold fold = root.Services.GetRequiredService<ITimelineFold>();
        // S04 replaces the refusing default with the real fold.
        fold.Should().BeOfType<ReelBolt.WorkflowEngine.Services.Video.Timeline.TimelineFold>();

        Env e = await SetupAsync();
        RunTimelineService svc = new(e.Services.GetRequiredService<IServiceScopeFactory>(), new RefusingTimelineFold(), e.Lease);
        TimelineCommitResult r = await svc.CommitAsync(Req(e, Guid.NewGuid(), 0, Act(Guid.NewGuid(), "e1")), default);
        r.Refusal.Should().Be(TimelineRefusalReason.FoldUnavailable);
        (await svc.GetHeadAsync(e.Exec, default))!.Revision.Should().Be(0);
    }

    [Fact]
    public async Task The_same_dispatch_sending_the_same_batch_again_gets_the_first_answer_not_a_second_batch()
    {
        Env e = await SetupAsync();
        Guid step = Guid.NewGuid();
        TimelineCommitRequest request = Req(e, step, 0, Act(Guid.NewGuid(), "e1"));
        TimelineCommitResult first = await e.Svc.CommitAsync(request, default);
        TimelineCommitResult again = await e.Svc.CommitAsync(request, default);
        again.Ok.Should().BeTrue();
        again.BatchId.Should().Be(first.BatchId);
        again.Revision.Should().Be(first.Revision);
        again.Applied.Should().BeEquivalentTo(first.Applied);
        (await e.Svc.ListBatchesAsync(e.Exec, true, default)).Should().ContainSingle();
        (await e.Svc.GetHeadAsync(e.Exec, default))!.Revision.Should().Be(1);
    }

    [Fact]
    public async Task The_first_amend_of_a_new_dispatch_supersedes_the_earlier_dispatchs_batches_of_the_same_step_and_slot()
    {
        Env e = await SetupAsync();
        Guid workflowStep = Guid.NewGuid();
        TimelineCommitRequest firstDispatch = W(Req(e, Guid.NewGuid(), 0, Act(Guid.NewGuid(), "e1")), workflowStep) with { Mode = TimelineBatchMode.Amend };
        TimelineCommitRequest sameDispatchAgain = W(Req(e, firstDispatch.StepResultId, 1, Act(Guid.NewGuid(), "e2")), workflowStep) with { Mode = TimelineBatchMode.Amend };
        TimelineCommitRequest retryDispatch = W(Req(e, Guid.NewGuid(), 2, Act(Guid.NewGuid(), "e3")), workflowStep) with { Mode = TimelineBatchMode.Amend };
        await e.Svc.CommitAsync(firstDispatch, default);
        await e.Svc.CommitAsync(sameDispatchAgain, default);
        (await e.Svc.ListBatchesAsync(e.Exec, false, default)).Should().HaveCount(2, "a further turn of the same dispatch amends");
        (await e.Svc.CommitAsync(retryDispatch, default)).Ok.Should().BeTrue();
        IReadOnlyList<TimelineBatch> live = await e.Svc.ListBatchesAsync(e.Exec, false, default);
        live.Should().ContainSingle(b => b.StepResultId == retryDispatch.StepResultId);
        live.Should().HaveCount(1, "the earlier dispatch's batches left the fold");
    }

    [Fact]
    public async Task The_fold_and_the_validator_run_before_the_lease_transaction()
    {
        Env e = await SetupAsync();
        e.Fold.OnFold = () => e.WithDb(async db =>
        {
            db.WorkflowExecutions.Single(x => x.Id == e.Exec).LeaseOwner = "handed-over";
            await db.SaveChangesAsync();
            return 0;
        }).GetAwaiter().GetResult();
        TimelineCommitResult r = await e.Svc.CommitAsync(Req(e, Guid.NewGuid(), 0, Act(Guid.NewGuid(), "e1")), default);
        e.Fold.BatchCounts.Should().ContainSingle("the fold ran, so it ran before the lease was taken");
        r.Refusal.Should().Be(TimelineRefusalReason.LeaseLost);
    }

    [Fact]
    public async Task A_lane_that_is_not_the_kinds_or_an_author_that_is_not_the_step_is_refused()
    {
        Env e = await SetupAsync();
        TimelineAction wrongLane = Act(Guid.NewGuid(), "e1", TimelineLane.Notes) with { Kind = TimelineActionKind.SetLook };
        (await e.Svc.CommitAsync(Req(e, Guid.NewGuid(), 0, wrongLane), default)).Refusal.Should().Be(TimelineRefusalReason.InvalidAction);
        TimelineCommitRequest wrongAuthor = Req(e, Guid.NewGuid(), 0, Act(Guid.NewGuid(), "e1"));
        wrongAuthor = wrongAuthor with { Actions = wrongAuthor.Actions.Select(a => a with { AuthorStep = Guid.NewGuid() }).ToArray() };
        (await e.Svc.CommitAsync(wrongAuthor, default)).Refusal.Should().Be(TimelineRefusalReason.InvalidAction);
        (await e.Svc.CommitAsync(Req(e, Guid.NewGuid(), 0, Act(Guid.NewGuid(), "bad id")), default)).Refusal.Should().Be(TimelineRefusalReason.InvalidAction);
        (await e.Svc.CommitAsync(Req(e, Guid.NewGuid(), 0, Act(Guid.NewGuid(), "e1") with { AuthorAgent = new string('a', 101) }), default))
            .Refusal.Should().Be(TimelineRefusalReason.ActionTooLong);
    }

    [Fact]
    public void Item_keys_are_length_prefixed_and_a_replace_is_salted_by_turn_slot_and_station()
    {
        Guid step = Guid.NewGuid();
        TimelineItemKeys.Key(step, TimelineActionKind.AddNote, ["a", "b,c"], 0)
            .Should().NotBe(TimelineItemKeys.Key(step, TimelineActionKind.AddNote, ["a,b", "c"], 0));
        TimelineBatch Batch(int? turn, int? slot, Guid? station, int? use) => new(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), null, turn, slot, station, use, TimelineBatchMode.Replace, 0, 1, 1, 1, []);
        Guid st = Guid.NewGuid();
        string[] salts =
        [
            TimelineItemKeys.SaltFor(Batch(0, null, null, null)),
            TimelineItemKeys.SaltFor(Batch(1, null, null, null)),
            TimelineItemKeys.SaltFor(Batch(0, 1, null, null)),
            TimelineItemKeys.SaltFor(Batch(0, null, st, 0)),
            TimelineItemKeys.SaltFor(Batch(0, null, st, 1))
        ];
        salts.Distinct().Should().HaveCount(salts.Length);
    }

    [Fact]
    public async Task The_applied_keys_and_the_drops_are_persisted_on_the_batch()
    {
        Env e = await SetupAsync();
        Guid step = Guid.NewGuid();
        TimelineCommitResult r = await e.Svc.CommitAsync(Req(e, step, 0, Act(step, "e1"), Act(step, "e2", text: "drop")), default);
        r.Ok.Should().BeTrue();
        r.Dropped.Should().ContainSingle();
        TimelineBatch stored = (await e.Svc.ListBatchesAsync(e.Exec, false, default)).Single();
        stored.AppliedKeys.Should().BeEquivalentTo(r.Applied).And.HaveCount(1);
        stored.Drops.Should().ContainSingle().Which.Reason.Should().Be(TimelineDropReason.TargetGone);
        stored.Drops![0].Id.Should().Be(r.Dropped[0].Id);
    }

    [Fact]
    public async Task Ensure_validates_the_seed_against_the_runs_project()
    {
        Env e = await SetupAsync();
        await e.WithDb(async db =>
        {
            db.RunTimelines.RemoveRange(db.RunTimelines);
            db.RunTimelineSnapshots.RemoveRange(db.RunTimelineSnapshots);
            Guid foreign = Guid.NewGuid();
            db.ProjectFiles.Add(new ProjectFile { Id = foreign, ProjectId = Guid.NewGuid() });
            await db.SaveChangesAsync();
            EditTimeline bad = RunTimelineService.ReadDoc(e.SeedJson);
            bad = bad with
            {
                Tracks = [new Track(Guid.NewGuid(), TrackKind.Video, "v", null, 1, false, true, false, false, null,
                    [new MediaClip(Guid.NewGuid(), "Clip", 0, 100, new AssetRef(AssetRefKind.ProjectFile, foreign))])]
            };
            (await e.Svc.EnsureAsync(e.Exec, RunTimelineService.WriteDoc(bad), default)).Should().BeNull();
            db.RunTimelines.Count().Should().Be(0);
            return 0;
        });
        (await e.Svc.EnsureAsync(e.Exec, "{not json", default)).Should().BeNull();
        (await e.Svc.EnsureAsync(e.Exec, e.SeedJson, default)).Should().NotBeNull();
    }

    [Fact]
    public async Task A_database_failure_is_a_typed_store_unavailable_refusal_not_an_exception()
    {
        ServiceCollection sc = new();
        sc.AddDbContext<WorkflowEngineDbContext>(o => o.UseNpgsql("Host=127.0.0.1;Port=1;Database=x;Username=x;Password=x;Timeout=2;Command Timeout=2"));
        ServiceProvider sp = sc.BuildServiceProvider();
        RunTimelineService svc = new(sp.GetRequiredService<IServiceScopeFactory>(), new TrackPerActionFold());
        Guid step = Guid.NewGuid();
        TimelineCommitResult r = await svc.CommitAsync(
            new TimelineCommitRequest(Guid.NewGuid(), step, null, null, null, null, null, TimelineBatchMode.Replace, 0,
                [Act(step, "e1") with { AuthorStep = step }]), default);
        r.Ok.Should().BeFalse();
        r.Refusal.Should().Be(TimelineRefusalReason.StoreUnavailable);
        r.Revision.Should().Be(0);
        (await svc.SupersedeAsync(Guid.NewGuid(), step, default)).Refusal.Should().Be(TimelineRefusalReason.StoreUnavailable);
    }

    [Fact]
    public async Task Supersede_refuses_a_held_run_and_keeps_the_runs_stamped_compiler_revision()
    {
        Env held = await SetupAsync(firstStarted: Marker.AddDays(-1), quarantine: Marker);
        (await held.Svc.SupersedeAsync(held.Exec, Guid.NewGuid(), default)).Refusal.Should().Be(TimelineRefusalReason.Quarantined);

        Env e = await SetupAsync();
        await e.WithDb(async db =>
        {
            db.RunTimelines.Single().CompilerRevision = 5;
            await db.SaveChangesAsync();
            return 0;
        });
        Guid step = Guid.NewGuid();
        await e.Svc.CommitAsync(Req(e, step, 0, Act(step, "e1")), default);
        (await e.Svc.SupersedeAsync(e.Exec, step, default)).Outcome.Should().Be(TimelineSupersedeOutcome.Superseded);
        (await e.WithDb(db => Task.FromResult(db.RunTimelineBatches.Single().CompilerRevision))).Should().Be(5);
        (await e.WithDb(db => Task.FromResult(db.RunTimelineSnapshots.Where(s => s.Revision > 0).Select(s => s.CompilerRevision).Distinct().Single()))).Should().Be(5);
        (await e.WithDb(db => Task.FromResult(db.RunTimelines.Single().CompilerRevision))).Should().Be(5);
    }

    [Fact]
    public async Task The_per_run_snapshot_budget_is_a_typed_refusal()
    {
        Env e = await SetupAsync();
        await e.WithDb(async db =>
        {
            db.RunTimelines.Single().SnapshotChars = TimelineCommitRequest.MaxSnapshotCharsPerRun;
            await db.SaveChangesAsync();
            return 0;
        });
        Guid step = Guid.NewGuid();
        (await e.Svc.CommitAsync(Req(e, step, 0, Act(step, "e1")), default)).Refusal.Should().Be(TimelineRefusalReason.RunTimelineFull);
    }

    [Fact]
    public async Task The_idempotent_match_survives_the_stored_json_being_reformatted()
    {
        Env e = await SetupAsync();
        Guid step = Guid.NewGuid();
        TimelineCommitRequest request = Req(e, step, 0, Act(step, "e1"));
        TimelineCommitResult first = await e.Svc.CommitAsync(request, default);
        // jsonb returns its text normalized (keys sorted, other spacing): the match must not depend on the stored text.
        await e.WithDb(async db =>
        {
            RunTimelineBatchRow row = db.RunTimelineBatches.Single();
            row.ActionsJson = JsonSerializer.Serialize(JsonDocument.Parse(row.ActionsJson).RootElement, new JsonSerializerOptions { WriteIndented = true });
            await db.SaveChangesAsync();
            return 0;
        });
        TimelineCommitResult again = await e.Svc.CommitAsync(request, default);
        again.BatchId.Should().Be(first.BatchId);
        (await e.Svc.ListBatchesAsync(e.Exec, true, default)).Should().ContainSingle();
    }

    [Fact]
    public async Task A_replace_answers_for_its_own_batch_only_and_rewrites_the_survivors_facts()
    {
        Env e = await SetupAsync();
        Guid slotStep = Guid.NewGuid();
        Guid otherStep = Guid.NewGuid();
        await e.Svc.CommitAsync(W(Req(e, Guid.NewGuid(), 0, Act(slotStep, "e1")), slotStep), default);
        await e.Svc.CommitAsync(Req(e, otherStep, 1, Act(otherStep, "e2")), default);
        await e.WithDb(async db =>
        {
            foreach (RunTimelineBatchRow b in db.RunTimelineBatches)
            {
                b.AppliedKeysJson = null;
                b.DropsJson = null;
            }

            await db.SaveChangesAsync();
            return 0;
        });
        TimelineCommitResult again = await e.Svc.CommitAsync(W(Req(e, Guid.NewGuid(), 2, Act(slotStep, "e1b")), slotStep), default);
        again.Ok.Should().BeTrue();
        again.Applied.Should().HaveCount(1, "the answer covers this batch, not the survivors replayed with it");
        IReadOnlyList<TimelineBatch> live = await e.Svc.ListBatchesAsync(e.Exec, false, default);
        live.Should().HaveCount(2);
        live.Should().OnlyContain(b => b.AppliedKeys != null && b.AppliedKeys.Count == 1, "the survivor's facts were rewritten by the replay");
    }

    [Fact]
    public async Task A_retried_container_with_fewer_turns_supersedes_the_later_turns_of_the_earlier_run()
    {
        Env e = await SetupAsync();
        Guid workflowStep = Guid.NewGuid();
        Guid firstContainer = Guid.NewGuid();
        Guid retryContainer = Guid.NewGuid();
        TimelineCommitRequest Turn(Guid container, long baseRev, int turn, string anchor) =>
            W(Req(e, Guid.NewGuid(), baseRev, Act(workflowStep, anchor)), workflowStep) with { ContainerStepResultId = container, TurnIndex = turn };
        await e.Svc.CommitAsync(Turn(firstContainer, 0, 0, "e1"), default);
        await e.Svc.CommitAsync(Turn(firstContainer, 1, 1, "e2"), default);
        await e.Svc.CommitAsync(Turn(firstContainer, 2, 2, "e3"), default);
        (await e.Svc.ListBatchesAsync(e.Exec, false, default)).Should().HaveCount(3);
        (await e.Svc.CommitAsync(Turn(retryContainer, 3, 0, "e1"), default)).Ok.Should().BeTrue();
        IReadOnlyList<TimelineBatch> live = await e.Svc.ListBatchesAsync(e.Exec, false, default);
        live.Should().ContainSingle().Which.ContainerStepResultId.Should().Be(retryContainer);
    }

    [Fact]
    public async Task History_keeps_the_dispatch_order_of_superseded_rows()
    {
        Env e = await SetupAsync();
        Guid slotStep = Guid.NewGuid();
        Guid second = Guid.NewGuid();
        await e.Svc.CommitAsync(W(Req(e, Guid.NewGuid(), 0, Act(slotStep, "e1")), slotStep), default);
        await e.Svc.CommitAsync(Req(e, second, 1, Act(second, "e2")), default);
        await e.Svc.CommitAsync(W(Req(e, Guid.NewGuid(), 2, Act(slotStep, "e1b")), slotStep), default);
        IReadOnlyList<TimelineBatch> all = await e.Svc.ListBatchesAsync(e.Exec, true, default);
        all.Should().HaveCount(3);
        all.Select(b => b.ResultRevision).Should().Equal([1L, 3L, 2L], "the superseded first batch, its replacement, then the batch placed after it");
    }

    [Fact]
    public async Task A_trailing_newline_is_not_a_valid_id()
    {
        Env e = await SetupAsync();
        (await e.Svc.CommitAsync(Req(e, Guid.NewGuid(), 0, Act(Guid.NewGuid(), "e1\n")), default)).Refusal.Should().Be(TimelineRefusalReason.InvalidAction);
    }
}
