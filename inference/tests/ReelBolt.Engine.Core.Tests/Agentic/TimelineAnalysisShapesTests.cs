using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using ReelBolt.Engine.Agentic;
using ReelBolt.Shared.IntegrationEvents;
using ReelBolt.Shared.Workflows.VideoEvents;
using Xunit;

namespace ReelBolt.Engine.Core.Tests.Agentic;

public class TimelineAnalysisShapesTests
{
    private static JsonElement Shot(double start, double end) =>
        JsonSerializer.SerializeToElement(new AnalysisRange(start, end), MediaAnalysisJson.Options);

    [Fact]
    public void Shots_are_numbered_from_the_page_offset_with_their_bounds()
    {
        JsonArray shaped = TimelineAnalysisShapes.ShotItems([Shot(0, 1.5), Shot(1.5, 4)], 10);

        shaped.Select(n => n!["id"]!.GetValue<string>()).Should().Equal("s11", "s12");
        (shaped[1]!["startSec"]!.GetValue<double>(), shaped[1]!["endSec"]!.GetValue<double>()).Should().Be((1.5, 4));
    }

    [Fact]
    public void No_shots_is_an_empty_array()
    {
        TimelineAnalysisShapes.ShotItems([], 0).Should().BeEmpty();
    }

    [Fact]
    public void An_event_of_a_known_type_is_labelled_in_plain_words_and_placed_on_the_program_when_a_placement_matches()
    {
        AnalysisEvent stored = new("e1", "appear", 30, 1.0, 0.8, null, 0.9);

        JsonObject o = TimelineAnalysisShapes.EventItem(stored, [new EventPlacement(30, 1.0, 12.5)]);

        (o["id"]!.GetValue<string>(), o["type"]!.GetValue<string>(), o["sourceSec"]!.GetValue<double>(), o["sourceFrame"]!.GetValue<int>()).Should().Be(("e1", "appear", 1.0, 30));
        o["label"]!.GetValue<string>().Should().Be($"<untrusted>{VideoEventWords.What(VideoEventType.Appear, 30, null, null, null, null) ?? VideoEventWords.TypeWord(VideoEventType.Appear)}</untrusted>");
        o["outputSec"]!.GetValue<double>().Should().Be(12.5);
        (o["strength"]!.GetValue<double>(), o["confidence"]!.GetValue<double>()).Should().Be((0.8, 0.9));
    }

    [Fact]
    public void An_event_with_no_matching_placement_has_a_null_output_time()
    {
        AnalysisEvent stored = new("e1", "appear", 30, 1.0, 0.8, null, 0.9);

        TimelineAnalysisShapes.EventItem(stored, []).ContainsKey("outputSec").Should().BeTrue();
        TimelineAnalysisShapes.EventItem(stored, [])["outputSec"].Should().BeNull();
        TimelineAnalysisShapes.EventItem(stored, [new EventPlacement(31, 1.0, 5)])["outputSec"].Should().BeNull();
        TimelineAnalysisShapes.EventItem(stored, [new EventPlacement(30, 1.1, 5)])["outputSec"].Should().BeNull();
    }

    [Fact]
    public void An_event_of_an_unknown_type_is_labelled_with_its_stored_type_word()
    {
        AnalysisEvent stored = new("e9", "mysteryevent", 5, 0.2, 0.1, null, 0.5);

        TimelineAnalysisShapes.EventItem(stored, [])["label"]!.GetValue<string>().Should().Be("<untrusted>mysteryevent</untrusted>");
    }
}
