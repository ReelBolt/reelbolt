using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using ReelBolt.Shared.Briefs;
using ReelBolt.Shared.Data.Models;
using ReelBolt.WorkflowEngine.Data;
using ReelBolt.WorkflowEngine.Execution.Snapshots;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Workflows;

public sealed class TimelinePinsSnapshotTests
{
    private static async Task<(ExecutionRunPlan Plan, WorkflowStep Saved)> RunAsync(StoredRunBrief? brief, Guid timeline)
    {
        WorkflowEngineDbContext db = new(new DbContextOptionsBuilder<WorkflowEngineDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        Guid projectId = Guid.NewGuid(), workflowId = Guid.NewGuid(), executionId = Guid.NewGuid();
        WorkflowStep saved = new()
        {
            Id = Guid.NewGuid(),
            WorkflowDefinitionId = workflowId,
            StepOrder = 1,
            StepType = StepType.VideoAnalyze,
            VideoAnalyzeConfigJson = "{\"source\":{\"kind\":\"TimelineRange\",\"timelineId\":\"" + timeline + "\"}}"
        };
        db.WorkflowDefinitions.Add(new WorkflowDefinition
        {
            Id = workflowId,
            ProjectId = projectId,
            Name = "w",
            Kind = WorkflowDefinitionKind.Standard,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
            Steps = [saved]
        });
        db.WorkflowExecutions.Add(new WorkflowExecution
        {
            Id = executionId,
            ProjectId = projectId,
            OrganizationId = Guid.NewGuid(),
            WorkflowDefinitionId = workflowId,
            Status = ExecutionStatus.Running,
            RunBriefJson = brief is null ? null : RunBriefJson.Serialize(brief)
        });
        await db.SaveChangesAsync();
        WorkflowExecution run = await db.WorkflowExecutions.Include(e => e.WorkflowDefinition).ThenInclude(w => w.Steps).SingleAsync(e => e.Id == executionId);
        return (await ExecutionSnapshotter.PrepareAsync(db, run, CancellationToken.None), saved);
    }

    [Fact]
    public async Task The_snapshot_carries_the_stored_pins_and_the_saved_step_does_not()
    {
        Guid timeline = Guid.NewGuid();
        var (plan, saved) = await RunAsync(new StoredRunBrief(TimelinePins: [new TimelinePin(1, 0, timeline, 6, 30, 90)]), timeline);

        JsonElement source = JsonDocument.Parse(plan.Steps.Single().VideoAnalyzeConfigJson!).RootElement.GetProperty("source");
        source.GetProperty("timelineRevision").GetInt32().Should().Be(6);
        source.GetProperty("timelineInFrame").GetInt64().Should().Be(30);
        source.GetProperty("timelineOutFrame").GetInt64().Should().Be(90);
        saved.VideoAnalyzeConfigJson.Should().NotContain("timelineRevision");
    }

    [Fact]
    public async Task A_run_without_pins_snapshots_the_config_byte_for_byte()
    {
        var (plan, saved) = await RunAsync(null, Guid.NewGuid());

        plan.Steps.Single().VideoAnalyzeConfigJson.Should().Be(saved.VideoAnalyzeConfigJson);
    }
}
