#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Execution;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Video;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>eventMoves through the whole compile: off = the same graph, on = zoompan at the event, drop reasons, a real 3 s render.</summary>
public partial class RunTimelineFormatTests
{
    private static VideoAnalysisArtifact WithEvents(VideoAnalysisArtifact a, params (string Id, double Sec)[] events) => a with
    {
        Events = events.Select(e => new VideoAnalysisRenderEvent(e.Id, "event", "event", (int)Math.Round(e.Sec * 30), e.Sec, 0, null, "Flash", "local", 0.9, null)).ToList(),
        OfferedEventIds = events.Select(e => e.Id).ToList()
    };

    [Fact]
    public async Task Event_moves_on_a_stream_copy_are_a_config_error()
    {
        var fixture = new PlanFixture(WithEvents(SingleSourceArtifact(10.0), ("e0", 4.0)))
        {
            Config = c => c with { Mode = RunTimelineMode.StreamCopy, AllowKeyframeSnapping = true, EventMoves = [new EventMoveRequest("e0")] }
        };

        StepExecutionResult result = await fixture.RunAsync(BuildDecisionJson("s0"));

        result.Status.Should().Be(StepStatus.Failed);
        ErrorCode(result).Should().Be("EVENT_MOVES_REQUIRE_REENCODE");
    }

}
