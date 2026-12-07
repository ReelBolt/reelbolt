using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using ReelBolt.Inference.Api.Agents.Tools;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Workflows;
using ReelBolt.Shared.Billing;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.Apps;
using ReelBolt.WorkflowEngine.Tests.Agents;
using Microsoft.Extensions.DependencyInjection;
using ReelBolt.Inference.Api;
using ReelBolt.Inference.Api.Services.Billing;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

public class OpenBetaWordingTests
{
    private static IConfiguration Config(bool openBeta, bool avatars = false) =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OpenBeta:Enabled"] = openBeta ? "true" : "false",
            ["Avatars:Enabled"] = avatars ? "true" : "false"
        }).Build();

    [Theory]
    [InlineData(AppCostClass.NoCredits, "Uses no AI keys")]
    [InlineData(AppCostClass.UsesCredits, "Uses your AI keys")]
    [InlineData(AppCostClass.UsesCreditsAndVoice, "Uses your AI keys and a voice")]
    [InlineData(AppCostClass.UsesCreditsAndAiShots, "Uses your AI keys and AI shots")]
    public void Cost_class_reads_as_AI_keys_with_the_open_beta_on_and_is_unchanged_with_it_off(string wire, string openBetaWords)
    {
        AppCostClass.Present(wire, false).Should().Be(wire);
        AppCostClass.Present(wire, true).Should().Be(openBetaWords);
        AppCostClass.Present("Something else", true).Should().Be("Something else");
    }

    [Fact]
    public void Wire_class_strings_are_not_changed()
    {
        AppCostClass.UsesCredits.Should().Be("Uses credits");
        AppCostClass.UsesCreditsAndVoice.Should().Be("Uses credits and a voice");
        AppCostClass.UsesCreditsAndAiShots.Should().Be("Uses credits and AI shots");
        AppCostClass.NoCredits.Should().Be("No credits");
    }

    [Fact]
    public void Recipe_cost_note_off_is_the_old_sentence_and_on_names_the_AI_keys()
    {
        OpenBetaWording.RecipeCostNote(AppCostClass.UsesCredits, false).Should().Be("Running this recipe uses credits.");
        OpenBetaWording.RecipeCostNote(AppCostClass.UsesCreditsAndVoice, false).Should().Be("Running this recipe uses credits and needs a voice.");
        OpenBetaWording.RecipeCostNote(AppCostClass.UsesCredits, true).Should().Be("Running this recipe uses your AI keys.");
        OpenBetaWording.RecipeCostNote(AppCostClass.NoCredits, true).Should().NotContain("credits");
    }

    [Fact]
    public void Approval_cost_line_off_is_byte_identical_and_on_says_estimated_not_charged()
    {
        OpenBetaWording.ApprovalCostLine(AppCostClass.UsesCredits, "Creating it costs nothing and starts no run.", false)
            .Should().Be("Cost when run: Uses credits. Creating it costs nothing and starts no run.");
        OpenBetaWording.ApprovalCostLine(AppCostClass.UsesCredits, "Creating it costs nothing and starts no run.", true)
            .Should().Be("Cost when run: Uses your AI keys, estimated and not charged. Creating it costs nothing and starts no run.");
    }

    [Fact]
    public void Descriptions_are_untouched_off_and_reworded_on()
    {
        const string text = "Uses credits for each clip. (it spends credits and counts as one paid run) credits charged so far";
        OpenBetaWording.Describe(text, false).Should().Be(text);
        string on = OpenBetaWording.Describe(text, true);
        on.Should().Contain("Uses your AI keys for each clip").And.Contain("uses your own AI provider keys at no charge").And.NotContain("spends credits");
    }

    [Fact]
    public void Prompt_suffix_is_the_session_context_off_and_carries_the_open_beta_block_on()
    {
        OpenBetaWording.PromptSuffix(Config(false), "ctx").Should().Be("ctx");
        OpenBetaWording.PromptSuffix(Config(false), null).Should().BeNull();
        string on = OpenBetaWording.PromptSuffix(Config(true), "ctx")!;
        on.Should().EndWith("ctx").And.Contain("Nothing is charged").And.Contain("estimated cost").And.Contain("under AI providers");
        on.ToLowerInvariant().Should().NotContain("coming soon").And.NotContain("not yet");
    }

    [Fact]
    public void Avatar_recipe_descriptions_say_credits_off_and_AI_keys_on()
    {
        string Description(bool openBeta)
        {
            var service = new WorkflowTemplateProvisioningService(null!, NullLogger<WorkflowTemplateProvisioningService>.Instance, Config(openBeta, avatars: true));
            return string.Join("\n", service.ListRecipesAsync(default).GetAwaiter().GetResult().Select(t => t.Description));
        }

        Description(false).Should().Contain("Uses credits");
        Description(true).Should().NotContain("Uses credits").And.Contain("Uses your AI keys");
    }

    [Fact]
    public async Task Step_catalog_tool_and_tool_descriptions_follow_the_switch()
    {
        using InferenceApiDbContext db = new(new DbContextOptionsBuilder<InferenceApiDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        Guid user = Guid.NewGuid();

        async Task<(string One, string Description)> Read(bool openBeta)
        {
            AssistantToolProvider provider = AssistantToolTestFactory.CreateProvider(db, new FakeCurrentUser(user), openBeta: openBeta);
            AIFunction tool = provider.GetTools(new AssistantToolContext(user)).Single(t => t.Name == "GetStepCatalog");
            string one = JsonSerializer.Serialize(await tool.InvokeAsync(new AIFunctionArguments { ["stepType"] = "voiceover" }));
            return (one, tool.Description);
        }

        (string offOne, string offDescription) = await Read(false);
        (string onOne, string onDescription) = await Read(true);
        using (JsonDocument off = JsonDocument.Parse(offOne))
            off.RootElement.GetProperty("costClass").GetString().Should().Be("Uses credits and a voice");
        using (JsonDocument on = JsonDocument.Parse(onOne))
            on.RootElement.GetProperty("costClass").GetString().Should().Be("Uses your AI keys and a voice");
        offDescription.Should().Contain("Uses credits");
        onDescription.Should().NotContain("Uses credits").And.Contain("Uses your AI keys");
    }

    [Theory]
    [InlineData(false, "Uses credits", "Uses your AI keys")]
    [InlineData(true, "Uses your AI keys", "Uses credits")]
    public void Provider_built_by_the_factory_follows_the_configured_switch(bool openBeta, string expected, string absent)
    {
        using CompositionRootHarness root = CompositionRootHarness.Build(
            "open-beta-wording",
            (services, configuration) => services.AddInferenceApiServices(configuration),
            new Dictionary<string, string?> { ["OpenBeta:Enabled"] = openBeta ? "true" : "false" });
        using Microsoft.Extensions.DependencyInjection.IServiceScope scope = root.Services.CreateScope();
        IServiceProvider sp = scope.ServiceProvider;
        Guid userId = Guid.NewGuid();
        Moq.Mock<ReelBolt.Shared.Auth.ICurrentUser> user = new();
        user.SetupGet(x => x.UserId).Returns(userId);
        user.SetupGet(x => x.OrganizationId).Returns(TestTenancy.OrgOf(userId));

        AssistantToolProvider provider = AssistantToolProviderFactory.Create(
            sp.GetRequiredService<InferenceApiDbContext>(),
            sp.GetRequiredService<IWorkflowEditDiffService>(),
            sp.GetRequiredService<IWorkflowExecutionService>(),
            sp.GetRequiredService<IAssistantExecutionGuard>(),
            user.Object,
            sp);

        string description = provider.GetTools(new AssistantToolContext(userId)).Single(t => t.Name == "GetStepCatalog").Description;
        description.Should().Contain(expected).And.NotContain(absent);
    }

    [Fact]
    public void Approval_card_in_open_beta_words_estimates_the_figures_and_drops_the_balance_line()
    {
        var card = new ReelBolt.Inference.Api.Services.Assistant.ApprovalCard(
            "run", "Paid", "Run it", Summary: "Rename to \"Pay 5 credits\"", Cost: "About 12 credits",
            Changes:
            [
                new("info", "This part costs exactly about 3 credits."),
                new("info", "You don't have enough credits to start this: it needs up to 12 available and you have 1, so 11 more are needed."),
                new("info", "You don't have enough credits to start this."),
                new("add", "You don't have enough credits to start this."),
                new("add", "+ renew for 12 credits"),
                new("change", "Renames it to \"Pay 5 credits\""),
                new("info", "Keeps the rest.")
            ]);

        var words = ReelBolt.Inference.Api.Services.Assistant.AssistantApprovalCardBuilder.InOpenBetaWords(card);

        words.Cost.Should().Be("About 12 credit-equivalents (estimated, not charged)");
        words.Summary.Should().Be("Rename to \"Pay 5 credits\"");
        words.Changes!.Select(c => c.Text).Should().Equal(
            "This part costs exactly about 3 credit-equivalents (estimated, not charged).",
            "You don't have enough credits to start this.",
            "+ renew for 12 credits",
            "Renames it to \"Pay 5 credits\"",
            "Keeps the rest.");
        words.Changes![1].Kind.Should().Be("add");
        OpenBetaWording.EstimateWords("About 12 credits", false).Should().Be("About 12 credits");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Builder_applies_the_open_beta_words_only_when_the_switch_is_on(bool openBeta)
    {
        using InferenceApiDbContext db = new(new DbContextOptionsBuilder<InferenceApiDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        Guid user = Guid.NewGuid();
        var current = new FakeCurrentUser(user);
        var builder = new ReelBolt.Inference.Api.Services.Assistant.AssistantApprovalCardBuilder(
            db, TestTenancy.Access(db, current), current,
            openBeta: Microsoft.Extensions.Options.Options.Create(new OpenBetaOptions { Enabled = openBeta }));

        var verdict = await builder.BuildAsync("ApplyCreateProject", new AIFunctionArguments { ["name"] = "Demo" },
            new AssistantToolContext(user), null, default);

        verdict.Card!.Title.Should().StartWith("Create the project").And.Contain("Demo");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Assistant_agent_attaches_the_open_beta_block_only_when_the_switch_is_on(bool openBeta)
    {
        using InferenceApiDbContext db = new(new DbContextOptionsBuilder<InferenceApiDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        Guid user = Guid.NewGuid();
        AssistantToolProvider provider = AssistantToolTestFactory.CreateProvider(db, new FakeCurrentUser(user));
        var agent = new ReelBolt.Inference.Api.Agents.AssistantAgent(
            Moq.Mock.Of<ReelBolt.Shared.Inference.IAgentChatClientProvider>(), Config(openBeta), provider, new AssistantToolContext(user));

        if (openBeta)
            agent.SystemPrompt.Should().Contain("## Free open beta").And.Contain("Nothing is charged");
        else
            agent.SystemPrompt.Should().NotContain("Free open beta");
    }

    [Fact]
    public void Approval_card_summary_carries_the_reworded_cost_and_leaves_quoted_text_alone()
    {
        var card = new ReelBolt.Inference.Api.Services.Assistant.ApprovalCard(
            "run", "Paid", "Run it",
            Summary: "Make \"About 12 credits. \" in the project. About 12 credits.", Cost: "About 12 credits");

        var words = ReelBolt.Inference.Api.Services.Assistant.AssistantApprovalCardBuilder.InOpenBetaWords(card);

        words.Summary.Should().Be(
            "Make \"About 12 credits. \" in the project. About 12 credit-equivalents (estimated, not charged).");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Mcp_collapsed_pair_description_follows_the_switch(bool openBeta)
    {
        using InferenceApiDbContext db = new(new DbContextOptionsBuilder<InferenceApiDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        Guid user = Guid.NewGuid();
        AssistantToolProvider provider = AssistantToolTestFactory.CreateProvider(db, new FakeCurrentUser(user), openBeta: openBeta);

        string description = ReelBolt.Inference.Api.Services.Assistant.AssistantMcpToolSurface
            .Project(provider.GetTools(new AssistantToolContext(user)), new HashSet<string>(StringComparer.Ordinal))
            .Single(t => t.Name == "RunPictureTool").Description;

        if (openBeta)
            description.Should().NotContain("spends credits").And.Contain("at no charge");
        else
            description.Should().Contain("spends credits");
    }

    [Theory]
    [InlineData("Queues a revision; the run is charged by the workflow credit gate.")]
    [InlineData("Starts a clip. Paid: the clip is charged by the workflow credit gate. Next.")]
    [InlineData("Prices nothing (a run is charged by the workflow credit gate).")]
    [InlineData("Prices nothing, a run is charged by the workflow credit gate, then.")]
    [InlineData("Copies a sound. Free: no credits, not counted.")]
    [InlineData("Lists names; no model call, no credits.")]
    [InlineData("Queues the workflow (charged by its credit gate); kept billed.")]
    [InlineData("Checks the plan cap, the credit estimate and the credit preflight (402 INSUFFICIENT_CREDITS) are checked before anything is written.")]
    public void Remaining_credit_phrases_are_reworded_only_in_the_open_beta(string text)
    {
        OpenBetaWording.Describe(text, false).Should().Be(text);
        OpenBetaWording.Describe(text, true).Should()
            .NotContain("credit gate").And.NotContain("no credits").And.NotContain("INSUFFICIENT_CREDITS").And.NotContain("charged by");
    }

    [Fact]
    public void Timeline_tool_description_is_reworded_in_the_open_beta()
    {
        string off = ReelBolt.Inference.Api.Services.Assistant.McpTimelineToolFactory.RenderTimelineDescription;
        OpenBetaWording.Describe(off, false).Should().Be(off);
        OpenBetaWording.Describe(off, true).Should().NotContain("INSUFFICIENT_CREDITS").And.Contain("nothing is charged in the open beta");
    }

    [Fact]
    public void Overlay_run_hint_is_unchanged_with_the_switch_off()
    {
        OpenBetaWording.OverlayRunHint(false).Should().EndWith("the compile is charged by the workflow credit gate.");
        OpenBetaWording.OverlayRunHint(true).Should().NotContain("credit gate").And.Contain("not charged");
    }

    [Fact]
    public void Editor_render_estimate_is_marked_not_charged_in_the_open_beta()
    {
        var estimate = new ReelBolt.Inference.Api.Controllers.Dto.EditTimelineRenderEstimateResponse(
            true, 5, 5, 5, 30, 2, false, null);

        var on = estimate.InOpenBeta();

        on.BillingEnabled.Should().BeFalse();
        on.Charged.Should().BeFalse();
        on.Note.Should().Be(WorkflowCostEstimator.OpenBetaNote);
        on.Credits.Should().Be(5);
        on.BalanceCredits.Should().BeNull();
        on.Affordable.Should().BeTrue();
        estimate.Charged.Should().BeNull();
        estimate.Note.Should().BeNull();
        new ReelBolt.Inference.Api.Controllers.Dto.EditTimelineRenderEstimateResponse(false, null, null, null, null, null, true, null)
            .InOpenBeta().Charged.Should().BeFalse();
    }

    [Fact]
    public void Approval_card_summary_leaves_a_quoted_phrase_equal_to_the_cost_alone()
    {
        var card = new ReelBolt.Inference.Api.Services.Assistant.ApprovalCard(
            "run", "Paid", "Run it", Summary: "Rename it to \"x About 12 credits. y\" now.", Cost: "About 12 credits");

        ReelBolt.Inference.Api.Services.Assistant.AssistantApprovalCardBuilder.InOpenBetaWords(card).Summary
            .Should().Be("Rename it to \"x About 12 credits. y\" now.");
    }

    [Theory]
    [InlineData("Stops a run. Work already done stays charged; the run ends cancelled.")]
    [InlineData("It uses no AI model; only processing time is charged. Checks the clip.")]
    [InlineData("and what finding the object costs (credits, or free when the same search was already done). Writes nothing")]
    [InlineData("and the expected credit cost (estimate: billingEnabled), WITHOUT starting anything")]
    [InlineData("Returns the cost class, the usual credit range, what the workspace must have")]
    [InlineData("Returns the credit balance of the user's workspace: balance, credits reserved by runs in flight, credits available, the plan and when it renews, all in whole credits. With billing switched off it returns billingEnabled=false. It reports the balance a paid run will use and the numbers behind an insufficient-credits refusal.")]
    public void Remaining_low_credit_phrases_are_reworded_only_in_the_open_beta(string text)
    {
        OpenBetaWording.Describe(text, false).Should().Be(text);
        OpenBetaWording.Describe(text, true).Should()
            .NotContain("stays charged").And.NotContain("time is charged").And.NotContain("costs (credits")
            .And.NotContain("credit cost").And.NotContain("credit range").And.NotContain("insufficient-credits");
    }

    [Fact]
    public void Editor_render_estimate_json_has_no_charged_or_note_with_the_switch_off()
    {
        var estimate = new ReelBolt.Inference.Api.Controllers.Dto.EditTimelineRenderEstimateResponse(
            true, 5, 5, 5, 30, 2, true, null);
        var web = new JsonSerializerOptions(JsonSerializerDefaults.Web);

        using JsonDocument off = JsonDocument.Parse(JsonSerializer.Serialize(estimate, web));
        off.RootElement.TryGetProperty("charged", out _).Should().BeFalse();
        off.RootElement.TryGetProperty("note", out _).Should().BeFalse();

        using JsonDocument on = JsonDocument.Parse(JsonSerializer.Serialize(estimate.InOpenBeta(), web));
        on.RootElement.GetProperty("charged").GetBoolean().Should().BeFalse();
        on.RootElement.GetProperty("note").GetString().Should().Be(WorkflowCostEstimator.OpenBetaNote);
        on.RootElement.GetProperty("billingEnabled").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public void Clean_audio_summary_words_the_cost_only_in_the_open_beta()
    {
        string off = ReelBolt.Inference.Api.Services.Assistant.AssistantApprovalCardBuilder.CleanAudioSummary(
            "interview.mp4", " (2.5 min)", "Launch", "remove echo", "3 credits", false);
        string on = ReelBolt.Inference.Api.Services.Assistant.AssistantApprovalCardBuilder.CleanAudioSummary(
            "interview.mp4", " (2.5 min)", "Launch", "remove echo", "3 credits", true);

        off.Should().EndWith(": remove echo. Cost: 3 credits. It starts a run; the cleaned file is added to the project's files.");
        on.Should().EndWith(": remove echo. Cost: 3 credit-equivalents (estimated, not charged). It starts a run; the cleaned file is added to the project's files.");
        ReelBolt.Inference.Api.Services.Assistant.AssistantApprovalCardBuilder.CleanAudioSummary(
            "About 3 credits. x", "", "Launch", "remove echo", "Free", true).Should().Contain("About 3 credits. x").And.Contain("Cost: Free.");
    }
}
