using AwesomeAssertions;
using ReelBolt.Engine.Agentic;
using Xunit;

namespace ReelBolt.Engine.Core.Tests.Agentic;

public class TimelineToolNamesTests
{
    [Fact]
    public void Every_read_listed_tool_is_read_and_every_write_is_not()
    {
        TimelineToolNames.ReadTools.Should().HaveCount(7);
        TimelineToolNames.WriteTools.Should().HaveCount(23);
        TimelineToolNames.All.Should().HaveCount(31).And.OnlyHaveUniqueItems();
        TimelineToolNames.All.Should().Equal([.. TimelineToolNames.ReadTools, .. TimelineToolNames.WriteTools, TimelineToolNames.AskSpecialist]);

        foreach (string name in TimelineToolNames.All)
        {
            TimelineToolNames.Contains(name).Should().BeTrue();
            TimelineToolNames.IsRead(name).Should().Be(TimelineToolNames.ReadTools.Contains(name));
            TimelineToolNames.Titles.Should().ContainKey(name);
        }
    }

    [Fact]
    public void The_named_kinds_classify_as_the_catalog_publishes_them()
    {
        TimelineToolNames.DecidesChangeSet(TimelineToolNames.ApplyTimelineChanges).Should().BeTrue();
        TimelineToolNames.DecidesChangeSet(TimelineToolNames.RejectTimelineChanges).Should().BeTrue();
        TimelineToolNames.DecidesChangeSet(TimelineToolNames.ApplyTimelineOps).Should().BeFalse();

        TimelineToolNames.CreatesTimeline(TimelineToolNames.CreateEditTimeline).Should().BeTrue();
        TimelineToolNames.CreatesTimeline(TimelineToolNames.CreateEditTimelineFromRun).Should().BeTrue();
        TimelineToolNames.StartsRender(TimelineToolNames.RenderTimeline).Should().BeTrue();
        TimelineToolNames.StartsRender(TimelineToolNames.GetTimelineRender).Should().BeFalse();
        TimelineToolNames.IsRead(TimelineToolNames.GetTimelineRender).Should().BeTrue();
        TimelineToolNames.IsRead(TimelineToolNames.RenderTimeline).Should().BeFalse();
    }

    [Fact]
    public void Unknown_and_null_names_are_not_timeline_tools()
    {
        TimelineToolNames.Contains("NotATool").Should().BeFalse();
        TimelineToolNames.Contains(null).Should().BeFalse();
        TimelineToolNames.Contains(TimelineToolNames.TimelineArgument).Should().BeFalse();
    }

    [Fact]
    public void The_timeline_argument_is_the_page_context_key()
    {
        TimelineToolNames.TimelineArgument.Should().Be("editTimelineId");
    }
}
