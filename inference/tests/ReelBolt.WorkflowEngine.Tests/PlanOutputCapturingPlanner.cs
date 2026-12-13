#nullable enable
using System;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.DependencyInjection;
using ReelBolt.WorkflowEngine.Execution;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Storage;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.Shared.Data.Models;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>A planner that hands the plan facts of a completed run to a test as a detached JSON element.</summary>
internal sealed class PlanOutputCapturingPlanner(
    Action<JsonElement>? planCaptured, IVideoToolRunner toolRunner, IMediaProbe mediaProbe, IProjectFileWorkspace workspace,
    IServiceScopeFactory scopeFactory, IOptions<VideoEditingOptions> options, ILogger<RunTimelinePlanner> logger)
    : RunTimelinePlanner(toolRunner, mediaProbe, workspace, scopeFactory, options, logger)
{
    public override async Task<StepExecutionResult> PlanAsync(StepExecutionContext context)
    {
        StepExecutionResult result = await base.PlanAsync(context);
        if (planCaptured is not null && result.Status == StepStatus.Completed)
            planCaptured(JsonDocument.Parse(result.Output).RootElement.Clone());
        return result;
    }
}
