using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Moq;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Inference;
using ReelBolt.Shared.Workflows.Team;
using ReelBolt.WorkflowEngine.Agents;
using ReelBolt.WorkflowEngine.Agents.Tools;
using ReelBolt.WorkflowEngine.Execution;
using Xunit;
using static ReelBolt.WorkflowEngine.Tests.Team.TeamSessionTests;

namespace ReelBolt.WorkflowEngine.Tests.Team;

/// <summary>
/// The team tools reach a REAL agent through <c>ReelBoltAgentBase.CreateAgentAsync</c> (the factory path), and only when the session ambient is
/// entered in the frame that awaits the agent (an AsyncLocal set inside a helper that has returned does not flow back to its caller).
/// </summary>
public class TeamAgentWiringTests
{
    private sealed class ToolCapturingClient : IChatClient
    {
        public List<string[]> ToolNames { get; } = [];

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            ToolNames.Add([.. (options?.Tools ?? []).Select(t => t.Name)]);
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "{}")));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            ChatResponse response = await GetResponseAsync(messages, options, cancellationToken);
            foreach (ChatResponseUpdate update in response.ToChatResponseUpdates())
                yield return update;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    private sealed class TestAgent(IAgentChatClientProvider chatClients, ISkillAgentToolsFactory skills)
        : ReelBoltAgentBase(chatClients, new ConfigurationBuilder().Build(), "TeamWiringAgent", "test", AgentType.VideoStoryEditor, "BASE", skills);

    private static (TestAgent Agent, ToolCapturingClient Client) NewAgent()
    {
        ToolCapturingClient client = new();
        Mock<IAgentChatClientProvider> provider = new();
        provider.Setup(p => p.GetAsync(It.IsAny<AgentType>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>())).Returns(new ValueTask<IChatClient>(client));
        return (new TestAgent(provider.Object, Mock.Of<ISkillAgentToolsFactory>()), client);
    }

    private static string[] ToolsOfLastCall(ToolCapturingClient client) => client.ToolNames.Last();

    [Fact]
    public async Task A_real_agent_gets_the_team_tools_inside_a_session_and_not_outside_or_suspended()
    {
        AgentToolProvider provider = ToolScopingDriftGuardTests.CreateAgentToolProviderWithTeam();
        using IDisposable run = AnalysisReadAmbient.Enter(new AnalysisReadRunState(() => false, provider));
        (TestAgent agent, ToolCapturingClient client) = NewAgent();

        await agent.RunAsync("go");
        Assert.DoesNotContain("DeclareDone", ToolsOfLastCall(client));

        // Entered in the frame that awaits the agent (as TeamSessionRunner does): the lead's tools are there.
        using (TeamSessionAmbient.Enter(new FakeSession { Self = Lead }))
        {
            await agent.RunAsync("go");
            string[] names = ToolsOfLastCall(client);
            Assert.Contains("DeclareDone", names);
            Assert.Contains("HandOff", names);
            Assert.Contains("ReadTeamBoard", names);

            // An asked agent runs with the session suspended: no team tools, so it cannot ask back or end the session.
            using (TeamSessionAmbient.Suspend())
            {
                await agent.RunAsync("go");
                Assert.DoesNotContain("DeclareDone", ToolsOfLastCall(client));
            }

            // And the session is back once the suspension is disposed.
            await agent.RunAsync("go");
            Assert.Contains("DeclareDone", ToolsOfLastCall(client));
        }

        await agent.RunAsync("go");
        Assert.DoesNotContain("DeclareDone", ToolsOfLastCall(client));
    }

    [Fact]
    public async Task The_team_tools_are_granted_through_a_nested_async_runner_frame_but_never_by_a_helper_that_already_returned()
    {
        AgentToolProvider provider = ToolScopingDriftGuardTests.CreateAgentToolProviderWithTeam();
        using IDisposable run = AnalysisReadAmbient.Enter(new AnalysisReadRunState(() => false, provider));
        (TestAgent agent, ToolCapturingClient client) = NewAgent();

        // The shape the engine uses: the ambient is entered, then a nested async method runs the agent.
        async Task RunNested() => await agent.RunAsync("nested");
        using (TeamSessionAmbient.Enter(new FakeSession { Self = Lead }))
            await RunNested();
        Assert.Contains("DeclareDone", ToolsOfLastCall(client));

        // The bug S20 found: entering inside an awaited helper does not reach the caller after the helper returns.
        async Task<IDisposable> EnterInHelper()
        {
            await Task.Yield();
            return TeamSessionAmbient.Enter(new FakeSession { Self = Lead });
        }

        using IDisposable leaked = await EnterInHelper();
        await agent.RunAsync("after");
        Assert.DoesNotContain("DeclareDone", ToolsOfLastCall(client));
    }

    [Fact]
    public async Task An_asked_teammate_gets_only_read_tools_never_its_static_write_or_metered_ones()
    {
        AgentToolProvider provider = ToolScopingDriftGuardTests.CreateAgentToolProviderWithTeam();
        using IDisposable run = AnalysisReadAmbient.Enter(new AnalysisReadRunState(() => false, provider));
        (TestAgent agent, ToolCapturingClient client) = NewAgent();

        await agent.RunAsync("go");
        string[] normal = ToolsOfLastCall(client);

        using (TeamSessionAmbient.Enter(new FakeSession { Self = Lead }))
        using (TeamSessionAmbient.BeginAsk())
        {
            Assert.True(TeamSessionAmbient.Asking);
            await agent.RunAsync("ask");
            string[] asked = ToolsOfLastCall(client);
            string[] readers =
            [
                .. new[]
                {
                    ReelBolt.Shared.Agents.ToolGroup.ProjectRead, ReelBolt.Shared.Agents.ToolGroup.AnalysisRead,
                    ReelBolt.Shared.Agents.ToolGroup.StepOutputRead, ReelBolt.Shared.Agents.ToolGroup.TimelineRead
                }.SelectMany(ReelBolt.Shared.Agents.ToolGroupCatalog.FunctionNamesFor)
            ];
            Assert.All(asked, name => Assert.Contains(name, readers));
            Assert.DoesNotContain("DeclareDone", asked);
            Assert.DoesNotContain("LookAtMoment", asked);
            Assert.True(asked.Length <= normal.Length);
        }

        Assert.False(TeamSessionAmbient.Asking);
    }
}
