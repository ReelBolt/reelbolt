using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using ReelBolt.Engine.Agentic;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Assistant;
using ReelBolt.Inference.Api.Services.EditTimelines;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows.RunTimeline;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Agents;

public sealed class EfTimelineToolStoreTests
{
    private static readonly Guid Project = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000001");
    private static readonly Guid User = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000002");
    private static readonly Guid TimelineId = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000003");
    private const string Agent = "Claude";

    private static InferenceApiDbContext Db() =>
        new(new DbContextOptionsBuilder<InferenceApiDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)).Options);

    private static (InferenceApiDbContext Db, Microsoft.Data.Sqlite.SqliteConnection Connection) SqliteDb()
    {
        Microsoft.Data.Sqlite.SqliteConnection connection = new("DataSource=:memory:");
        connection.Open();
        InferenceApiDbContext db = new(new DbContextOptionsBuilder<InferenceApiDbContext>().UseSqlite(connection).Options);
        db.Database.EnsureCreated();
        return (db, connection);
    }

    private static EditTimeline Document() =>
        new(TimelineId, Project, "t",
            new EditTimelineSettings(1920, 1080, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0),
            [], []);

    private static async Task SeedTimelineAsync(InferenceApiDbContext db)
    {
        if (!await db.ApplicationUsers.AnyAsync(u => u.Id == User))
        {
            Guid orgId = TestTenancy.OrgOf(User);
            db.ApplicationUsers.Add(new ApplicationUser { Id = User, Email = $"{User:N}@t.local", DisplayName = "owner", MustChangePassword = false });
            db.Organizations.Add(new Organization { Id = orgId, Name = "org", Slug = "org-" + User.ToString("N"), Kind = ReelBolt.Shared.Tenancy.OrganizationKind.Personal });
            db.Projects.Add(new Project { Id = Project, Name = "P", OwnerId = User, OrganizationId = orgId });
            await db.SaveChangesAsync();
        }
        db.EditTimelines.Add(new EditTimelineEntity
        {
            Id = TimelineId,
            ProjectId = Project,
            Name = "t",
            DocumentJson = JsonSerializer.Serialize(Document(), EditTimelineJson.Options),
            Revision = 1
        });
        await db.SaveChangesAsync();
    }

    private static EfTimelineToolStore Store(InferenceApiDbContext db) =>
        new(db, storage: null, NullLogger.Instance);

    private static EditTimelineChangeSet Pending(DateTime updatedAt, int baseRevision = 1, Guid? id = null) => new()
    {
        Id = id ?? Guid.NewGuid(),
        ProjectId = Project,
        TimelineId = TimelineId,
        UserId = User,
        OrganizationId = Guid.Empty,
        Agent = Agent,
        BaseRevision = baseRevision,
        Status = EditChangeSetStatus.Pending,
        OutcomeStatus = 200,
        OutcomeJson = "{}",
        CreatedAt = updatedAt,
        UpdatedAt = updatedAt,
        ExpiresAt = DateTime.UtcNow.AddHours(1)
    };

    private static TimelineStageRequest StageRequest(TimelineToolChangeSet? open, Guid changeSetId, string json, bool updateBaseRevision = true) =>
        new(changeSetId, Project, TimelineId, User, Guid.Empty, Agent, "label", 1, DateTime.UtcNow, json, open,
            CheckWriteWindow: true, Ledger: false, UpdateBaseRevision: updateBaseRevision);

    private static TimelineStageRequest StageRequestAt(
        TimelineToolChangeSet? open, Guid changeSetId, string json, DateTime now, bool updateBaseRevision = true) =>
        new(changeSetId, Project, TimelineId, User, Guid.Empty, Agent, "label", 1, now, json, open,
            CheckWriteWindow: true, Ledger: false, UpdateBaseRevision: updateBaseRevision);

    [Fact]
    public async Task Stage_inserts_the_one_open_row_when_none_exists()
    {
        InferenceApiDbContext db = Db();
        await SeedTimelineAsync(db);
        EfTimelineToolStore store = Store(db);
        Guid changeSetId = Guid.NewGuid();

        TimelineStageOutcome outcome = await store.StageAsync(StageRequest(open: null, changeSetId, "{\"mcpActions\":[]}"), default);

        outcome.Should().Be(TimelineStageOutcome.Staged);
        EditTimelineChangeSet row = await db.EditTimelineChangeSets.AsNoTracking().SingleAsync();
        row.Id.Should().Be(changeSetId);
        row.Status.Should().Be(EditChangeSetStatus.Pending);
        row.BaseRevision.Should().Be(1);
        row.OutcomeJson.Should().Be("{\"mcpActions\":[]}");
    }

    [Fact]
    public async Task Stage_refuses_to_insert_when_another_pending_set_exists()
    {
        InferenceApiDbContext db = Db();
        await SeedTimelineAsync(db);
        db.EditTimelineChangeSets.Add(Pending(DateTime.UtcNow, id: Guid.NewGuid()));
        await db.SaveChangesAsync();

        TimelineStageOutcome outcome = await Store(db).StageAsync(StageRequest(null, Guid.NewGuid(), "{}"), default);

        outcome.Should().Be(TimelineStageOutcome.Conflict);
        (await db.EditTimelineChangeSets.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task Stage_replaces_the_open_row_only_while_its_updated_at_matches()
    {
        InferenceApiDbContext db = Db();
        await SeedTimelineAsync(db);
        DateTime updatedAt = DateTime.UtcNow.AddMinutes(-1);
        EditTimelineChangeSet row = Pending(updatedAt);
        db.EditTimelineChangeSets.Add(row);
        await db.SaveChangesAsync();
        EfTimelineToolStore store = Store(db);
        TimelineToolChangeSet open = EfTimelineToolStore.ToRecord(await db.EditTimelineChangeSets.AsNoTracking().SingleAsync());

        (await store.StageAsync(StageRequest(open, row.Id, "{\"first\":true}"), default)).Should().Be(TimelineStageOutcome.Staged);
        TimelineToolChangeSet stale = open with { UpdatedAt = updatedAt.AddSeconds(-1) };
        (await store.StageAsync(StageRequest(stale, row.Id, "{\"second\":true}"), default)).Should().Be(TimelineStageOutcome.Conflict);
    }

    [Fact]
    public async Task Stage_sets_base_revision_only_for_the_actions_path()
    {
        InferenceApiDbContext db = Db();
        await SeedTimelineAsync(db);
        DateTime updatedAt = DateTime.UtcNow.AddMinutes(-1);
        EditTimelineChangeSet row = Pending(updatedAt, baseRevision: 0);
        db.EditTimelineChangeSets.Add(row);
        await db.SaveChangesAsync();
        EfTimelineToolStore store = Store(db);
        TimelineToolChangeSet open = EfTimelineToolStore.ToRecord(row);

        await store.StageAsync(StageRequest(open, row.Id, "{}", updateBaseRevision: false), default);

        (await db.EditTimelineChangeSets.AsNoTracking().SingleAsync()).BaseRevision.Should().Be(0);
    }

    [Fact]
    public async Task Stage_on_a_relational_store_updates_only_the_matching_snapshot()
    {
        (InferenceApiDbContext db, Microsoft.Data.Sqlite.SqliteConnection connection) = SqliteDb();
        await using (connection)
        await using (db)
        {
            await SeedTimelineAsync(db);
            EfTimelineToolStore store = Store(db);
            DateTime now = DateTime.UtcNow;
            Guid changeSetId = Guid.NewGuid();
            (await store.StageAsync(StageRequestAt(null, changeSetId, "{\"mcpActions\":[],\"mcpWrites\":[]}", now), default))
                .Should().Be(TimelineStageOutcome.Staged);
            TimelineToolChangeSet open = EfTimelineToolStore.ToRecord(await db.EditTimelineChangeSets.AsNoTracking().SingleAsync());

            (await store.StageAsync(StageRequestAt(open, changeSetId, "{\"first\":true}", now.AddSeconds(1)), default))
                .Should().Be(TimelineStageOutcome.Staged);
            (await store.StageAsync(
                StageRequestAt(open with { UpdatedAt = open.UpdatedAt.AddSeconds(-1) }, changeSetId, "{\"second\":true}", now.AddSeconds(2)), default))
                .Should().Be(TimelineStageOutcome.Conflict);

            (await db.EditTimelineChangeSets.AsNoTracking().SingleAsync()).OutcomeJson.Should().Be("{\"first\":true}");
        }
    }

    [Fact]
    public async Task Decide_accepts_a_set_exactly_once_and_pins_the_read_snapshot()
    {
        InferenceApiDbContext db = Db();
        await SeedTimelineAsync(db);
        DateTime updatedAt = DateTime.UtcNow.AddMinutes(-1);
        EditTimelineChangeSet row = Pending(updatedAt);
        db.EditTimelineChangeSets.Add(row);
        await db.SaveChangesAsync();
        EfTimelineToolStore store = Store(db);

        TimelineDecideOutcome decided = await store.DecideAsync(new TimelineDecideRequest(
            Project, TimelineId, User, row.Id, Accept: true, DateTime.UtcNow, ExpectedUpdatedAt: updatedAt), default);
        TimelineDecideOutcome stale = await store.DecideAsync(new TimelineDecideRequest(
            Project, TimelineId, User, row.Id, Accept: true, DateTime.UtcNow, ExpectedUpdatedAt: null), default);

        decided.Should().Be(TimelineDecideOutcome.Decided);
        stale.Should().Be(TimelineDecideOutcome.NotPending);
        (await db.EditTimelineChangeSets.AsNoTracking().SingleAsync()).Status.Should().Be(EditChangeSetStatus.Accepted);
    }

    [Fact]
    public async Task Commit_advances_the_revision_and_marks_the_set_accepted_in_one_transaction()
    {
        InferenceApiDbContext db = Db();
        await SeedTimelineAsync(db);
        DateTime updatedAt = DateTime.UtcNow.AddSeconds(-1);
        EditTimelineChangeSet row = Pending(updatedAt);
        db.EditTimelineChangeSets.Add(row);
        await db.SaveChangesAsync();
        EfTimelineToolStore store = Store(db);

        TimelineStoreCommitResult result = await store.CommitAsync(new TimelineStoreCommitRequest(
            Project, TimelineId, User, row.Id, 1, JsonSerializer.Serialize(Document(), EditTimelineJson.Options), "[]", DateTime.UtcNow, updatedAt), default);

        result.Status.Should().Be(TimelineStoreCommitStatus.Committed);
        result.Revision.Should().Be(2);
        (await db.EditTimelines.AsNoTracking().SingleAsync()).Revision.Should().Be(2);
        (await db.EditTimelineChangeSets.AsNoTracking().SingleAsync()).Status.Should().Be(EditChangeSetStatus.Accepted);
    }

    [Fact]
    public async Task Commit_rolls_back_and_reports_not_accepted_when_the_set_moved()
    {
        (InferenceApiDbContext db, Microsoft.Data.Sqlite.SqliteConnection connection) = SqliteDb();
        await using (connection)
        await using (db)
        {
            await SeedTimelineAsync(db);
            DateTime updatedAt = DateTime.UtcNow.AddSeconds(-1);
            EditTimelineChangeSet row = Pending(updatedAt);
            db.EditTimelineChangeSets.Add(row);
            await db.SaveChangesAsync();
            EfTimelineToolStore store = Store(db);

            TimelineStoreCommitResult result = await store.CommitAsync(new TimelineStoreCommitRequest(
                Project, TimelineId, User, row.Id, 1, JsonSerializer.Serialize(Document(), EditTimelineJson.Options), "[]", DateTime.UtcNow,
                ExpectedUpdatedAt: updatedAt.AddSeconds(-5)), default);

            result.Status.Should().Be(TimelineStoreCommitStatus.NotAccepted);
            (await db.EditTimelines.AsNoTracking().SingleAsync()).Revision.Should().Be(1);
            (await db.EditTimelineChangeSets.AsNoTracking().SingleAsync()).Status.Should().Be(EditChangeSetStatus.Pending);
        }
    }

    [Fact]
    public async Task Commit_reports_gone_when_the_timeline_disappeared()
    {
        InferenceApiDbContext db = Db();
        await SeedTimelineAsync(db);
        EditTimelineChangeSet row = Pending(DateTime.UtcNow.AddSeconds(-1));
        db.EditTimelineChangeSets.Add(row);
        await db.SaveChangesAsync();
        db.EditTimelines.Remove(await db.EditTimelines.SingleAsync());
        await db.SaveChangesAsync();

        TimelineStoreCommitResult result = await Store(db).CommitAsync(new TimelineStoreCommitRequest(
            Project, TimelineId, User, row.Id, 1, "{}", "[]", DateTime.UtcNow, null), default);

        result.Status.Should().Be(TimelineStoreCommitStatus.Gone);
    }

    [Fact]
    public async Task The_write_window_counts_the_timestamps_in_recent_rows()
    {
        InferenceApiDbContext db = Db();
        await SeedTimelineAsync(db);
        DateTime now = DateTime.UtcNow;
        for (int i = 0; i < 60; i++)
        {
            db.EditTimelineChangeSets.Add(new EditTimelineChangeSet
            {
                Id = Guid.NewGuid(),
                ProjectId = Project,
                TimelineId = Guid.Empty,
                UserId = User,
                OrganizationId = Guid.Empty,
                Agent = Agent,
                BaseRevision = 0,
                Status = EditChangeSetStatus.Expired,
                OutcomeJson = new System.Text.Json.Nodes.JsonObject
                {
                    ["mcpWrites"] = JsonSerializer.SerializeToNode(new[] { now.AddSeconds(-10) }, TimelineStagedSet.StagedJson)
                }.ToJsonString(),
                CreatedAt = now,
                UpdatedAt = now,
                ExpiresAt = now
            });
        }

        await db.SaveChangesAsync();

        (await Store(db).WriteWindowFullAsync(User, Project, Agent, now, default)).Should().BeTrue();
        (await Store(db).WriteWindowFullAsync(Guid.NewGuid(), Project, Agent, now, default)).Should().BeFalse();
    }
}
