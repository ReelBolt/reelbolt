#nullable enable
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Shared.Billing;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Data.Models.Billing;
using ReelBolt.Shared.Tenancy;
using ReelBolt.WorkflowEngine.Data;
using ReelBolt.WorkflowEngine.Execution.Team;
using ReelBolt.WorkflowEngine.Services.Billing;
using ReelBolt.WorkflowEngine.Tests.Infrastructure;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Team;

/// <summary>
/// The extension holds against the REAL credit gate and ledger on a real schema (skipped unless <c>REELBOLT_TEST_PG</c> is set): a hold is one reservation
/// for its amount, a repeat in the same session does not hold twice, a release gives it back without a charge, a restarted session takes a fresh hold
/// (never the old reservation returned for the same key), and a hold the balance cannot cover is refused.
/// </summary>
[Collection("Postgres")]
public class TeamExtensionHoldPostgresTests
{
    private sealed class Factory(DbContextOptions<WorkflowEngineDbContext> options) : IDbContextFactory<WorkflowEngineDbContext>
    {
        public WorkflowEngineDbContext CreateDbContext() => new(options);
    }

    [PostgresFact]
    [Trait("Category", "Postgres")]
    public async Task Extension_holds_on_the_real_gate_hold_once_release_without_a_charge_and_refuse_what_the_balance_cannot_cover()
    {
        string baseConnection = PostgresTestEnvironment.BaseConnectionString()!;
        string dbName = "reelbolt_teamhold_test_" + Guid.NewGuid().ToString("N")[..12];
        await using NpgsqlDataSource admin = PostgresTestEnvironment.CreateAdminDataSource(baseConnection);
        await using (NpgsqlCommand create = admin.CreateCommand($"CREATE DATABASE {dbName}"))
            await create.ExecuteNonQueryAsync();
        string connection = PostgresTestEnvironment.ForDatabase(baseConnection, dbName);
        try
        {
            Guid org = Guid.NewGuid();
            await using (InferenceApiDbContext setup = new(new DbContextOptionsBuilder<InferenceApiDbContext>().UseNpgsql(connection).Options))
            {
                await setup.GetService<IMigrator>().MigrateAsync();
                await using (WorkflowEngineDbContext engine = new(new DbContextOptionsBuilder<WorkflowEngineDbContext>().UseNpgsql(connection).Options))
                    await engine.Database.MigrateAsync();
                setup.Organizations.Add(new Organization { Id = org, Name = "o", Slug = "o-" + org.ToString("N"), Kind = OrganizationKind.Team });
                await setup.SaveChangesAsync();
            }

            Factory factory = new(new DbContextOptionsBuilder<WorkflowEngineDbContext>().UseNpgsql(connection).Options);
            await using (WorkflowEngineDbContext g = factory.CreateDbContext())
                (await new CreditLedger(g).GrantAsync(org, CreditGrantSource.Plan, 10_000, null, "grant")).Ok.Should().BeTrue();

            CreditGate gate = new(factory, Options.Create(new CreditGateOptions { Enabled = true, OverdraftTolerancePercent = 0 }), NullLogger<CreditGate>.Instance);
            WorkflowExecution execution = new() { Id = Guid.NewGuid(), OrganizationId = org, ProjectId = Guid.NewGuid() };
            Guid stepResult = Guid.NewGuid();

            async Task<long> ReservedAsync()
            {
                await using WorkflowEngineDbContext db = factory.CreateDbContext();
                return (await new CreditLedger(db).GetBalanceAsync(org)).ReservedMillis;
            }

            // One hold for its amount; the same extension again in the same session holds nothing more.
            CreditGateExtensionHolds first = new(gate, execution, stepResult);
            (await first.TryHoldAsync(4, 3_000, CancellationToken.None)).Should().BeTrue();
            (await first.TryHoldAsync(4, 3_000, CancellationToken.None)).Should().BeTrue();
            (await ReservedAsync()).Should().Be(3_000);

            // A release is a refund: the reservation is given back and nothing is charged.
            await first.ReleaseAllAsync(CancellationToken.None);
            (await ReservedAsync()).Should().Be(0);
            await using (WorkflowEngineDbContext db = factory.CreateDbContext())
                (await new CreditLedger(db).IsConsistentAsync(org)).Should().BeTrue();

            // A restarted session (a new instance for the same step result and sequence) takes a FRESH hold: the gate cannot hand it the released one.
            CreditGateExtensionHolds restarted = new(gate, execution, stepResult);
            (await restarted.TryHoldAsync(4, 3_000, CancellationToken.None)).Should().BeTrue();
            (await ReservedAsync()).Should().Be(3_000);

            // A hold the balance cannot cover is refused, and nothing more is reserved.
            (await restarted.TryHoldAsync(5, 50_000, CancellationToken.None)).Should().BeFalse();
            (await ReservedAsync()).Should().Be(3_000);
            await restarted.ReleaseAllAsync(CancellationToken.None);
            (await ReservedAsync()).Should().Be(0);
        }
        finally
        {
            await using NpgsqlCommand drop = admin.CreateCommand($"DROP DATABASE IF EXISTS {dbName} WITH (FORCE)");
            await drop.ExecuteNonQueryAsync();
        }
    }
}
