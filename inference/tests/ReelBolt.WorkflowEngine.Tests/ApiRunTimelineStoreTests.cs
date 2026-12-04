#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Data.RunTimelines;
using ReelBolt.Inference.Api.Services.Editing;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows.RunTimeline;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

public class ApiRunTimelineStoreTests
{
    private sealed class Fixture
    {
        public required InferenceApiDbContext Db { get; init; }
        public required Project Project { get; init; }
        public required WorkflowExecution Execution { get; init; }
    }

    private static async Task<Fixture> ArrangeAsync(DateTime? quarantineMarker = null, DateTime? outputHold = null)
    {
        InferenceApiDbContext db = new(new DbContextOptionsBuilder<InferenceApiDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        Guid owner = Guid.NewGuid();
        Project project = new()
        {
            Id = Guid.NewGuid(),
            Name = "P",
            OwnerId = owner,
            OrganizationId = TestTenancy.OrgOf(owner),
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
            ContentQuarantinedAt = quarantineMarker,
            CsamOutputHoldAt = outputHold
        };
        WorkflowExecution exec = new()
        {
            Id = Guid.NewGuid(),
            WorkflowDefinitionId = Guid.NewGuid(),
            ProjectId = project.Id,
            FirstStartedAt = DateTime.UtcNow.AddHours(-1)
        };
        db.Projects.Add(project);
        db.WorkflowExecutions.Add(exec);
        db.RunTimelines.Add(new ApiRunTimelineRow
        {
            ExecutionId = exec.Id,
            ProjectId = project.Id,
            Revision = 3,
            CompilerRevision = 1,
            DocumentJson = "{}"
        });
        await db.SaveChangesAsync();
        return new Fixture { Db = db, Project = project, Execution = exec };
    }

    [Fact]
    public async Task GetHead_Unheld_ReturnsTheHead()
    {
        Fixture f = await ArrangeAsync();

        RunTimelineHead? head = await new ApiRunTimelineStore(f.Db).GetHeadAsync(f.Execution.Id, CancellationToken.None);

        head.Should().NotBeNull();
        head!.Revision.Should().Be(3);
    }

    [Fact]
    public async Task GetHead_RunStartedAfterTheMarkers_ReturnsTheHead()
    {
        Fixture f = await ArrangeAsync(quarantineMarker: DateTime.UtcNow.AddHours(-2), outputHold: DateTime.UtcNow.AddHours(-2));

        (await new ApiRunTimelineStore(f.Db).GetHeadAsync(f.Execution.Id, CancellationToken.None)).Should().NotBeNull();
    }

    [Fact]
    public async Task GetHead_RunPredatingTheQuarantineMarker_IsHeld()
    {
        Fixture f = await ArrangeAsync(quarantineMarker: DateTime.UtcNow);

        (await new ApiRunTimelineStore(f.Db).GetHeadAsync(f.Execution.Id, CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task GetHead_RunUnderTheOutputHold_IsHeld()
    {
        Fixture f = await ArrangeAsync(outputHold: DateTime.UtcNow);

        (await new ApiRunTimelineStore(f.Db).GetHeadAsync(f.Execution.Id, CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task GetHead_UnreadableState_IsHeld()
    {
        Fixture f = await ArrangeAsync();
        ApiRunTimelineStore store = new(f.Db);
        await f.Db.DisposeAsync();

        (await store.GetHeadAsync(f.Execution.Id, CancellationToken.None)).Should().BeNull();
    }
}
