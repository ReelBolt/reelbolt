using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using ReelBolt.Inference.Api.Services.PlatformDocs;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Inference;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.Apps;
using ReelBolt.Shared.Workflows.StepOutputs;
using ReelBolt.Shared.Workflows.VideoEvents;
using ReelBolt.WorkflowEngine.Agents;
using ReelBolt.WorkflowEngine.Agents.Tools;
using ReelBolt.WorkflowEngine.Data;
using ReelBolt.WorkflowEngine.Execution;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Storage;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>QA and Security conditions on the receipt editions (PR #1517).</summary>
public class ReceiptHardeningTests
{
    private const string Receipt = "{\"receipt\":1,\"meta\":{\"receipt\":{\"sources\":[{\"durationSec\":7.5,\"subjects\":[{\"name\":\"RawName\"}]}]}}}";

    private static WorkflowStep Step(int order, AgentInputContextMode? mode, string? selected = null, string? mapping = null) => new()
    {
        Id = Guid.NewGuid(),
        WorkflowDefinitionId = Guid.NewGuid(),
        AgentDefinitionId = Guid.NewGuid(),
        StepOrder = order,
        StepType = StepType.Agent,
        AgentInputContextMode = mode,
        SelectedPriorStepOrdersJson = selected,
        InputMappingJson = mapping,
        AgentDefinition = new AgentDefinition { Id = Guid.NewGuid(), Name = "A", AgentType = AgentType.Custom, Description = "", SystemPrompt = "", IsBuiltIn = true },
        WorkflowDefinition = new WorkflowDefinition { Id = Guid.NewGuid(), Name = "t", ProjectId = Guid.NewGuid() }
    };

    private static StepExecutionContext Context(WorkflowStep step, string output, string accumulated = "") => new()
    {
        Execution = new WorkflowExecution(),
        Step = step,
        AllSteps = [step],
        AccumulatedOutput = accumulated,
        StepOutputHistory = [new StepOutputHistoryEntry(1, "Analyze", output)],
        CurrentStepIndex = 1,
        IterationCount = 0,
        CorrelationId = "t",
        CancellationToken = CancellationToken.None
    };

    // ---- 1: WithoutOffers never throws ----

    [Theory]
    [InlineData("{\"type\":\"receipt\",\"notes\":\"a\",\"notes\":\"b\"}")]
    [InlineData("{\"meta\":{\"receipt\":1,\"receipt\":2}}")]
    [InlineData("{\"meta\":{\"x\":1,\"x\":2,\"receipt\":{}}}")]
    [InlineData("\"receipt\" but not json {")]
    [InlineData("[\"receipt\"]")]
    [InlineData("{\"meta\":\"receipt\"}")]
    [InlineData("{\"meta\":{\"receipt\":")]
    public void WithoutOffers_returns_a_malformed_or_unrelated_output_as_the_same_instance(string output)
    {
        Func<string> act = () => ReceiptOffers.WithoutOffers(output);
        act.Should().NotThrow();
        ReceiptOffers.WithoutOffers(output).Should().BeSameAs(output);
    }

    [Theory]
    [InlineData(AgentInputContextMode.FullWorkflow)]
    [InlineData(AgentInputContextMode.PreviousStepOnly)]
    [InlineData(AgentInputContextMode.SelectedPriorSteps)]
    [InlineData(AgentInputContextMode.SelectedPriorStepsReceipts)]
    public void A_prior_output_with_a_repeated_key_and_the_word_receipt_reaches_the_input_in_every_mode(AgentInputContextMode mode)
    {
        const string output = "{\"type\":\"receipt\",\"notes\":\"a\",\"notes\":\"b\"}";
        WorkflowStep step = Step(2, mode, "[1]");
        Func<string> act = () => Context(step, output).BuildAgentInput();
        act.Should().NotThrow();
        StepExecutionContext context = Context(step, output);
        context.OutputForPrompt(context.StepOutputHistory[0]).Should().BeSameAs(output);
        if (mode != AgentInputContextMode.SelectedPriorStepsReceipts)
            context.BuildAgentInput().Should().Contain("\"notes\":\"b\"");
    }

    [Fact]
    public void A_custom_mapped_input_never_carries_meta_receipt()
    {
        string mapping = "{\"whole\":\"$\"}";
        WorkflowStep step = Step(2, AgentInputContextMode.CustomMappedSubset, mapping: mapping);
        string envelope = "{\"view\":{\"a\":1},\"meta\":{\"viewMode\":\"Receipt\",\"receipt\":{\"sources\":[{\"durationSec\":7.5,\"subjects\":[{\"name\":\"RawName\"}]}]}}}";
        string input = Context(step, envelope, accumulated: envelope).BuildAgentInput();
        input.Should().NotContain("RawName").And.NotContain("durationSec").And.NotContain("\"receipt\"");
        Context(Step(2, AgentInputContextMode.CustomMappedSubset, mapping: "{\"whole\":\"$\"}"), "x", accumulated: "{\"a\":1,\"a\":2,\"receipt\":1}")
            .Invoking(c => c.BuildAgentInput()).Should().NotThrow();
    }

    [Theory]
    [InlineData(StepType.Parallel)]
    [InlineData(StepType.ReviewLoop)]
    public void A_step_that_cannot_get_the_read_tool_builds_its_input_exactly_as_selected_prior_steps_does(StepType type)
    {
        string output = "{\"items\":[\"SECRET-1\"],\"note\":\"n\"}";
        WorkflowStep receipts = Step(2, AgentInputContextMode.SelectedPriorStepsReceipts, "[1]");
        receipts.StepType = type;
        WorkflowStep plain = Step(2, AgentInputContextMode.SelectedPriorSteps, "[1]");
        plain.StepType = type;

        string input = Context(receipts, output).BuildAgentInput();

        input.Should().Be(Context(plain, output).BuildAgentInput(), "byte-identical to SelectedPriorSteps");
        input.Should().Contain("SECRET-1").And.NotContain(StepOutputReceipts.Marker);

        WorkflowStep agent = Step(2, AgentInputContextMode.SelectedPriorStepsReceipts, "[1]");
        Context(agent, output).BuildAgentInput().Should().Contain(StepOutputReceipts.Marker).And.NotContain("SECRET-1", "an Agent step keeps its receipts");
    }

    // ---- 2: offered events, Graphics room ----

    [Fact]
    public void The_offered_event_ids_are_written_and_normalize_to_view_events()
    {
        VideoAnalysisMedia media = new(40, 30, 1, 1920, 1080, "h264", "aac");
        VideoAnalysisArtifact artifact = new VideoAnalysisArtifact(2, media, [new VideoAnalysisShot("s0", 0, 20)], [], [], [], ["s0"],
            new VideoAnalysisProvenance(VideoTranscriptionMode.Off, false, false)) with
        { OfferedEventIds = ["e1", "e4"] };
        JsonObject node = ReceiptOffers.Build(artifact);
        node["events"]!.AsArray().Select(e => e!.GetValue<string>()).Should().Equal("e1", "e4");
        JsonNode normalized = ReceiptOffers.Normalize(new JsonObject { ["view"] = new JsonObject(), ["meta"] = new JsonObject { ["receipt"] = node } })!;
        normalized["view"]!["events"]!.AsArray().Select(e => e!["id"]!.GetValue<string>()).Should().Equal("e1", "e4");
    }

    [Fact]
    public async Task A_graphics_room_in_a_receipt_run_keeps_an_overlay_anchored_to_an_offered_event_and_drops_one_on_an_unoffered_event()
    {
        Mock<IAgentChatClientProvider> chatClients = new();
        Mock<IAgentToolProvider> tools = new();
        tools.Setup(t => t.GetTools(It.IsAny<AgentType>())).Returns(Array.Empty<AIFunction>());
        Mock<IAgentRegistry> registry = new();
        Mock<IMotionGraphicsPlacementAnnotator> annotator = new();
        annotator.Setup(a => a.AnnotateAsync(It.IsAny<StepExecutionContext>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        GraphicsRoomStepExecutor executor = new(chatClients.Object, tools.Object, registry.Object, new Mock<IProjectFileWorkspace>().Object,
            new WorkflowExecutionContextAccessor(), annotator.Object, NullLogger<GraphicsRoomStepExecutor>.Instance);
        chatClients.Setup(c => c.GetAsync(It.IsAny<AgentType>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("no provider"));
        List<string> modelText = [];
        Mock<IReelBoltAgent> solo = new();
        solo.Setup(a => a.RunAsync(It.IsAny<string>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .Callback<string, Guid?, CancellationToken>((input, _, _) => modelText.Add(input))
            .ReturnsAsync(new AgentRunResult
            {
                Output = JsonSerializer.Serialize(new
                {
                    overlays = new object[]
                    {
                        new { eventId = "e1", kind = "LowerThird", text = "Kept", subtext = "", duration = "Short", emphasis = "Normal", renderedAssetStorageKey = "", reason = "r" },
                        new { eventId = "e9", kind = "LowerThird", text = "Dropped", subtext = "", duration = "Short", emphasis = "Normal", renderedAssetStorageKey = "", reason = "r" }
                    },
                    planRationale = "x"
                }),
                Success = true
            });
        registry.Setup(r => r.GetByType(AgentType.MotionGraphicsPlanner, null)).Returns(solo.Object);

        JsonSerializerOptions options = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };
        string config = JsonSerializer.Serialize(new GraphicsRoomStepConfig(View: new ExtractInputRef(ExtractInputSource.Previous), FallbackToSoloPlanner: true), options);
        string envelope = new JsonObject
        {
            ["view"] = new JsonObject { ["has"] = new JsonObject { ["shots"] = 1 } },
            ["meta"] = new JsonObject
            {
                ["viewMode"] = "Receipt",
                ["receipt"] = new JsonObject
                {
                    ["ranges"] = new JsonArray(new JsonObject { ["kind"] = "shots", ["src"] = 0, ["ids"] = "s0" }),
                    ["placements"] = new JsonArray("p0"),
                    ["events"] = new JsonArray("e1"),
                    ["multiSource"] = false
                }
            }
        }.ToJsonString();
        WorkflowStep step = new() { Id = Guid.NewGuid(), StepOrder = 3, StepType = StepType.GraphicsRoom, GraphicsRoomConfigJson = config };
        StepExecutionContext context = new()
        {
            Execution = new WorkflowExecution { Id = Guid.NewGuid(), ProjectId = Guid.NewGuid() },
            Step = step,
            AllSteps = [step],
            AccumulatedOutput = "",
            StepOutputHistory = [new StepOutputHistoryEntry(1, "Analyze", envelope)],
            CurrentStepIndex = 2,
            IterationCount = 0,
            CorrelationId = "t",
            CancellationToken = CancellationToken.None
        };

        StepExecutionResult result = await executor.ExecuteAsync(context);

        result.Status.Should().Be(StepStatus.Completed, because: result.Output);
        JsonArray overlays = JsonNode.Parse(result.Output)!["overlays"]!.AsArray();
        overlays.Select(o => o!["eventId"]!.GetValue<string>()).Should().Equal("e1");
        modelText.Should().OnlyContain(t => !t.Contains("\"receipt\""));
    }

    // ---- 3: the corpus ----

    [Fact]
    public void No_receipt_edition_is_in_the_assistants_platform_docs_corpus()
    {
        StepCatalog.GetTemplateFacts().Select(f => f.Key).Should().NotContain(ReceiptEditions.Keys);
        PlatformDocsGeneratedFacts.Build().SelectMany(c => c.Meta.TemplateKeys ?? []).Should().NotContain(ReceiptEditions.Keys);
        PlatformDocsGeneratedFacts.Build().Select(c => c.Title).Should().NotContain(t => t.Contains("(receipts)"));
        StepCatalog.GetTemplateFacts().Should().Contain(f => f.Key == "edit-my-video", "the bases stay");
    }

    // ---- 4: ReadAnalysisSection and the lows ----

    private sealed class Harness : IDisposable
    {
        private readonly ServiceProvider _provider;
        public Guid ExecutionId { get; } = Guid.NewGuid();
        public Guid RunningResultId { get; } = Guid.NewGuid();
        public WorkflowExecutionContextAccessor Accessor { get; } = new();
        public StepOutputReadAgentTools Tools { get; }

        private sealed class Scope(ServiceProvider provider) : IServiceScope
        {
            public IServiceProvider ServiceProvider => provider;
            public void Dispose() { }
        }

        private sealed class Factory(ServiceProvider provider) : IServiceScopeFactory
        {
            public IServiceScope CreateScope() => new Scope(provider);
        }

        public Harness(string output, Dictionary<string, string?>? config = null)
        {
            ServiceCollection services = new();
            string db = Guid.NewGuid().ToString();
            services.AddDbContext<WorkflowEngineDbContext>(o => o.UseInMemoryDatabase(db));
            _provider = services.BuildServiceProvider();
            using IServiceScope scope = _provider.CreateScope();
            WorkflowEngineDbContext context = scope.ServiceProvider.GetRequiredService<WorkflowEngineDbContext>();
            WorkflowStep analyze = new() { Id = Guid.NewGuid(), StepOrder = 1, StepType = StepType.VideoAnalyze };
            WorkflowStep running = new() { Id = Guid.NewGuid(), StepOrder = 2, StepType = StepType.Agent, AgentInputContextMode = AgentInputContextMode.SelectedPriorStepsReceipts, SelectedPriorStepOrdersJson = "[1]" };
            context.WorkflowSteps.AddRange(analyze, running);
            context.WorkflowExecutions.Add(new WorkflowExecution { Id = ExecutionId, ProjectId = Guid.NewGuid() });
            context.WorkflowStepResults.Add(new WorkflowStepResult { Id = Guid.NewGuid(), WorkflowExecutionId = ExecutionId, WorkflowStepId = analyze.Id, Output = output, Status = StepStatus.Completed });
            context.WorkflowStepResults.Add(new WorkflowStepResult { Id = RunningResultId, WorkflowExecutionId = ExecutionId, WorkflowStepId = running.Id, Status = StepStatus.Running });
            context.SaveChanges();
            IConfiguration? configuration = config is null ? null : new ConfigurationBuilder().AddInMemoryCollection(config).Build();
            Tools = new StepOutputReadAgentTools(Accessor, new Factory(_provider), configuration: configuration);
        }

        public async Task<string> Read(int order, string? path = null, string? cursor = null)
        {
            using IDisposable scope = Accessor.BeginScope(ExecutionId, Guid.NewGuid(), "c", stepResultId: RunningResultId);
            return await Tools.ReadAnalysisSection(order, path, cursor);
        }

        public void Dispose() => _provider.Dispose();
    }

    [Fact]
    public async Task Reading_a_receipt_analysis_step_returns_no_receipt_node_with_an_empty_path_or_a_meta_path()
    {
        string envelope = "{\"view\":{\"has\":{\"shots\":4}},\"meta\":{\"viewMode\":\"Receipt\",\"receipt\":{\"sources\":[{\"durationSec\":7.5,\"subjects\":[{\"name\":\"RawName\"}]}]}}}";
        using Harness h = new(envelope);
        string whole = await h.Read(1);
        whole.Should().NotContain("RawName").And.NotContain("durationSec").And.Contain("viewMode");
        string meta = await h.Read(1, "meta");
        meta.Should().NotContain("RawName").And.NotContain("durationSec").And.Contain("viewMode");
        JsonNode.Parse(await h.Read(1, "meta.receipt"))!["reason"]!.GetValue<string>().Should().Be("path_not_found");
    }

    [Fact]
    public void An_empty_text_with_a_cursor_answers_instead_of_throwing()
    {
        Func<string> empty = () => StepOutputSectionReader.Read(1, "", null, "p5");
        empty.Should().NotThrow();
        JsonNode.Parse(empty())!["complete"]!.GetValue<bool>().Should().BeTrue();
        string scalar = JsonSerializer.Serialize(new { a = "" });
        Func<string> inner = () => StepOutputSectionReader.Read(1, scalar, "a", "p3");
        inner.Should().NotThrow();
    }

    [Fact]
    public void A_name_with_a_trailing_newline_is_not_a_plain_word()
    {
        StepOutputReceipts.SafeName().IsMatch("abc").Should().BeTrue();
        StepOutputReceipts.SafeName().IsMatch("abc\n").Should().BeFalse();
        StepOutputSectionReader.TryParsePath("a.b\n", out _).Should().BeFalse();
    }

    [Fact]
    public async Task An_error_answer_costs_the_budget_and_the_call_ceiling_ends_a_loop_of_refused_reads()
    {
        using Harness h = new("{\"a\":1}", new Dictionary<string, string?> { [StepOutputReadAgentTools.MaxCallsPerStepKey] = "3" });
        for (int i = 0; i < 3; i++)
            JsonNode.Parse(await h.Read(1, "$bad"))!["reason"]!.GetValue<string>().Should().Be("bad_path");
        JsonNode.Parse(await h.Read(1, "$bad"))!["reason"]!.GetValue<string>().Should().Be("read_limit_reached");
        JsonNode.Parse(await h.Read(1))!["reason"]!.GetValue<string>().Should().Be("read_limit_reached", "a good read is refused too once the ceiling is reached");
        StepOutputReadAgentTools.DefaultMaxCallsPerStep.Should().Be(40);

        using Harness small = new("{\"a\":1}", new Dictionary<string, string?> { [StepOutputReadAgentTools.MaxTokensPerStepKey] = "20" });
        for (int i = 0; i < 6; i++)
            _ = await small.Read(1, "$bad");
        JsonNode.Parse(await small.Read(1))!["reason"]!.GetValue<string>().Should().Be("read_budget_spent", "refused reads spent the token budget");
    }
}
