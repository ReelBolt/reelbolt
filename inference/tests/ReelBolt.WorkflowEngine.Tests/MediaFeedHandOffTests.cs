#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.Apps;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Data;
using ReelBolt.WorkflowEngine.Execution;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.Timeline;
using ReelBolt.WorkflowEngine.Services.Video.TimelineRender;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

public sealed class MediaFeedHandOffTests
{
    private static (IServiceScopeFactory Scopes, string Database) Scopes()
    {
        string name = Guid.NewGuid().ToString();
        ServiceCollection services = new();
        services.AddDbContext<WorkflowEngineDbContext>(o => o.UseInMemoryDatabase(name));
        return (services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), name);
    }

    private static async Task<Guid> SeedResultAsync(IServiceScopeFactory scopes, Guid executionId, WorkflowStep step, StepStatus status, string? key, DateTime? supersededAt = null)
    {
        using IServiceScope scope = scopes.CreateScope();
        WorkflowEngineDbContext db = scope.ServiceProvider.GetRequiredService<WorkflowEngineDbContext>();
        WorkflowStepResult result = new()
        {
            Id = Guid.NewGuid(),
            WorkflowExecutionId = executionId,
            WorkflowStepId = step.Id,
            Status = status,
            OutputStorageKey = key,
            SupersededAt = supersededAt,
            ExecutedAt = DateTime.UtcNow
        };
        db.WorkflowStepResults.Add(result);
        await db.SaveChangesAsync();
        return result.Id;
    }

    private static WorkflowStep Step(int order, StepType type) => new() { Id = Guid.NewGuid(), StepOrder = order, StepType = type, WorkflowDefinitionId = Guid.NewGuid() };

    [Theory]
    [InlineData(StepType.VideoEnhance)]
    [InlineData(StepType.AudioCleanup)]
    public async Task A_source_that_is_a_media_steps_output_is_mapped_to_that_steps_result_in_this_run(StepType media)
    {
        (IServiceScopeFactory scopes, _) = Scopes();
        Guid executionId = Guid.NewGuid();
        WorkflowStep producer = Step(1, media);
        Guid resultId = await SeedResultAsync(scopes, executionId, producer, StepStatus.Completed, "projects/p/outputFiles/x/enhanced.mp4");
        await SeedResultAsync(scopes, executionId, producer, StepStatus.Completed, "projects/p/outputFiles/x/old.mp4", supersededAt: DateTime.UtcNow);
        List<StepOutputHistoryEntry> history = [new(1, "media", "{}", "projects/p/outputFiles/x/enhanced.mp4")];

        Guid?[] byStepOutput = await VideoAnalyzeStepExecutor.MediaFeedStepResultsAsync(
            scopes, executionId, [producer, Step(2, StepType.VideoAnalyze)], history,
            [new VideoSourceRef(VideoSourceKind.StepOutput, StepOrder: 1)], CancellationToken.None);
        Guid?[] byPrevious = await VideoAnalyzeStepExecutor.MediaFeedStepResultsAsync(
            scopes, executionId, [producer, Step(2, StepType.VideoAnalyze)], history,
            [new VideoSourceRef(VideoSourceKind.PreviousStepOutput)], CancellationToken.None);

        byStepOutput.Should().Equal(resultId);
        byPrevious.Should().Equal(resultId);
    }

    [Fact]
    public async Task A_source_that_is_not_a_media_steps_output_or_has_no_finished_result_stays_unmapped()
    {
        (IServiceScopeFactory scopes, _) = Scopes();
        Guid executionId = Guid.NewGuid();
        WorkflowStep enhance = Step(1, StepType.VideoEnhance);
        WorkflowStep generate = Step(2, StepType.VideoGenerate);
        await SeedResultAsync(scopes, executionId, enhance, StepStatus.Failed, "projects/p/outputFiles/x/bad.mp4");
        await SeedResultAsync(scopes, executionId, generate, StepStatus.Completed, "projects/p/outputFiles/x/take.mp4");
        List<StepOutputHistoryEntry> history = [new(1, "e", "{}", "k1"), new(2, "g", "{}", "k2")];

        Guid?[] mapped = await VideoAnalyzeStepExecutor.MediaFeedStepResultsAsync(
            scopes, executionId, [enhance, generate], history,
            [
                new VideoSourceRef(VideoSourceKind.StepOutput, StepOrder: 1),
                new VideoSourceRef(VideoSourceKind.StepOutput, StepOrder: 2),
                new VideoSourceRef(VideoSourceKind.ProjectFile, ProjectFileId: Guid.NewGuid())
            ], CancellationToken.None);

        mapped.Should().OnlyContain(m => m == null);
    }

    [Fact]
    public void A_recipe_with_a_media_step_beside_its_compile_converts_and_keeps_the_media_step_before_the_analysis()
    {
        Guid definition = Guid.NewGuid();
        WorkflowStep S(int order, StepType type, string? config = null) => new()
        {
            Id = Guid.NewGuid(),
            WorkflowDefinitionId = definition,
            AgentDefinitionId = Guid.NewGuid(),
            StepOrder = order,
            StepType = type,
            PlanConfigJson = config
        };
        List<WorkflowStep> steps = [S(1, StepType.VideoEnhance), S(2, StepType.VideoAnalyze), S(3, StepType.VideoCompile, "{}")];

        NewEngine.CheckStart(false, null, steps).Should().BeNull();
        NewEngine.Apply(NewEngine.Assess(null, steps), steps, Guid.NewGuid()).Should().BeTrue();

        steps.Select(s => s.StepType).Should().Equal(
            StepType.VideoEnhance, StepType.VideoAnalyze, StepType.ResolveRunTimeline, StepType.ResolveRunTimeline, StepType.TimelineRender);
    }
}

public partial class RunTimelineFormatTests
{

}
