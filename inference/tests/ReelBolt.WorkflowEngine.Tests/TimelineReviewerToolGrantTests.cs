using System;
using System.Collections.Generic;
using System.Linq;
using AwesomeAssertions;
using Microsoft.Extensions.AI;
using ReelBolt.Shared.Agents;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.Shared.Workflows.RunTimeline.Tools;
using ReelBolt.WorkflowEngine.Agents.Tools;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>Pins what a reviewer of a timeline edition is granted: the timeline readers and AddNote, nothing else from the timeline write set.</summary>
public class TimelineReviewerToolGrantTests
{
    private static string[] Names(IEnumerable<AIFunction> tools) => [.. tools.Select(t => t.Name).Order(StringComparer.Ordinal)];

    [Fact]
    public void A_timeline_edition_reviewer_gets_the_timeline_readers_and_AddNote_only_even_after_the_member_grant()
    {
        AgentToolProvider provider = ToolScopingDriftGuardTests.CreateAgentToolProviderWithTeam();
        string[] readers = Names(provider.GetTimelineReviewTools());
        string[] writes = [.. Names(provider.GetTimelineTools()).Except(readers)];
        writes.Should().NotBeEmpty("the full timeline set has writes a reviewer must not hold");

        using (TimelineStepAmbient.Enter(new EditorScratchTimelineHost(Guid.NewGuid(), "Reviewer", new HashSet<TimelineLane> { TimelineLane.Notes })))
        {
            // What the agent base builds first: the member grant adds the WHOLE timeline set inside a host.
            IReadOnlyList<AIFunction> granted = TimelineToolGrant.Augment([], provider);
            Names(granted).Should().Contain(writes, "the precondition: the member grant is wider than the reviewer's");

            string[] reviewer = Names(TimelineToolGrant.ForReviewer(granted, provider));

            reviewer.Should().Equal(readers);
            reviewer.Should().Contain(nameof(TimelineAgentTools.AddNote));
            reviewer.Should().NotContain(writes);
            Names(provider.GetTimelineReviewTools().Where(t => ToolGroupCatalog.FunctionNamesFor(ToolGroup.TimelineWrite).Contains(t.Name)))
                .Should().Equal(nameof(TimelineAgentTools.AddNote));
        }
    }

    [Fact]
    public void Outside_a_timeline_host_the_list_comes_back_unchanged()
    {
        AgentToolProvider provider = ToolScopingDriftGuardTests.CreateAgentToolProviderWithTeam();
        IReadOnlyList<AIFunction> tools = [];
        TimelineToolGrant.ForReviewer(tools, provider).Should().BeSameAs(tools);
    }
}
