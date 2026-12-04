using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using ReelBolt.Shared.Agents;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.Apps;
using ReelBolt.Shared.Workflows.StepOutputs;
using ReelBolt.Shared.Workflows.VideoEvents;
using ReelBolt.WorkflowEngine.Agents.Tools;
using ReelBolt.WorkflowEngine.Data;
using ReelBolt.WorkflowEngine.Execution;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>
/// The receipts context mode and its read tool (docs/design/shared-project-engine.md, phase 1): the input lists receipts and no
/// content, the other modes are untouched, the reader reads only the running step's own selected, completed, not superseded
/// results of its own execution through a plain dotted path, and the three editions exist, are unlisted and differ from their
/// base only where intended.
/// </summary>
public class StepOutputReceiptsTests
{
    private const string Secret = "SECRET-PAYLOAD-xyz";

    private static string AnalyzerOutput(int components = 120) => new JsonObject
    {
        ["summary"] = Secret,
        ["components"] = new JsonArray([.. Enumerable.Range(0, components).Select(i =>
            (JsonNode)new JsonObject { ["name"] = "Comp" + i, ["filePath"] = "src/ui/Comp" + i + ".tsx", ["responsibility"] = "renders widget number " + i + " " + Secret })]),
        ["theme"] = new JsonObject { ["primary"] = "#fff", ["radius"] = 4 },
        ["bad key!"] = 1
    }.ToJsonString();

    // ---- receipts ----

    [Fact]
    public void A_receipt_names_each_member_with_its_kind_and_count_and_carries_no_content()
    {
        string text = StepOutputReceipts.Build([new StepOutputReceiptSource(1, "Analyze code structure", "CodeStructureAnalyzer", AnalyzerOutput())]);

        text.Should().StartWith(StepOutputReceipts.Marker).And.NotContain(Secret).And.NotContain("Comp0").And.NotContain("src/ui");
        JsonArray steps = JsonNode.Parse(text.Split('\n')[1])!.AsArray();
        JsonObject step = steps[0]!.AsObject();
        step["stepOrder"]!.GetValue<int>().Should().Be(1);
        step["label"]!.GetValue<string>().Should().Be("Analyze code structure");
        step["agent"]!.GetValue<string>().Should().Be("CodeStructureAnalyzer");
        step["size"]!.GetValue<string>().Should().Be("medium");
        JsonArray members = step["members"]!.AsArray();
        members.Select(m => m!["name"]!.GetValue<string>()).Should().Equal("summary", "components", "theme");
        members[1]!["kind"]!.GetValue<string>().Should().Be("array");
        members[1]!["count"]!.GetValue<int>().Should().Be(120);
        members[2]!["kind"]!.GetValue<string>().Should().Be("object");
        members[2]!["count"]!.GetValue<int>().Should().Be(2);
        members[0]!["kind"]!.GetValue<string>().Should().Be("text");
        step["otherMembers"]!.GetValue<int>().Should().Be(1, "a member whose name is not a plain word is counted, never named");
    }

    [Fact]
    public void A_plain_text_output_is_a_receipt_of_its_size_only()
    {
        string text = StepOutputReceipts.Build([new StepOutputReceiptSource(2, "Notes", "Custom", "just words " + Secret)]);
        text.Should().NotContain(Secret);
        JsonNode.Parse(text.Split('\n')[1])![0]!["kind"]!.GetValue<string>().Should().Be("text");
    }

    private static StepExecutionContext Context(WorkflowStep step, List<WorkflowStep> all, IReadOnlyList<StepOutputHistoryEntry> history) => new()
    {
        Execution = new WorkflowExecution(),
        Step = step,
        AllSteps = all,
        AccumulatedOutput = "",
        StepOutputHistory = history,
        CurrentStepIndex = 0,
        IterationCount = 0,
        CorrelationId = "t",
        CancellationToken = CancellationToken.None
    };

    private static WorkflowStep Step(int order, AgentType type, AgentInputContextMode? mode = null, string? selected = null) => new()
    {
        Id = Guid.NewGuid(),
        WorkflowDefinitionId = Guid.NewGuid(),
        AgentDefinitionId = Guid.NewGuid(),
        StepOrder = order,
        StepType = StepType.Agent,
        AgentInputContextMode = mode,
        SelectedPriorStepOrdersJson = selected,
        AgentDefinition = new AgentDefinition { Id = Guid.NewGuid(), Name = type.ToString(), AgentType = type, Description = "", SystemPrompt = "", IsBuiltIn = true },
        WorkflowDefinition = new WorkflowDefinition { Id = Guid.NewGuid(), Name = "t", ProjectId = Guid.NewGuid() }
    };

    [Fact]
    public void The_mode_hands_receipts_of_the_selected_steps_only_and_the_old_mode_is_unchanged()
    {
        WorkflowStep one = Step(1, AgentType.CodeStructureAnalyzer);
        WorkflowStep two = Step(2, AgentType.DependencyAnalyzer);
        WorkflowStep three = Step(3, AgentType.ComponentInventoryAnalyzer);
        List<StepOutputHistoryEntry> history =
        [
            new(1, "Analyze", AnalyzerOutput()), new(2, "Deps", "{\"edges\":[1,2,3]}"), new(3, "Inventory", "{\"x\":1}")
        ];

        WorkflowStep receipts = Step(4, AgentType.AuthorAgent, AgentInputContextMode.SelectedPriorStepsReceipts, "[3,1]");
        string input = Context(receipts, [one, two, three, receipts], history).BuildAgentInput();
        input.Should().Contain(StepOutputReceipts.Marker).And.NotContain(Secret);
        JsonNode.Parse(input.Split('\n')[1])!.AsArray().Select(s => s!["stepOrder"]!.GetValue<int>()).Should().Equal(1, 3);
        JsonNode.Parse(input.Split('\n')[1])![0]!["agent"]!.GetValue<string>().Should().Be("CodeStructureAnalyzer");

        // Off: the same step list on SelectedPriorSteps is the concatenation it always was, byte for byte.
        WorkflowStep old = Step(4, AgentType.AuthorAgent, AgentInputContextMode.SelectedPriorSteps, "[3,1]");
        string oldInput = Context(old, [one, two, three, old], history).BuildAgentInput();
        oldInput.Should().Be($"## Step 1: Analyze\n{AnalyzerOutput()}\n\n## Step 3: Inventory\n{{\"x\":1}}".Replace("\n\n", Separator(oldInput)));
        oldInput.Should().NotContain(StepOutputReceipts.Marker);
        WorkflowStep full = Step(4, AgentType.AuthorAgent, AgentInputContextMode.FullWorkflow);
        Context(full, [one, two, three, full], history).BuildAgentInput().Should().NotContain(StepOutputReceipts.Marker).And.Contain("## Step 2: Deps");
    }

    private static string Separator(string text) => text.Contains("\n\n---\n\n") ? "\n\n---\n\n" : "\n\n";

    [Fact]
    public void A_receipts_step_with_nothing_selected_gets_the_usual_placeholder()
    {
        WorkflowStep receipts = Step(2, AgentType.AuthorAgent, AgentInputContextMode.SelectedPriorStepsReceipts, "[]");
        Context(receipts, [receipts], []).BuildAgentInput().Should().Contain("Begin analysis of the project.");
    }

    // ---- the reader: path, paging ----

    [Theory]
    [InlineData("$.components")]
    [InlineData("components[0]")]
    [InlineData("components..name")]
    [InlineData("components.*")]
    [InlineData("a b")]
    [InlineData("../x")]
    [InlineData("components/0")]
    [InlineData("(1+1)")]
    [InlineData("components.0.name == 'x'")]
    public void Anything_but_a_dotted_path_is_refused(string path)
    {
        JsonNode.Parse(StepOutputSectionReader.Read(1, AnalyzerOutput(), path, null))!["reason"]!.GetValue<string>().Should().Be("bad_path");
    }

    [Fact]
    public void A_path_reaches_a_member_and_an_array_item_and_names_a_missing_one()
    {
        JsonNode theme = JsonNode.Parse(StepOutputSectionReader.Read(1, AnalyzerOutput(), "theme", null))!;
        theme["note"]!.GetValue<string>().Should().Be(StepOutputSectionReader.UntrustedNote);
        theme["members"]!.AsArray().Should().HaveCount(2);
        JsonNode item = JsonNode.Parse(StepOutputSectionReader.Read(1, AnalyzerOutput(), "components.7", null))!;
        item["members"]!.AsArray().Select(m => m!["name"]!.GetValue<string>()).Should().Contain("name");
        JsonNode.Parse(StepOutputSectionReader.Read(1, AnalyzerOutput(), "components.7.name", null))!["text"]!.GetValue<string>().Should().Be("Comp7");
        JsonNode.Parse(StepOutputSectionReader.Read(1, AnalyzerOutput(), "components.999", null))!["reason"]!.GetValue<string>().Should().Be("path_not_found");
        JsonNode.Parse(StepOutputSectionReader.Read(1, AnalyzerOutput(), "nope", null))!["reason"]!.GetValue<string>().Should().Be("path_not_found");
    }

    [Fact]
    public void A_long_array_is_paged_at_about_two_thousand_tokens_and_the_pages_add_up()
    {
        string output = AnalyzerOutput(400);
        List<int> seen = [];
        string? cursor = null;
        int pages = 0;
        do
        {
            JsonNode page = JsonNode.Parse(StepOutputSectionReader.Read(1, output, "components", cursor))!;
            VideoEventWords.EstimateTokens(page.ToJsonString()).Should().BeLessThanOrEqualTo(StepOutputSectionReader.MaxTokens + 100);
            seen.AddRange(page["items"]!.AsArray().Select(i => int.Parse(i!["name"]!.GetValue<string>()[4..])));
            cursor = page["next"]?.GetValue<string>();
            pages++;
        }
        while (cursor is not null && pages < 100);

        pages.Should().BeGreaterThan(1);
        seen.Should().Equal(Enumerable.Range(0, 400));
        JsonNode.Parse(StepOutputSectionReader.Read(1, output, "components", "pbad"))!["reason"]!.GetValue<string>().Should().Be("bad_cursor");
    }

    [Fact]
    public void An_item_too_big_for_a_page_is_pointed_at_by_path_instead()
    {
        string output = new JsonObject
        {
            ["files"] = new JsonArray(new JsonObject { ["blob"] = new string('x', 20_000) }, new JsonObject { ["blob"] = "small" })
        }.ToJsonString();
        JsonNode page = JsonNode.Parse(StepOutputSectionReader.Read(1, output, "files", null))!;
        page["items"]![0]!["oversize"]!.GetValue<bool>().Should().BeTrue();
        page["items"]![0]!["readPath"]!.GetValue<string>().Should().Be("files.0");
    }

    // ---- the tool: scope, budget ----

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

        public Harness(AgentInputContextMode runningMode = AgentInputContextMode.SelectedPriorStepsReceipts, string? maxTokens = null)
        {
            string dbName = Guid.NewGuid().ToString();
            ServiceCollection services = new();
            services.AddDbContext<WorkflowEngineDbContext>(o => o.UseInMemoryDatabase(dbName));
            _provider = services.BuildServiceProvider();
            using IServiceScope scope = _provider.CreateScope();
            WorkflowEngineDbContext db = scope.ServiceProvider.GetRequiredService<WorkflowEngineDbContext>();
            Guid otherExecution = Guid.NewGuid();
            WorkflowStep s1 = AddStep(db, 1), s2 = AddStep(db, 2), s3 = AddStep(db, 3), s4 = AddStep(db, 4);
            WorkflowStep running = AddStep(db, 5, runningMode, "[1,2,4,9]");
            db.WorkflowExecutions.Add(new WorkflowExecution { Id = ExecutionId, ProjectId = Guid.NewGuid() });
            db.WorkflowExecutions.Add(new WorkflowExecution { Id = otherExecution, ProjectId = Guid.NewGuid() });
            AddResult(db, ExecutionId, s1, "{\"mine\":\"one\"}");
            AddResult(db, ExecutionId, s2, "{\"mine\":\"two-old\"}", executed: DateTime.UtcNow.AddMinutes(-5));
            AddResult(db, ExecutionId, s2, "{\"mine\":\"two-new\"}", executed: DateTime.UtcNow.AddMinutes(-1), superseded: DateTime.UtcNow);
            AddResult(db, ExecutionId, s3, "{\"mine\":\"three-not-selected\"}");
            AddResult(db, ExecutionId, s4, "{\"mine\":\"four-failed\"}", status: StepStatus.Failed);
            AddResult(db, otherExecution, s1, "{\"mine\":\"other-execution\"}", executed: DateTime.UtcNow.AddMinutes(1));
            db.WorkflowStepResults.Add(new WorkflowStepResult
            {
                Id = RunningResultId,
                WorkflowExecutionId = ExecutionId,
                WorkflowStepId = running.Id,
                Status = StepStatus.Running
            });
            db.SaveChanges();

            IConfiguration? config = maxTokens is null ? null
                : new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [StepOutputReadAgentTools.MaxTokensPerStepKey] = maxTokens }).Build();
            Tools = new StepOutputReadAgentTools(Accessor, new Factory(_provider), configuration: config);
        }

        private static WorkflowStep AddStep(WorkflowEngineDbContext db, int order, AgentInputContextMode? mode = null, string? selected = null)
        {
            WorkflowStep step = new() { Id = Guid.NewGuid(), StepOrder = order, StepType = StepType.Agent, AgentInputContextMode = mode, SelectedPriorStepOrdersJson = selected };
            db.WorkflowSteps.Add(step);
            return step;
        }

        private static void AddResult(WorkflowEngineDbContext db, Guid execution, WorkflowStep step, string output, StepStatus status = StepStatus.Completed,
            DateTime? executed = null, DateTime? superseded = null) =>
            db.WorkflowStepResults.Add(new WorkflowStepResult
            {
                Id = Guid.NewGuid(),
                WorkflowExecutionId = execution,
                WorkflowStepId = step.Id,
                Output = output,
                Status = status,
                ExecutedAt = executed ?? DateTime.UtcNow,
                SupersededAt = superseded
            });

        public async Task<JsonNode> Read(int stepOrder, string? path = null, string? cursor = null)
        {
            using IDisposable scope = Accessor.BeginScope(ExecutionId, Guid.NewGuid(), "c", stepResultId: RunningResultId);
            return JsonNode.Parse(await Tools.ReadAnalysisSection(stepOrder, path, cursor))!;
        }

        public void Dispose() => _provider.Dispose();
    }

    [Fact]
    public async Task The_reader_reads_a_selected_completed_step_of_its_own_execution_and_nothing_else()
    {
        using Harness h = new();
        JsonNode one = await h.Read(1, "mine");
        one["text"]!.GetValue<string>().Should().Be("one");

        // Not selected, not before the step, failed, unknown: refused with the same answer, whatever exists.
        foreach (int order in new[] { 3, 4, 5, 6, 9, 0, -1 })
            (await h.Read(order))["reason"]!.GetValue<string>().Should().Be("not_in_receipts", $"step {order}");
    }

    [Fact]
    public async Task The_reader_never_returns_a_row_of_another_execution_or_a_superseded_row()
    {
        using Harness h = new();
        (await h.Read(1, "mine"))["text"]!.GetValue<string>().Should().Be("one", "the other execution's newer row is not this run's");
        (await h.Read(2, "mine"))["text"]!.GetValue<string>().Should().Be("two-old", "the newer row of step 2 is superseded");
    }

    [Fact]
    public async Task The_reader_is_refused_by_a_step_that_is_not_in_the_receipts_mode()
    {
        using Harness h = new(AgentInputContextMode.SelectedPriorSteps);
        (await h.Read(1, "mine"))["reason"]!.GetValue<string>().Should().Be("not_in_receipts");
    }

    [Fact]
    public async Task The_reader_outside_a_step_result_or_a_workflow_is_refused()
    {
        using Harness h = new();
        Func<Task> outside = () => h.Tools.ReadAnalysisSection(1);
        await outside.Should().ThrowAsync<InvalidOperationException>();
        using IDisposable scope = h.Accessor.BeginScope(h.ExecutionId, Guid.NewGuid(), "c");
        JsonNode.Parse(await h.Tools.ReadAnalysisSection(1))!["reason"]!.GetValue<string>().Should().Be("not_available");
    }

    [Fact]
    public async Task The_reader_refuses_a_bad_path_before_reading_anything()
    {
        using Harness h = new();
        (await h.Read(1, "mine[0]"))["reason"]!.GetValue<string>().Should().Be("bad_path");
        (await h.Read(1, "$..mine"))["reason"]!.GetValue<string>().Should().Be("bad_path");
    }

    [Fact]
    public async Task The_reads_of_a_step_share_one_token_budget()
    {
        using Harness small = new(maxTokens: "10");
        (await small.Read(1))["stepOrder"]!.GetValue<int>().Should().Be(1);
        (await small.Read(1))["reason"]!.GetValue<string>().Should().Be("read_budget_spent");

        using Harness roomy = new();
        for (int i = 0; i < 5; i++)
            (await roomy.Read(1)).AsObject().ContainsKey("reason").Should().BeFalse();
        StepOutputReadAgentTools.DefaultMaxTokensPerStep.Should().Be(40_000);
        StepOutputReadAgentTools.MaxTokensPerStepKey.Should().Be("Workflows:StepOutputRead:MaxTokensPerStep");
    }

    // ---- the conditional grant ----

    private sealed class Provider(IReadOnlyList<AIFunction> read) : IAgentToolProvider
    {
        public IReadOnlyList<AIFunction> GetTools(AgentType agentType) => [];

        public IReadOnlyList<AIFunction> GetStepOutputReadTools() => read;
    }

    [Fact]
    public void The_tool_is_granted_and_the_block_added_only_to_a_step_in_the_receipts_mode()
    {
        AIFunction Fn(string name) => AIFunctionFactory.Create(() => "x", name);
        IReadOnlyList<AIFunction> baseTools = [Fn("FailWorkflow")];
        Provider provider = new([Fn("ReadAnalysisSection")]);
        WorkflowStep plain = Step(3, AgentType.AuthorAgent, AgentInputContextMode.SelectedPriorSteps, "[1]");
        WorkflowStep receipts = Step(3, AgentType.AuthorAgent, AgentInputContextMode.SelectedPriorStepsReceipts, "[1]");

        StepOutputReadAmbient.Augment(baseTools).Should().BeSameAs(baseTools);
        StepOutputReadAmbient.Decorate("prompt").Should().BeSameAs("prompt");
        using (AnalysisReadAmbient.Enter(new AnalysisReadRunState(() => false, provider)))
        {
            using (StepOutputReadAmbient.Enter(plain))
            {
                StepOutputReadAmbient.Augment(baseTools).Should().BeSameAs(baseTools);
                StepOutputReadAmbient.Decorate("prompt").Should().BeSameAs("prompt");
            }

            using (StepOutputReadAmbient.Enter(receipts))
            {
                StepOutputReadAmbient.Augment(baseTools).Select(t => t.Name).Should().Equal("FailWorkflow", "ReadAnalysisSection");
                StepOutputReadAmbient.Decorate("prompt").Should().StartWith("prompt").And.EndWith(StepOutputReadGuidance.Block);
            }

            StepOutputReadAmbient.Augment(baseTools).Should().BeSameAs(baseTools, "the scope ended with the step");
        }
    }

    [Fact]
    public void The_group_is_never_in_a_static_grant_and_names_its_one_function()
    {
        ToolGroupCatalog.FunctionNamesFor(ToolGroup.StepOutputRead).Should().Equal("ReadAnalysisSection");
        foreach (AgentType type in Enum.GetValues<AgentType>())
        {
            ToolGroupCatalog.GroupsFor(type).Should().NotContain(ToolGroup.StepOutputRead);
            ToolGroupCatalog.ReceiptGroupsFor(type).Should().NotContain(ToolGroup.StepOutputRead);
        }

        Enum.GetValues<ToolGroup>().Should().ContainInOrder([ToolGroup.AnalysisRead, ToolGroup.StepOutputRead], "appended after AnalysisRead; later groups may follow");
        Enum.GetValues<AgentInputContextMode>().Last().Should().Be(AgentInputContextMode.SelectedPriorStepsReceipts, "appended last");
    }

    // ---- the editions ----

    private static WorkflowTemplateDefinition Served(string key) => WorkflowTemplateCatalog.GetAll().Single(t => t.Key == key);

    [Theory]
    [InlineData(ReceiptEditions.EditMyVideoKey, "edit-my-video")]
    [InlineData(ReceiptEditions.SoundEffectsKey, "video-sound-effects")]
    [InlineData(ReceiptEditions.LeanContextPromoKey, "lean-context-promo")]
    public void An_edition_exists_is_unlisted_and_is_created_by_its_own_key(string key, string baseKey)
    {
        WorkflowTemplateDefinition edition = Served(key);
        edition.Hidden.Should().BeTrue();
        edition.SupersededBy.Should().BeNull("creating from the key must create this template, not redirect");
        edition.AutoCreateOnProject.Should().BeFalse();
        WorkflowTemplateCatalog.GetByKey(key).Should().NotBeNull();
        WorkflowTemplateCatalog.GetListed().Select(t => t.Key).Should().NotContain(key);
        WorkflowTemplateCatalog.GetAutoCreateTemplates().Select(t => t.Key).Should().NotContain(key);
        WorkflowTemplateCatalog.GetAll().Select(t => t.Key).Should().OnlyHaveUniqueItems();
        edition.Steps.Count.Should().Be(Served(baseKey).Steps.Count);
    }

    [Theory]
    [InlineData(ReceiptEditions.EditMyVideoKey, "edit-my-video")]
    [InlineData(ReceiptEditions.SoundEffectsKey, "video-sound-effects")]
    public void A_footage_edition_differs_from_its_base_only_in_the_view_mode_of_its_analysis_steps(string key, string baseKey)
    {
        WorkflowTemplateDefinition edition = Served(key), basis = Served(baseKey);
        int analyses = 0;
        for (int i = 0; i < basis.Steps.Count; i++)
        {
            if (basis.Steps[i].StepType != StepType.VideoAnalyze)
            {
                edition.Steps[i].Should().Be(basis.Steps[i], $"step {i + 1} is not an analysis step");
                continue;
            }

            analyses++;
            VideoViewModes.IsReceipt(edition.Steps[i].VideoAnalyzeConfigJson).Should().BeTrue();
            VideoViewModes.IsReceipt(basis.Steps[i].VideoAnalyzeConfigJson).Should().BeFalse();
            JsonObject without = JsonNode.Parse(edition.Steps[i].VideoAnalyzeConfigJson!)!.AsObject();
            without.Remove("viewMode");
            JsonNode.DeepEquals(without, JsonNode.Parse(basis.Steps[i].VideoAnalyzeConfigJson!)).Should().BeTrue("only viewMode was added");
            (edition.Steps[i] with { VideoAnalyzeConfigJson = basis.Steps[i].VideoAnalyzeConfigJson }).Should().Be(basis.Steps[i]);
        }

        analyses.Should().BeGreaterThan(0);
        edition.AppManifest.Should().BeEquivalentTo(basis.AppManifest);
    }

    [Fact]
    public void The_promo_edition_moves_only_the_later_agents_to_the_receipts_mode_with_the_same_lists()
    {
        WorkflowTemplateDefinition edition = Served(ReceiptEditions.LeanContextPromoKey), basis = Served("lean-context-promo");
        List<int> moved = [];
        for (int i = 0; i < basis.Steps.Count; i++)
        {
            if (basis.Steps[i].AgentInputContextMode == AgentInputContextMode.SelectedPriorSteps)
            {
                moved.Add(i + 1);
                edition.Steps[i].AgentInputContextMode.Should().Be(AgentInputContextMode.SelectedPriorStepsReceipts);
                (edition.Steps[i] with { AgentInputContextMode = AgentInputContextMode.SelectedPriorSteps }).Should().Be(basis.Steps[i]);
                edition.Steps[i].SelectedPriorStepOrders.Should().Equal(basis.Steps[i].SelectedPriorStepOrders);
            }
            else
            {
                edition.Steps[i].Should().Be(basis.Steps[i]);
            }
        }

        moved.Should().Equal(7, 8, 10, 11);
        edition.Steps[5].StepType.Should().Be(StepType.Extract, "the Extract step stays");
    }

    [Theory]
    [InlineData(ReceiptEditions.EditMyVideoKey)]
    [InlineData(ReceiptEditions.SoundEffectsKey)]
    [InlineData(ReceiptEditions.LeanContextPromoKey)]
    public void An_edition_validates_like_its_base(string key)
    {
        WorkflowTemplateDefinition t = Served(key);
        if (t.AppManifest is null)
            return;
        Dictionary<AgentType, Guid> ids = Enum.GetValues<AgentType>().ToDictionary(a => a, _ => Guid.NewGuid());
        IReadOnlyList<AppBindingStep> steps = [.. AppBindingStep.FromTemplate(t).Select((s, i) => s with { AgentDefinitionId = ids[t.Steps[i].AgentType] })];
        AppManifest manifest = WorkflowTemplateAppInputs.ManifestForCreate(t, t.Key, type => ids[type])!;
        AppManifestValidator.Validate(manifest, AppStepFacts.FromTemplate(t), steps).Should().BeEmpty();
    }

    [Fact]
    public async Task The_promo_edition_runs_its_later_agents_on_receipts_up_to_the_author_stage()
    {
        WorkflowTemplateDefinition edition = Served(ReceiptEditions.LeanContextPromoKey);
        List<WorkflowStep> steps = [.. edition.Steps.Select((d, i) => new WorkflowStep
        {
            Id = Guid.NewGuid(),
            StepOrder = i + 1,
            StepType = d.StepType,
            AgentInputContextMode = d.AgentInputContextMode,
            SelectedPriorStepOrdersJson = d.SelectedPriorStepOrders is { Count: > 0 } o ? JsonSerializer.Serialize(o) : null,
            AgentDefinition = new AgentDefinition { Id = Guid.NewGuid(), Name = d.AgentType.ToString(), AgentType = d.AgentType, Description = "", SystemPrompt = "", IsBuiltIn = true }
        })];
        // Fake outputs of the analyzers, the extract and the agents before the author, each with content that must not reach a prompt.
        List<StepOutputHistoryEntry> history = [];
        foreach (WorkflowStep step in steps.Where(s => s.StepOrder <= 10))
        {
            string output = new JsonObject { ["items"] = new JsonArray(Secret + step.StepOrder, "b"), ["note"] = "n" }.ToJsonString();
            StepExecutionContext context = new()
            {
                Execution = new WorkflowExecution(),
                Step = step,
                AllSteps = steps,
                AccumulatedOutput = "",
                StepOutputHistory = [.. history],
                CurrentStepIndex = step.StepOrder - 1,
                IterationCount = 0,
                CorrelationId = "t",
                CancellationToken = CancellationToken.None
            };
            if (step.AgentInputContextMode == AgentInputContextMode.SelectedPriorStepsReceipts)
                context.BuildAgentInput().Should().Contain(StepOutputReceipts.Marker).And.NotContain(Secret, $"step {step.StepOrder} gets receipts");
            history.Add(new StepOutputHistoryEntry(step.StepOrder, step.AgentDefinition!.Name, output));
        }

        WorkflowStep author = steps.Single(s => s.AgentDefinition!.AgentType == AgentType.AuthorAgent);
        StepExecutionContext authorContext = new()
        {
            Execution = new WorkflowExecution(),
            Step = author,
            AllSteps = steps,
            AccumulatedOutput = "",
            StepOutputHistory = history,
            CurrentStepIndex = author.StepOrder - 1,
            IterationCount = 0,
            CorrelationId = "t",
            CancellationToken = CancellationToken.None
        };
        string authorInput = authorContext.BuildAgentInput();
        author.AgentInputContextMode.Should().Be(AgentInputContextMode.SelectedPriorStepsReceipts);
        JsonNode.Parse(authorInput.Split('\n')[1])!.AsArray().Select(r => r!["stepOrder"]!.GetValue<int>()).Should().Equal(6, 7, 8, 9, 10);
        authorInput.Should().NotContain(Secret);

        // What the receipts do not say, the reader gives for exactly those steps.
        string read = StepOutputSectionReader.Read(7, history.Single(h => h.StepOrder == 7).Output, "items.0", null);
        JsonNode.Parse(read)!["text"]!.GetValue<string>().Should().Be(Secret + "7");
        await Task.CompletedTask;
    }

    [Fact]
    public void The_base_templates_are_not_touched()
    {
        Served("lean-context-promo").Steps.Should().NotContain(s => s.AgentInputContextMode == AgentInputContextMode.SelectedPriorStepsReceipts);
        foreach (string key in new[] { "edit-my-video", "video-sound-effects" })
            Served(key).Steps.Where(s => s.StepType == StepType.VideoAnalyze).Should().OnlyContain(s => !VideoViewModes.IsReceipt(s.VideoAnalyzeConfigJson));
    }
}
