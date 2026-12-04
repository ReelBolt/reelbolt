using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Data.OutputSchemas;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.VideoEvents;
using ReelBolt.WorkflowEngine.Agents;
using ReelBolt.WorkflowEngine.Execution;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>A receipt run's reads carry a program order across shots and phrases, and a keep span that runs backwards gets one retry.</summary>
public class ReceiptSpanOrderTests
{
    // s7 starts at 54.5; t130 ends at 54.3, so the span s7 -> t130 is inverted. t131 comes after s7.
    private static VideoAnalysisArtifact Artifact()
    {
        VideoAnalysisMedia media = new(40, 30, 1, 1920, 1080, "h264", "aac");
        List<VideoAnalysisShot> shots = [new("s6", 40, 54.5), new("s7", 54.5, 60)];
        List<VideoAnalysisSegment> segs =
        [
            new("t129", null, 53, 54, "one"),
            new("t130", null, 54, 54.3, "two"),
            new("t131", null, 55, 56, "three")
        ];
        return new VideoAnalysisArtifact(2, media, shots, [], segs, [],
            [.. shots.Select(s => s.Id).Concat(segs.Select(s => s.Id))],
            new VideoAnalysisProvenance(VideoTranscriptionMode.Off, false, false));
    }

    private static string Decision(string from, string to) =>
        JsonSerializer.Serialize(new VideoEditDecisionOutput { Keep = [new VideoEditKeepSpan { FromId = from, ToId = to }] },
            new JsonSerializerOptions(JsonSerializerDefaults.Web));

    private static StepExecutionContext Context(IReadOnlyList<StepOutputHistoryEntry>? history = null, string? userRequest = null)
    {
        var step = new WorkflowStep { Id = Guid.NewGuid(), StepOrder = 3, StepType = StepType.Agent };
        return new StepExecutionContext
        {
            Execution = new WorkflowExecution { Id = Guid.NewGuid(), ProjectId = Guid.NewGuid() },
            Step = step,
            AllSteps = [step],
            AccumulatedOutput = string.Empty,
            StepOutputHistory = history ?? [],
            UserRequest = userRequest,
            CurrentStepIndex = 0,
            IterationCount = 0,
            CorrelationId = "test",
            CancellationToken = CancellationToken.None
        };
    }

    [Fact]
    public void Program_order_interleaves_shots_and_phrases_by_time()
    {
        IReadOnlyDictionary<string, int> order = VideoAnalysisReader.ProgramOrder(Artifact());
        order["t130"].Should().BeLessThan(order["s7"]);
        order["s7"].Should().BeLessThan(order["t131"]);
    }

    [Fact]
    public void A_receipt_answer_gets_an_order_on_each_shot_and_phrase()
    {
        string shots = VideoAnalysisReader.ApplyOrder("{\"shots\":[{\"id\":\"s7\"}]}", Artifact());
        string phrases = VideoAnalysisReader.ApplyOrder("{\"phrases\":[{\"ids\":\"t130-t131\",\"text\":\"x\"}]}", Artifact());
        IReadOnlyDictionary<string, int> order = VideoAnalysisReader.ProgramOrder(Artifact());
        JsonNode.Parse(shots)!["shots"]![0]!["order"]!.GetValue<int>().Should().Be(order["s7"]);
        JsonNode.Parse(phrases)!["phrases"]![0]!["order"]!.GetValue<int>().Should().Be(order["t130"]);
        VideoAnalysisReader.ApplyOrder("{\"sections\":[]}", Artifact()).Should().Be("{\"sections\":[]}");
    }

    [Fact]
    public async Task An_inverted_span_in_a_receipt_run_is_retried_once_and_the_ordered_answer_kept()
    {
        var prompts = new List<string>();
        var agent = new Mock<IReelBoltAgent>();
        agent.Setup(a => a.RunAsync(Moq.Capture.In(prompts), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AgentRunResult { Output = Decision("t130", "t131"), Success = true });
        AgentRunResult first = new() { Output = Decision("s7", "t130"), Success = true };

        AgentRunResult result = await VideoStoryEditorInterleaveEnforcer.EnforceReceiptOrderAsync(
            Context(), agent.Object, "input", first, NullLogger.Instance, () => Task.FromResult<(VideoAnalysisArtifact?, bool)>((Artifact(), true)));

        prompts.Should().ContainSingle().Which.Should().Contain("'t130' comes BEFORE 's7'").And.NotMatchRegex("\\d+\\.\\d{3}");
        result.Output.Should().Contain("t131");
    }

    [Fact]
    public async Task A_retry_that_is_still_inverted_keeps_the_original()
    {
        var agent = new Mock<IReelBoltAgent>();
        agent.Setup(a => a.RunAsync(It.IsAny<string>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AgentRunResult { Output = Decision("s7", "t129"), Success = true });
        AgentRunResult first = new() { Output = Decision("s7", "t130"), Success = true };

        AgentRunResult result = await VideoStoryEditorInterleaveEnforcer.EnforceReceiptOrderAsync(
            Context(), agent.Object, "input", first, NullLogger.Instance, () => Task.FromResult<(VideoAnalysisArtifact?, bool)>((Artifact(), true)));

        agent.Verify(a => a.RunAsync(It.IsAny<string>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()), Times.Once);
        result.Output.Should().Be(first.Output);
    }

    [Fact]
    public async Task An_inverted_span_in_a_full_run_is_retried_once_and_names_both_ids()
    {
        var prompts = new List<string>();
        var agent = new Mock<IReelBoltAgent>();
        agent.Setup(a => a.RunAsync(Moq.Capture.In(prompts), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AgentRunResult { Output = Decision("t130", "t131"), Success = true });
        AgentRunResult first = new() { Output = Decision("s7", "t130"), Success = true };

        AgentRunResult result = await VideoStoryEditorInterleaveEnforcer.EnforceReceiptOrderAsync(
            Context(), agent.Object, "input", first, NullLogger.Instance, () => Task.FromResult<(VideoAnalysisArtifact?, bool)>((Artifact(), false)));

        prompts.Should().ContainSingle().Which.Should().Contain("'s7'").And.Contain("'t130'");
        result.Output.Should().Contain("t131");
    }

    [Theory]
    [InlineData(true, "s6", "s7")]
    [InlineData(false, "s6", "s7")]
    public async Task An_ordered_span_is_untouched_with_no_retry(bool isReceipt, string from, string to)
    {
        var agent = new Mock<IReelBoltAgent>(MockBehavior.Strict);
        AgentRunResult first = new() { Output = Decision(from, to), Success = true };

        AgentRunResult result = await VideoStoryEditorInterleaveEnforcer.EnforceReceiptOrderAsync(
            Context(), agent.Object, "input", first, NullLogger.Instance, () => Task.FromResult<(VideoAnalysisArtifact?, bool)>((Artifact(), isReceipt)));

        result.Should().BeSameAs(first);
    }

    private static StepExecutionContext ContextWithView() =>
        Context([new StepOutputHistoryEntry(1, "Analyze", InterleaveFixtures.StagingViewJson())], InterleaveFixtures.StagingBrief);

    [Fact]
    public async Task A_kept_order_retry_goes_through_the_interleave_guard_and_carries_its_node()
    {
        var agent = new Mock<IReelBoltAgent>();
        agent.Setup(a => a.RunAsync(It.IsAny<string>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AgentRunResult { Output = Decision("t130", "t131"), Success = true });
        AgentRunResult first = new() { Output = Decision("s7", "t130"), Success = true };

        AgentRunResult result = await VideoStoryEditorInterleaveEnforcer.EnforceStoryEditorAsync(
            ContextWithView(), agent.Object, "input", first, NullLogger.Instance, () => Task.FromResult<(VideoAnalysisArtifact?, bool)>((Artifact(), true)));

        JsonNode.Parse(result.Output)!["interleave"].Should().NotBeNull("the kept retry was judged by the interleave guard");
        JsonNode.Parse(result.Output)!["keep"]![0]!["toId"]!.GetValue<string>().Should().Be("t131");
    }

    // The staging view offers s0..s42; here they are one source, 1.5s each, so s10 -> s6 runs backwards.
    private static VideoAnalysisArtifact StagingArtifact()
    {
        VideoAnalysisMedia media = new(40, 30, 1, 1920, 1080, "h264", "aac");
        List<VideoAnalysisShot> shots = [.. Enumerable.Range(0, 43).Select(i => new VideoAnalysisShot($"s{i}", i * 1.5, (i + 1) * 1.5))];
        return new VideoAnalysisArtifact(2, media, shots, [], [], [], [.. shots.Select(s => s.Id)],
            new VideoAnalysisProvenance(VideoTranscriptionMode.Off, false, false));
    }

    private static string Spans(params (string From, string To)[] spans) =>
        JsonSerializer.Serialize(
            new VideoEditDecisionOutput { Keep = [.. spans.Select(x => new VideoEditKeepSpan { FromId = x.From, ToId = x.To })] },
            new JsonSerializerOptions(JsonSerializerDefaults.Web));

    private sealed class CollectingLogger : Microsoft.Extensions.Logging.ILogger
    {
        public List<string> Warnings { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == Microsoft.Extensions.Logging.LogLevel.Warning)
                Warnings.Add(formatter(state, exception));
        }
    }

    [Fact]
    public async Task A_backwards_span_brought_back_by_the_interleave_retry_is_accepted_with_exactly_one_retry_and_one_analysis_read()
    {
        var prompts = new List<string>();
        var agent = new Mock<IReelBoltAgent>();
        // The guard's retry uses both sources (so the guard is satisfied) but its third span, s10 -> s6, runs backwards.
        agent.Setup(a => a.RunAsync(Moq.Capture.In(prompts), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AgentRunResult { Output = Spans(("s0", "s5"), ("s18", "s18"), ("s10", "s6")), Success = true });
        // The first decision is in order (so the order step leaves it) but keeps only the composition, which the guard refuses.
        AgentRunResult first = new() { Output = Spans(("s0", "s17")), Success = true };
        var logger = new CollectingLogger();
        int reads = 0;

        AgentRunResult result = await VideoStoryEditorInterleaveEnforcer.EnforceStoryEditorAsync(
            ContextWithView(), agent.Object, "input", first, logger,
            () =>
            {
                reads++;
                return Task.FromResult<(VideoAnalysisArtifact?, bool)>((StagingArtifact(), true));
            });

        agent.Verify(a => a.RunAsync(It.IsAny<string>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()), Times.Once);
        prompts.Should().ContainSingle().Which.Should().Contain("Interleave check (one retry)");
        JsonNode output = JsonNode.Parse(result.Output)!;
        output["keep"]!.AsArray().Should().HaveCount(3, "the guard's retry was kept, backwards span and all");
        output["interleave"]!["retried"]!.GetValue<bool>().Should().BeTrue();
        logger.Warnings.Should().ContainSingle().Which.Should().Contain("still has a backwards keep span");
        reads.Should().Be(1, "the second order check reuses the analysis the first one loaded");
        result.Success.Should().BeTrue();
    }
}
