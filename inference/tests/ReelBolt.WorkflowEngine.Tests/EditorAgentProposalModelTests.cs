using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;
using Xunit;
using AwesomeAssertions;
using Microsoft.Extensions.Options;
using Moq;
using ReelBolt.Inference.Api.Services.Editing;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing.Proposals;
using ReelBolt.Shared.Inference;
using ReelBolt.Shared.Metering;
using ReelBolt.Shared.Workflows.RunTimeline;

namespace ReelBolt.WorkflowEngine.Tests;

public class EditorAgentProposalModelTests
{
    private static IOptionsMonitor<EditorAgentsOptions> Opts(EditorAgentsOptions o) =>
        Mock.Of<IOptionsMonitor<EditorAgentsOptions>>(m => m.CurrentValue == o);

    [Fact]
    public void Every_flag_is_off_by_default()
    {
        EditorAgentsOptions o = new();
        EditProposalAgents.All.Should().OnlyContain(a => !o.IsOn(a));
    }

    [Fact]
    public async Task Flag_off_goes_to_the_inner_model_and_never_to_the_loop()
    {
        EditProposalOutput expected = new() { Summary = "inner" };
        Mock<IEditProposalModel> inner = new();
        inner.Setup(m => m.ProposeAsync("recut", "v", "b", null, It.IsAny<CancellationToken>())).ReturnsAsync(expected);
        Mock<IEditorAgentLoop> loop = new(MockBehavior.Strict);

        EditProposalOutput? got = await new EditorAgentProposalModel(inner.Object, Opts(new()), loop.Object)
            .ProposeAsync("recut", "v", "b", null, CancellationToken.None);

        got.Should().BeSameAs(expected);
    }

    [Fact]
    public async Task Flag_on_runs_the_loop_only_for_that_helper()
    {
        EditProposalOutput fromLoop = new() { Summary = "loop" };
        Mock<IEditProposalModel> inner = new(MockBehavior.Strict);
        Mock<IEditorAgentLoop> loop = new();
        loop.Setup(l => l.RunAsync("grade", "v", null, null, 4, It.IsAny<CancellationToken>())).ReturnsAsync(fromLoop);

        (await new EditorAgentProposalModel(inner.Object, Opts(new() { Grade = true }), loop.Object)
            .ProposeAsync("grade", "v", null, null, CancellationToken.None)).Should().BeSameAs(fromLoop);
    }

    [Fact]
    public async Task A_loop_runs_at_the_default_four_rounds()
    {
        new EditorAgentsOptions().MaxRounds.Should().Be(4);
        Mock<IEditorAgentLoop> loop = new();
        loop.Setup(l => l.RunAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<ResolvedInferenceProvider?>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EditProposalOutput { Summary = "loop" });

        await new EditorAgentProposalModel(new Mock<IEditProposalModel>().Object, Opts(new() { Grade = true }), loop.Object)
            .ProposeAsync("grade", "v", null, null, CancellationToken.None);

        loop.Verify(l => l.RunAsync("grade", "v", null, null, 4, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task A_run_that_reaches_the_hold_stops_with_the_named_ceiling_reason()
    {
        CountingChatClient inner = new();
        EditorAgentLoop.BudgetClient budgeted = new(inner, ceiling: 1_000);
        using (UsageScope.Begin(Guid.NewGuid(), Guid.NewGuid(), null, null, Guid.NewGuid(), UsageSource.Editor))
        {
            UsageScope.Current!.AddCredits(1_000);
            ChatResponse response = await budgeted.GetResponseAsync([new ChatMessage(ChatRole.User, "go")]);

            budgeted.Stopped.Should().BeTrue();
            inner.Calls.Should().Be(0, "no model call is made once the hold is reached");
            response.Text.Should().Contain("quoted cost ceiling");
            EditorAgentLoop.BudgetStopCode.Should().Be("quote_ceiling");
        }
    }

    private sealed class CountingChatClient : IChatClient
    {
        public int Calls { get; private set; }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "more")));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, "more");
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}

public class EditorAgentLoopMapTests
{
    private static TimelineBatch Batch(params TimelineAction[] a) =>
        new(Guid.NewGuid(), Guid.Empty, Guid.Empty, null, null, null, null, null, TimelineBatchMode.Amend, 0, 1, TimelineCompilerRevision.Current, 1, a);

    private static TimelineAction Act(TimelineActionKind k, TimelineLane l, string[] ids, Dictionary<string, string>? words = null, string text = "") =>
        new(k, l, ids, words ?? [], text, "why", "Agent", Guid.Empty);

    [Fact]
    public void Staged_actions_map_to_proposal_actions_with_the_same_ids_and_words()
    {
        (List<EditProposalAction> actions, int unsupported) = EditorAgentLoop.Map([Batch(
            Act(TimelineActionKind.AddTitle, TimelineLane.Captions, ["e2"], new() { ["kind"] = "lowerthird" }, "Hello"),
            Act(TimelineActionKind.PlaceSound, TimelineLane.Sound, ["x1", "e3"], new() { ["volume"] = "strong" }),
            Act(TimelineActionKind.SetLook, TimelineLane.Grade, ["i1"], new() { ["look"] = "warm", ["strength"] = "subtle", ["shadowtone"] = "lifted" }),
            Act(TimelineActionKind.AddNote, TimelineLane.Notes, [], text: "Too slow"),
            Act(TimelineActionKind.AddRamp, TimelineLane.Cut, ["p1"]))]);

        unsupported.Should().Be(1);
        actions.Select(a => (a.Kind, a.ItemId, a.Word, a.Text)).Should().Equal(
            ("addTitle", "e2", "lowerThird", "Hello"),
            ("addSfx", "e3", "Strong", "x1"),
            ("setLook", "i1", "Warm", "Subtle Lifted"),
            ("note", "", "info", "Too slow"));
    }

    [Fact]
    public void A_removed_staged_item_is_not_proposed()
    {
        TimelineAction title = Act(TimelineActionKind.AddTitle, TimelineLane.Captions, ["e2"], text: "Hi");
        string key = TimelineItemKeys.KeysFor([title])[0];
        (List<EditProposalAction> actions, _) = EditorAgentLoop.Map([Batch(title), Batch(Act(TimelineActionKind.RemoveItem, TimelineLane.Captions, [key]))]);
        actions.Should().BeEmpty();
    }
}
