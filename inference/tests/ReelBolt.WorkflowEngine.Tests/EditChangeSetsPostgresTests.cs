#nullable enable
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Editing;
using ReelBolt.Inference.Api.Services.EditTimelines;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Tenancy;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>
/// The staged change-set store on a REAL PostgreSQL (E1): the single-statement claims, the per-user advisory lock that makes the hourly cap
/// and the running limit multi-replica safe, and the sweep's bulk updates. Two replicas are two contexts on two connections over one migrated
/// database. Skipped (returns immediately) unless <c>REELBOLT_TEST_PG</c> is set; run through <c>inference/tests/run-postgres-tests.sh</c>.
/// </summary>
[Collection("Postgres")]
public class EditChangeSetsPostgresTests
{
    private sealed record Seed(Guid UserId, Guid OrganizationId, Guid ProjectId, Guid TimelineId);

    private static EditProposalOptions Options(int perHour = 20) => new() { MaxPerHourPerUserProject = perHour };

    private static EditTimelineChangeSet Row(Seed seed, EditChangeSetStatus status, DateTime now) => new()
    {
        Id = Guid.NewGuid(),
        ProjectId = seed.ProjectId,
        TimelineId = seed.TimelineId,
        UserId = seed.UserId,
        OrganizationId = seed.OrganizationId,
        Agent = "recut",
        Status = status,
        OwnerInstance = "replica-a",
        CreatedAt = now,
        UpdatedAt = now
    };

    [Fact]
    [Trait("Category", "Postgres")]
    public async Task Two_connections_claiming_the_same_finished_row_have_exactly_one_winner()
    {
        await WithDatabaseAsync(async (options, seed) =>
        {
            DateTime now = DateTime.UtcNow;
            EditTimelineChangeSet finished = Row(seed, EditChangeSetStatus.Finished, now);
            finished.OutcomeStatus = 200;
            finished.OutcomeJson = "{}";
            await using (InferenceApiDbContext setup = new(options)) { setup.EditTimelineChangeSets.Add(finished); await setup.SaveChangesAsync(); }

            for (int round = 0; round < 5; round++)
            {
                await using (InferenceApiDbContext reset = new(options))
                {
                    await reset.EditTimelineChangeSets.Where(c => c.Id == finished.Id).ExecuteUpdateAsync(s => s.SetProperty(c => c.Status, EditChangeSetStatus.Finished));
                }

                await using InferenceApiDbContext a = new(options);
                await using InferenceApiDbContext b = new(options);
                bool[] won = await Task.WhenAll(
                    EditChangeSets.ClaimFinishedAsync(a, seed.ProjectId, seed.TimelineId, seed.UserId, finished.Id, 200, now, TimeSpan.FromHours(1), CancellationToken.None),
                    EditChangeSets.ClaimFinishedAsync(b, seed.ProjectId, seed.TimelineId, seed.UserId, finished.Id, 200, now, TimeSpan.FromHours(1), CancellationToken.None));
                won.Count(w => w).Should().Be(1, $"round {round}: one claim wins");
            }
        });
    }

    [Fact]
    [Trait("Category", "Postgres")]
    public async Task The_advisory_lock_lets_only_one_of_two_concurrent_acquires_take_the_last_cap_slot_and_the_last_running_slot()
    {
        await WithDatabaseAsync(async (options, seed) =>
        {
            EditProposalRateLimiter limiter = new(Microsoft.Extensions.Options.Options.Create(Options(perHour: 1)));
            for (int round = 0; round < 5; round++)
            {
                await using InferenceApiDbContext a = new(options);
                await using InferenceApiDbContext b = new(options);
                await using (InferenceApiDbContext clean = new(options)) { await clean.EditTimelineChangeSets.ExecuteDeleteAsync(); }
                (bool Acquired, EditProposalRateState State, bool Busy)[] results = await Task.WhenAll(
                    limiter.TryAcquireAsync(a, Row(seed, EditChangeSetStatus.Running, DateTime.UtcNow), CancellationToken.None),
                    limiter.TryAcquireAsync(b, Row(seed, EditChangeSetStatus.Running, DateTime.UtcNow), CancellationToken.None));
                results.Count(r => r.Acquired).Should().Be(1, $"round {round}: a cap of one admits one");
            }

            EditProposalRateLimiter roomy = new(Microsoft.Extensions.Options.Options.Create(Options(perHour: 100)));
            for (int round = 0; round < 5; round++)
            {
                await using InferenceApiDbContext a = new(options);
                await using InferenceApiDbContext b = new(options);
                await using (InferenceApiDbContext clean = new(options)) { await clean.EditTimelineChangeSets.ExecuteDeleteAsync(); }
                EditTimelineChangeSet jobA = Row(seed, EditChangeSetStatus.Running, DateTime.UtcNow);
                EditTimelineChangeSet jobB = Row(seed, EditChangeSetStatus.Running, DateTime.UtcNow);
                jobA.DeadlineAt = jobB.DeadlineAt = DateTime.UtcNow.AddMinutes(5);
                (bool Acquired, EditProposalRateState State, bool Busy)[] results = await Task.WhenAll(
                    roomy.TryAcquireAsync(a, jobA, CancellationToken.None, mineRunning: 1, maxRunning: 1, staleSeconds: 400),
                    roomy.TryAcquireAsync(b, jobB, CancellationToken.None, mineRunning: 1, maxRunning: 1, staleSeconds: 400));
                results.Count(r => r.Acquired).Should().Be(1, $"round {round}: a running limit of one admits one");
                results.Count(r => r.Busy).Should().Be(1);
            }
        });
    }

    [Fact]
    [Trait("Category", "Postgres")]
    public async Task The_sweep_expires_stale_pending_and_dead_running_rows_and_deletes_old_settled_ones_with_bulk_updates()
    {
        await WithDatabaseAsync(async (options, seed) =>
        {
            DateTime now = DateTime.UtcNow;
            EditTimelineChangeSet stalePending = Row(seed, EditChangeSetStatus.Pending, now.AddDays(-9)); stalePending.ExpiresAt = now.AddDays(-2);
            EditTimelineChangeSet freshPending = Row(seed, EditChangeSetStatus.Pending, now); freshPending.ExpiresAt = now.AddDays(5);
            EditTimelineChangeSet deadRunning = Row(seed, EditChangeSetStatus.Running, now.AddHours(-1)); deadRunning.DeadlineAt = now.AddMinutes(-10);
            EditTimelineChangeSet liveRunning = Row(seed, EditChangeSetStatus.Running, now.AddMinutes(-10)); liveRunning.DeadlineAt = now.AddMinutes(20);
            EditTimelineChangeSet oldDone = Row(seed, EditChangeSetStatus.Accepted, now.AddDays(-40));
            await using (InferenceApiDbContext setup = new(options))
            {
                setup.EditTimelineChangeSets.AddRange(stalePending, freshPending, deadRunning, liveRunning, oldDone);
                await setup.SaveChangesAsync();
            }

            await using (InferenceApiDbContext sweep = new(options))
            {
                (await EditChangeSets.SweepAsync(sweep, new EditProposalOptions(), now, CancellationToken.None)).Should().Be(3);
            }

            await using InferenceApiDbContext check = new(options);
            check.EditTimelineChangeSets.AsNoTracking().ToDictionary(c => c.Id, c => c.Status).Should().BeEquivalentTo(new System.Collections.Generic.Dictionary<Guid, EditChangeSetStatus>
            {
                [stalePending.Id] = EditChangeSetStatus.Expired,
                [freshPending.Id] = EditChangeSetStatus.Pending,
                [deadRunning.Id] = EditChangeSetStatus.Expired,
                [liveRunning.Id] = EditChangeSetStatus.Running
            });
        });
    }

    [Fact]
    [Trait("Category", "Postgres")]
    public async Task Accepting_on_the_document_write_is_atomic_a_write_that_fails_after_the_mark_leaves_the_set_pending_and_the_revision_alone()
    {
        await WithDatabaseAsync(async (options, seed) =>
        {
            DateTime now = DateTime.UtcNow;
            EditTimelineChangeSet pending = Row(seed, EditChangeSetStatus.Pending, now);
            pending.BaseRevision = 1;
            pending.ExpiresAt = now.AddDays(1);
            await using (InferenceApiDbContext setup = new(options)) { setup.EditTimelineChangeSets.Add(pending); await setup.SaveChangesAsync(); }

            await using (InferenceApiDbContext failing = new(options))
            {
                EditTimelineEntity timeline = await failing.EditTimelines.SingleAsync(t => t.Id == seed.TimelineId);
                Func<Task> write = () => EditTimelineCommit.CommitAsync(
                    failing, timeline, 1, "{}", "[]", false, now, seed.UserId, TimeSpan.FromDays(30), CancellationToken.None,
                    async ct =>
                    {
                        (await EditChangeSets.AcceptOnCommitAsync(failing, seed.ProjectId, seed.TimelineId, seed.UserId, pending.Id, 1, now, ct)).Should().BeTrue("the mark itself succeeded inside the transaction");
                        throw new InvalidOperationException("the write fails after the mark");
                    });
                await write.Should().ThrowAsync<InvalidOperationException>();
            }

            await using (InferenceApiDbContext check = new(options))
            {
                (await check.EditTimelineChangeSets.AsNoTracking().SingleAsync(c => c.Id == pending.Id)).Status.Should().Be(EditChangeSetStatus.Pending, "rolled back with the write");
                (await check.EditTimelines.AsNoTracking().SingleAsync(t => t.Id == seed.TimelineId)).Revision.Should().Be(1);
            }

            await using (InferenceApiDbContext good = new(options))
            {
                EditTimelineEntity timeline = await good.EditTimelines.SingleAsync(t => t.Id == seed.TimelineId);
                await EditTimelineCommit.CommitAsync(
                    good, timeline, 1, "{}", "[]", false, now, seed.UserId, TimeSpan.FromDays(30), CancellationToken.None,
                    ct => EditChangeSets.AcceptOnCommitAsync(good, seed.ProjectId, seed.TimelineId, seed.UserId, pending.Id, 1, now, ct));
            }

            await using InferenceApiDbContext after = new(options);
            (await after.EditTimelineChangeSets.AsNoTracking().SingleAsync(c => c.Id == pending.Id)).Status.Should().Be(EditChangeSetStatus.Accepted);
            (await after.EditTimelines.AsNoTracking().SingleAsync(t => t.Id == seed.TimelineId)).Revision.Should().Be(2);
        });
    }

    private static async Task WithDatabaseAsync(Func<DbContextOptions<InferenceApiDbContext>, Seed, Task> body)
    {
        string? baseConnection = Environment.GetEnvironmentVariable("REELBOLT_TEST_PG");
        if (string.IsNullOrWhiteSpace(baseConnection)) return;

        string dbName = "reelbolt_changeset_test_" + Guid.NewGuid().ToString("N")[..12];
        await using NpgsqlDataSource admin = NpgsqlDataSource.Create(baseConnection);
        await using (NpgsqlCommand create = admin.CreateCommand($"CREATE DATABASE {dbName}")) { await create.ExecuteNonQueryAsync(); }

        NpgsqlConnectionStringBuilder csb = new(baseConnection) { Database = dbName };
        DbContextOptions<InferenceApiDbContext> options = new DbContextOptionsBuilder<InferenceApiDbContext>().UseNpgsql(csb.ConnectionString).Options;
        try
        {
            Guid userId = Guid.NewGuid(), organizationId = TestTenancy.OrgOf(userId), projectId = Guid.NewGuid(), timelineId = Guid.NewGuid();
            await using (InferenceApiDbContext setup = new(options))
            {
                await setup.GetService<IMigrator>().MigrateAsync();
                DateTime now = DateTime.UtcNow;
                setup.ApplicationUsers.Add(new ApplicationUser { Id = userId, Email = $"{userId:N}@example.com", DisplayName = "Ada", PasswordHash = "hash", CreatedAt = now, EmailVerifiedAt = now });
                setup.Organizations.Add(new Organization { Id = organizationId, Name = "o", Slug = "o-" + organizationId.ToString("N"), Kind = OrganizationKind.Personal, CreatedByUserId = userId, CreatedAt = now, UpdatedAt = now });
                setup.OrganizationMemberships.Add(new OrganizationMembership { OrganizationId = organizationId, UserId = userId, Role = OrganizationRole.Owner, CreatedAt = now });
                setup.Projects.Add(new Project { Id = projectId, Name = "P", OwnerId = userId, OrganizationId = organizationId, CreatedAt = now, UpdatedAt = now });
                setup.EditTimelines.Add(new EditTimelineEntity { Id = timelineId, ProjectId = projectId, Name = "T", DocumentJson = "{}", Revision = 1, CreatedAt = now, UpdatedAt = now });
                await setup.SaveChangesAsync();
            }

            await body(options, new Seed(userId, organizationId, projectId, timelineId));
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            await using NpgsqlCommand drop = admin.CreateCommand($"DROP DATABASE IF EXISTS {dbName} WITH (FORCE)");
            await drop.ExecuteNonQueryAsync();
        }
    }
}
