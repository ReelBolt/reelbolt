#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Npgsql;
using ReelBolt.Inference.Api.Controllers;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Projects;
using ReelBolt.Shared.Auth;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Tenancy;
using ReelBolt.WorkflowEngine.Data;
using ReelBolt.WorkflowEngine.Tests.Agents;
using ReelBolt.WorkflowEngine.Tests.Infrastructure;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Uploads;

[Collection("Postgres")]
[Trait("Category", "Postgres")]
public sealed class SampleProjectPostgresTests
{
    private sealed class User(Guid id, Guid organizationId) : ICurrentUser
    {
        public Guid UserId { get; } = id;
        public string Email => "u@example.com";
        public bool IsAuthenticated => true;
        public bool IsPlatformAdmin => false;
        public Guid? OrganizationId { get; } = organizationId;
        public OrganizationRole? OrgRole { get; } = OrganizationRole.Owner;
        public bool EmailVerified => true;
    }

    private sealed class World : IAsyncDisposable
    {
        private readonly NpgsqlDataSource _admin;
        private readonly string _name;
        private readonly DbContextOptions<InferenceApiDbContext> _options;

        private World(NpgsqlDataSource admin, string name, DbContextOptions<InferenceApiDbContext> options, Guid userId, Guid organizationId)
        {
            _admin = admin;
            _name = name;
            _options = options;
            UserId = userId;
            OrganizationId = organizationId;
        }

        public Guid UserId { get; }

        public Guid OrganizationId { get; }

        public ImportObjectStore Storage { get; } = new();

        public static async Task<World?> CreateAsync()
        {
            string? baseConnection = PostgresTestEnvironment.BaseConnectionString();
            if (string.IsNullOrWhiteSpace(baseConnection))
            {
                return null;
            }

            string name = "reelbolt_sampleproject_test_" + Guid.NewGuid().ToString("N")[..12];
            NpgsqlDataSource admin = PostgresTestEnvironment.CreateAdminDataSource(baseConnection);
            await using (NpgsqlCommand create = admin.CreateCommand($"CREATE DATABASE {name}"))
            {
                await create.ExecuteNonQueryAsync();
            }

            string connection = PostgresTestEnvironment.ForDatabase(baseConnection, name);
            DbContextOptions<InferenceApiDbContext> options = new DbContextOptionsBuilder<InferenceApiDbContext>().UseNpgsql(connection).Options;
            await using (InferenceApiDbContext setup = new(options))
            {
                await setup.GetService<IMigrator>().MigrateAsync();
            }

            await using (WorkflowEngineDbContext engine = new(new DbContextOptionsBuilder<WorkflowEngineDbContext>().UseNpgsql(connection).Options))
            {
                await engine.GetService<IMigrator>().MigrateAsync();
            }

            Guid userId = Guid.NewGuid();
            Guid organizationId = Guid.NewGuid();
            await using (InferenceApiDbContext seed = new(options))
            {
                seed.ApplicationUsers.Add(new ApplicationUser
                {
                    Id = userId,
                    Email = $"u-{userId:N}@example.test",
                    DisplayName = "u",
                    CreatedAt = DateTime.UtcNow,
                    EmailVerifiedAt = DateTime.UtcNow,
                });
                seed.Organizations.Add(new Organization
                {
                    Id = organizationId,
                    Name = "o",
                    Slug = "o-" + organizationId.ToString("N"),
                    Kind = OrganizationKind.Team,
                    CreatedByUserId = userId,
                });
                seed.OrganizationMemberships.Add(new OrganizationMembership { OrganizationId = organizationId, UserId = userId, Role = OrganizationRole.Owner });
                await seed.SaveChangesAsync();
            }

            return new World(admin, name, options, userId, organizationId);
        }

        public InferenceApiDbContext NewDb() => new(_options);

        public SampleProjectController NewController(InferenceApiDbContext db)
        {
            User user = new(UserId, OrganizationId);
            IConfiguration configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["OpenBeta:Enabled"] = "true" })
                .Build();
            return new SampleProjectController(
                db, user, TestTenancy.Access(db, user),
                new ProjectCreationService(db, user, AssistantToolTestFactory.TemplateProvisioning(db)),
                Storage, configuration);
        }

        public async ValueTask DisposeAsync()
        {
            NpgsqlConnection.ClearAllPools();
            await using (NpgsqlCommand drop = _admin.CreateCommand($"DROP DATABASE IF EXISTS {_name} WITH (FORCE)"))
            {
                await drop.ExecuteNonQueryAsync();
            }

            await _admin.DisposeAsync();
        }
    }

    [PostgresFact]
    public async Task Concurrent_first_calls_for_one_organization_create_exactly_one_sample_project()
    {
        await using World? world = await World.CreateAsync();
        if (world is null)
        {
            return;
        }

        InferenceApiDbContext[] contexts = Enumerable.Range(0, 4).Select(_ => world.NewDb()).ToArray();

        ActionResult<SampleProjectResponse>[] results = await Task.WhenAll(
            contexts.Select(c => Task.Run(() => world.NewController(c).Create(CancellationToken.None))));

        SampleProjectResponse[] bodies = results.Select(r => (SampleProjectResponse)((ObjectResult)r.Result!).Value!).ToArray();
        bodies.Select(b => b.ProjectId).Distinct().Should().HaveCount(1);
        bodies.Count(b => b.Created).Should().Be(1);
        await using InferenceApiDbContext check = world.NewDb();
        (await check.Projects.CountAsync(p => p.OrganizationId == world.OrganizationId)).Should().Be(1);
        (await check.ProjectFiles.CountAsync(f => f.SourceKind == "sample_project")).Should().Be(2);
        world.Storage.Objects.Should().HaveCount(2);
        foreach (InferenceApiDbContext context in contexts)
        {
            await context.DisposeAsync();
        }
    }

    [PostgresFact]
    public async Task A_failed_upload_rolls_back_the_project_and_file_rows_and_deletes_the_stored_blobs()
    {
        await using World? world = await World.CreateAsync();
        if (world is null)
        {
            return;
        }

        world.Storage.FailUploadNumber = 2;
        await using InferenceApiDbContext db = world.NewDb();

        Func<Task> act = () => world.NewController(db).Create(CancellationToken.None);

        await act.Should().ThrowAsync<System.IO.IOException>();
        await using InferenceApiDbContext check = world.NewDb();
        (await check.Projects.CountAsync(p => p.OrganizationId == world.OrganizationId)).Should().Be(0);
        (await check.ProjectFiles.CountAsync()).Should().Be(0);
        world.Storage.Uploads.Should().HaveCount(1);
        world.Storage.DeletedKeys.Should().BeEquivalentTo(world.Storage.Uploads.Select(u => u.Key));
        world.Storage.Objects.Should().BeEmpty();
    }
}
