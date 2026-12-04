#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Npgsql;
using ReelBolt.Inference.Api.Controllers.Admin;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Shared.Auth;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.Apps;
using ReelBolt.WorkflowEngine.Tests.Infrastructure;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>
/// The admin workflow conversion on a real Postgres (skipped unless <c>REELBOLT_TEST_PG</c> is set): the "already converted" lookup reads the jsonb
/// audit column in SQL, a deleted copy no longer blocks, and two concurrent confirmed applies of one source make one copy.
/// </summary>
[Collection("Postgres")]
public class WorkflowConversionPostgresTests
{
    private sealed class Admin : ICurrentUser
    {
        public Guid UserId { get; } = Guid.NewGuid();
        public string Email => "admin@example.test";
        public bool IsAuthenticated => true;
        public Guid? OrganizationId => null;
        public ReelBolt.Shared.Tenancy.OrganizationRole? OrgRole => null;
        public bool IsPlatformAdmin => true;
    }

    private static IConfiguration On() =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [NewEngine.EnabledKey] = "true" }).Build();

    private sealed class Db(string name, string connection) : IAsyncDisposable
    {
        private readonly DbContextOptions<InferenceApiDbContext> _options = new DbContextOptionsBuilder<InferenceApiDbContext>().UseNpgsql(connection).Options;

        public static async Task<Db> CreateAsync()
        {
            string baseConnection = PostgresTestEnvironment.BaseConnectionString()!;
            string name = "reelbolt_wfconv_test_" + Guid.NewGuid().ToString("N")[..12];
            await using NpgsqlDataSource admin = PostgresTestEnvironment.CreateAdminDataSource(baseConnection);
            await using (NpgsqlCommand create = admin.CreateCommand($"CREATE DATABASE {name}"))
                await create.ExecuteNonQueryAsync();
            Db db = new(name, PostgresTestEnvironment.ForDatabase(baseConnection, name, 30));
            await using InferenceApiDbContext ctx = new(db._options);
            await ctx.Database.MigrateAsync();
            await using ReelBolt.WorkflowEngine.Data.WorkflowEngineDbContext engine = new(new DbContextOptionsBuilder<ReelBolt.WorkflowEngine.Data.WorkflowEngineDbContext>().UseNpgsql(PostgresTestEnvironment.ForDatabase(baseConnection, name, 30)).Options);
            await engine.Database.MigrateAsync();
            return db;
        }

        public InferenceApiDbContext Context() => new(_options);

        /// <summary>A saved workflow of a covered recipe plus the built-in render agent; foreign keys are not checked for the seed.</summary>
        public async Task<Guid> SeedAsync()
        {
            string key = NewEngine.CoveredKeys.First();
            Guid id = Guid.NewGuid();
            await using InferenceApiDbContext ctx = Context();
            await ctx.Database.OpenConnectionAsync();
            await ctx.Database.ExecuteSqlRawAsync("SET session_replication_role = replica");
            Guid agent = await ctx.AgentDefinitions.IgnoreQueryFilters().Where(a => a.IsBuiltIn && a.AgentType == AgentType.VideoTransform).Select(a => a.Id).FirstOrDefaultAsync();
            if (agent == Guid.Empty)
            {
                agent = Guid.NewGuid();
                ctx.AgentDefinitions.Add(new AgentDefinition { Id = agent, Name = "Render", IsBuiltIn = true, AgentType = AgentType.VideoTransform });
            }

            Guid project = Guid.NewGuid();
            ctx.Projects.Add(new Project { Id = project, Name = "P", OwnerId = Guid.NewGuid(), OrganizationId = Guid.NewGuid() });
            ctx.WorkflowDefinitions.Add(new WorkflowDefinition { Id = id, ProjectId = project, Name = "Saved", TemplateKey = key, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
            ctx.WorkflowSteps.AddRange(WorkflowTemplateCatalog.GetByKey(key)!.Steps.Select((s, i) => new WorkflowStep
            {
                Id = Guid.NewGuid(),
                WorkflowDefinitionId = id,
                AgentDefinitionId = agent,
                StepOrder = i + 1,
                StepType = s.StepType,
                Label = s.Label,
                VideoCompileConfigJson = s.VideoCompileConfigJson,
                TimelineRenderConfigJson = s.TimelineRenderConfigJson,
            }));
            await ctx.SaveChangesAsync();
            return id;
        }

        public async ValueTask DisposeAsync()
        {
            NpgsqlConnection.ClearAllPools();
            string baseConnection = PostgresTestEnvironment.BaseConnectionString()!;
            await using NpgsqlDataSource cleanup = PostgresTestEnvironment.CreateAdminDataSource(baseConnection);
            await using NpgsqlCommand drop = cleanup.CreateCommand($"DROP DATABASE IF EXISTS {name} WITH (FORCE)");
            await drop.ExecuteNonQueryAsync();
        }
    }

    private static async Task<WorkflowConversionOutcome> ApplyAsync(Db db, Guid id)
    {
        await using InferenceApiDbContext ctx = db.Context();
        WorkflowConversionReportController controller = new(ctx, new Admin(), On());
        return (await controller.Apply(new([id], Confirm: true), default)).Value!.Outcomes.Single();
    }

    [PostgresFact]
    [Trait("Category", "Postgres")]
    public async Task A_first_apply_converts_and_a_second_is_refused_naming_the_copy()
    {
        await using Db db = await Db.CreateAsync();
        Guid id = await db.SeedAsync();

        WorkflowConversionOutcome first = await ApplyAsync(db, id);
        WorkflowConversionOutcome second = await ApplyAsync(db, id);

        first.Outcome.Should().Be("converted");
        second.Outcome.Should().Be("refused");
        second.Code.Should().Be(WorkflowConversionReportController.AlreadyConvertedCode);
        second.NewWorkflowDefinitionId.Should().Be(first.NewWorkflowDefinitionId!.Value);
        await using InferenceApiDbContext ctx = db.Context();
        (await ctx.WorkflowDefinitions.IgnoreQueryFilters().CountAsync()).Should().Be(2);
    }

    [PostgresFact]
    [Trait("Category", "Postgres")]
    public async Task A_deleted_copy_does_not_block_a_new_conversion()
    {
        await using Db db = await Db.CreateAsync();
        Guid id = await db.SeedAsync();
        WorkflowConversionOutcome first = await ApplyAsync(db, id);
        await using (InferenceApiDbContext ctx = db.Context())
        {
            await ctx.WorkflowSteps.IgnoreQueryFilters().Where(s => s.WorkflowDefinitionId == first.NewWorkflowDefinitionId).ExecuteDeleteAsync();
            await ctx.WorkflowDefinitions.IgnoreQueryFilters().Where(w => w.Id == first.NewWorkflowDefinitionId).ExecuteDeleteAsync();
        }

        WorkflowConversionOutcome again = await ApplyAsync(db, id);

        again.Outcome.Should().Be("converted");
        again.NewWorkflowDefinitionId.Should().NotBe(first.NewWorkflowDefinitionId!.Value);
    }

    [PostgresFact]
    [Trait("Category", "Postgres")]
    public async Task Two_concurrent_confirmed_applies_of_one_source_make_one_copy()
    {
        await using Db db = await Db.CreateAsync();
        Guid id = await db.SeedAsync();

        WorkflowConversionOutcome[] results = await Task.WhenAll(ApplyAsync(db, id), ApplyAsync(db, id), ApplyAsync(db, id));

        results.Count(r => r.Outcome == "converted").Should().Be(1);
        results.Where(r => r.Outcome != "converted").Should().OnlyContain(r => r.Code == WorkflowConversionReportController.AlreadyConvertedCode);
        await using InferenceApiDbContext ctx = db.Context();
        (await ctx.WorkflowDefinitions.IgnoreQueryFilters().CountAsync()).Should().Be(2);
        (await ctx.AdminAuditEvents.CountAsync()).Should().Be(1);
    }
}
