using System.Text.Json.Nodes;
using AwesomeAssertions;
using ReelBolt.Engine.Agentic;
using Xunit;

namespace ReelBolt.Engine.Local.Tests;

public sealed class TimelineAnalysisFenceTests
{
    [Fact]
    public void Nested_arrays_and_objects_in_a_caption_are_fenced_in_place_without_reparenting_a_node()
    {
        var item = JsonNode.Parse("{\"startSec\":0,\"endSec\":3,\"summary\":\"s\",\"tags\":[[\"a\",\"b\"],{\"k\":\"v\"}],\"range\":[[0,1]]}");

        var fenced = TimelineAnalysisFence.Item("shot_captions", item)!.AsObject();

        fenced["summary"]!.ToString().Should().Be("<untrusted>s</untrusted>");
        fenced["tags"]![0]![0]!.ToString().Should().Be("<untrusted>a</untrusted>");
        fenced["tags"]![1]!["k"]!.ToString().Should().Be("<untrusted>v</untrusted>");
        fenced["range"]!.ToJsonString().Should().Be("[[0,1]]");
        fenced["startSec"]!.GetValue<double>().Should().Be(0);
    }

    [Fact]
    public void A_speech_value_that_is_one_string_or_nested_is_fenced_and_other_kinds_are_untouched()
    {
        var row = JsonNode.Parse("{\"shot\":\"s1\",\"asr\":{\"speech\":[\"w1 0-1 hi\"],\"gaps\":[[1,2]]}}");

        TimelineAnalysisFence.Item("screening", row)!["asr"]!["speech"]![0]!.ToString().Should().Be("<untrusted>w1 0-1 hi</untrusted>");
        TimelineAnalysisFence.Item("shot_look", JsonNode.Parse("{\"colour\":\"warm\"}"))!["colour"]!.ToString().Should().Be("warm");
    }
}
