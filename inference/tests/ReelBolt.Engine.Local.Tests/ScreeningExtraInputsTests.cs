using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using ReelBolt.Engine.Agentic;
using ReelBolt.Shared.Analysis;
using ReelBolt.Shared.Data.Models;
using Xunit;
using static ReelBolt.Engine.Local.Tests.ScreeningExtraFixtures;

namespace ReelBolt.Engine.Local.Tests;

public sealed class ScreeningExtraInputsTests
{
    private static List<JsonObject> Rows(Dictionary<string, ScreeningStoredKind> stored, double from = double.NegativeInfinity, double to = double.PositiveInfinity) =>
        [.. ScreeningJoin.Build(stored, null, from, to).Rows.Select(r => JsonNode.Parse(r.GetRawText())!.AsObject())];

    private static JsonObject Shot(List<JsonObject> rows, string id) => rows.Single(r => r["shot"]?.ToString() == id);

    private static JsonObject Cut(List<JsonObject> rows, string id) => rows.Single(r => r["cut"]?.ToString() == id);

    private static Dictionary<string, ScreeningStoredKind> With(string kind, ScreeningStoredKind row)
    {
        var stored = WithAll();
        stored[kind] = row;
        return stored;
    }

    private static Dictionary<string, ScreeningStoredKind> Without(string kind)
    {
        var stored = WithAll();
        stored.Remove(kind);
        return stored;
    }

    [Fact]
    public void Cut_quality_is_on_every_boundary_row_and_the_clean_candidates_are_listed_in_their_shot()
    {
        var rows = Rows(WithAll());

        Cut(rows, "s1|s2")["cp"]!.ToString().Should().Be("c1 clean 0.90 2.8-3.2 cut");
        Cut(rows, "s2|s3")["cp"]!.ToString().Should().Be("c5 risky 0.20 5.9-6.4 dissolve");
        Cut(rows, "s3|s4")["cp"]!.ToString().Should().Be("none");
        Shot(rows, "s1")["cp"]!.AsArray().Select(n => n!.ToString()).Should().Equal("c2 1.5 clean 0.80 1.4-1.7 pause,sentEnd");
        Shot(rows, "s2")["cp"].Should().BeNull();
        Shot(rows, "s1")["nc"]!.AsArray().Select(n => n!.ToString()).Should().Equal("1-1.4 word", "2.8-3 transition:dissolve");
        Shot(rows, "s2")["nc"]!.AsArray().Select(n => n!.ToString()).Should().Equal("3-3.4 transition:dissolve");
    }

    [Fact]
    public void The_header_counts_the_usable_and_risky_candidates_it_does_not_list_and_the_no_cut_ranges()
    {
        var header = Rows(WithAll())[0];

        header["cutpoints"]!["hiddenUsable"]!.GetValue<int>().Should().Be(1);
        header["cutpoints"]!["hiddenRisky"]!.GetValue<int>().Should().Be(1);
        header["cutpoints"]!["noCutRanges"]!.GetValue<int>().Should().Be(3);
        header["inputs"]!["ready"]!.AsArray().Select(n => n!.ToString()).Should().Contain("cutpoints");
    }

    [Fact]
    public void Without_a_stored_cutpoints_row_no_row_carries_cut_quality_and_the_header_says_not_stored()
    {
        var rows = Rows(Without(MediaAnalysisKinds.Cutpoints));

        rows.Any(r => r["cp"] is not null || r["nc"] is not null).Should().BeFalse();
        rows[0]["inputs"]!["notMeasured"]!["cutpoints"]!.ToString().Should().Be("not stored");
        rows[0].ContainsKey("cutpoints").Should().BeFalse();
    }

    [Theory]
    [InlineData("{not json")]
    [InlineData("{\"version\":\"cutpoints-0\",\"candidates\":[],\"noCut\":[]}")]
    [InlineData("{\"version\":\"cutpoints-1\"}")]
    public void A_cutpoints_row_that_cannot_be_read_is_named_unreadable_with_a_code_and_never_absent(string json)
    {
        var rows = Rows(With(MediaAnalysisKinds.Cutpoints, ScreeningStoredKind.Ready(json)));

        rows[0]["inputs"]!["unreadable"]!["cutpoints"]!.ToString().Should().Be("cutpoints_result_unreadable");
        rows[0]["inputs"]!["notMeasured"]!.AsObject().ContainsKey("cutpoints").Should().BeFalse();
        rows.Any(r => r["cp"] is not null).Should().BeFalse();
    }

    [Fact]
    public void A_failed_cutpoints_row_is_failed_with_its_reason()
    {
        var rows = Rows(With(MediaAnalysisKinds.Cutpoints, ScreeningStoredKind.Failed("cutpoints_decode_failed")));

        rows[0]["inputs"]!["failed"]!["cutpoints"]!.ToString().Should().Be("cutpoints_decode_failed");
    }

    [Fact]
    public void The_audio_under_each_shot_its_landmarks_and_the_tempo_line_are_carried()
    {
        var rows = Rows(WithAll());

        Shot(rows, "s1")["aud"]!["bed"]!.AsArray().Select(n => n!.ToString()).Should().Equal("music");
        Shot(rows, "s2")["aud"]!["bed"]!.AsArray().Select(n => n!.ToString()).Should().Equal("music 3-4", "speech-over-music 4-6");
        Shot(rows, "s2")["aud"]!["lm"]!.AsArray().Select(n => n!.ToString()).Should().Equal("section 4 clear");
        Shot(rows, "s3")["aud"]!["lm"]!.AsArray().Select(n => n!.ToString()).Should().Equal("rise 8.5 gentle");
        rows[0]["audio"]!.ToString().Should().Be("spans from transcript; tempo 96.2 bpm medium, not steady");
        Shot(rows, "s1")["aud"]!["silence"].Should().BeNull();
        Shot(rows, "s4")["aud"]!["silence"]!.ToJsonString().Should().Contain("g1");
    }

    [Fact]
    public void Without_a_stored_audio_row_nothing_of_it_is_carried_and_the_header_says_not_stored()
    {
        var rows = Rows(Without(MediaAnalysisKinds.Audio));

        rows.Any(r => r["aud"]?["bed"] is not null || r["aud"]?["lm"] is not null).Should().BeFalse();
        rows[0]["inputs"]!["notMeasured"]!["audio"]!.ToString().Should().Be("not stored");
        rows[0].ContainsKey("audio").Should().BeFalse();
    }

    [Theory]
    [InlineData("{not json")]
    [InlineData("{\"version\":2}")]
    public void An_audio_row_that_cannot_be_read_is_named_unreadable_with_a_code(string json)
    {
        var rows = Rows(With(MediaAnalysisKinds.Audio, ScreeningStoredKind.Ready(json)));

        rows[0]["inputs"]!["unreadable"]!["audio"]!.ToString().Should().Be("audio_result_unreadable");
        rows.Any(r => r["aud"]?["bed"] is not null).Should().BeFalse();
    }

    [Fact]
    public void A_truncated_audio_row_is_read_and_marked_incomplete()
    {
        var rows = Rows(With(MediaAnalysisKinds.Audio, ScreeningStoredKind.Ready(Audio(truncated: true))));

        rows[0]["inputs"]!["incomplete"]!["audio"]!.ToString().Should().Contain("cut short");
        Shot(rows, "s1")["aud"]!["bed"].Should().NotBeNull();
    }

    [Fact]
    public void On_screen_text_is_listed_in_the_shot_where_it_starts_as_time_role_and_text()
    {
        var rows = Rows(WithAll());

        Shot(rows, "s1")["txt"]!.ToJsonString().Should().Be("[[0.5,2,\"title\",\"TITOLO\"]]");
        Shot(rows, "s2")["txt"]!.ToJsonString().Should().Be("[[3.5,5,\"caption\",\"Ciao a tutti\"]]");
        rows[0]["text"]!["lines"]!.GetValue<int>().Should().Be(3);
        rows[0]["text"]!["unreadable"]!.GetValue<int>().Should().Be(1);
        rows[0]["outsideShots"]!["text"]!.GetValue<int>().Should().Be(1);
    }

    [Fact]
    public void Without_a_stored_text_row_no_row_carries_text_and_the_header_says_not_built()
    {
        var rows = Rows(Without(MediaAnalysisKinds.Text));

        rows.Any(r => r["txt"] is not null).Should().BeFalse();
        rows[0]["inputs"]!["notMeasured"]!["text"]!.ToString().Should().Be("not built");
    }

    [Theory]
    [InlineData("{not json")]
    [InlineData("{\"summary\":null}")]
    public void A_text_row_that_cannot_be_read_is_named_unreadable_with_a_code(string json)
    {
        var rows = Rows(With(MediaAnalysisKinds.Text, ScreeningStoredKind.Ready(json)));

        rows[0]["inputs"]!["unreadable"]!["text"]!.ToString().Should().Be("text_result_unreadable");
        rows.Any(r => r["txt"] is not null).Should().BeFalse();
    }

    [Fact]
    public void The_tool_path_fences_the_on_screen_text_and_the_word_across_a_cut_and_nothing_else_in_the_text_rows()
    {
        var rows = Rows(WithAll());
        var shot = JsonNode.Parse(Shot(rows, "s1").ToJsonString())!;

        var fenced = TimelineAnalysisFence.Item("screening", shot)!.AsObject();

        fenced["txt"]![0]![3]!.ToString().Should().Be("<untrusted>TITOLO</untrusted>");
        fenced["txt"]![0]![2]!.ToString().Should().Be("title");
        var cut = TimelineAnalysisFence.Item("screening", JsonNode.Parse(Cut(rows, "s1|s2").ToJsonString()))!.AsObject();
        cut["cp"]!.ToString().Should().Be("c1 clean 0.90 2.8-3.2 cut");
        cut["speechAcross"]!.ToString().Should().Be("<untrusted>w4 2.7-3.2 Benvenuti</untrusted>");
    }

    [Fact]
    public void The_timebase_says_frame_exact_only_when_transitions_are_stored()
    {
        var approximate = Rows(WithAll())[0];
        approximate["film"]!["times"]!.ToString().Should().StartWith("approximate");
        approximate["film"]!["fps"]!.GetValue<double>().Should().Be(30);
        approximate["film"]!["frames"]!.GetValue<int>().Should().Be(360);
        approximate["film"]!["durationSec"]!.GetValue<double>().Should().Be(12);

        var stored = WithAll();
        stored[MediaAnalysisKinds.Transitions] = ScreeningStoredKind.Ready(ScreeningTransitionsFixture.Result());
        Rows(stored)[0]["film"]!["times"]!.ToString().Should().StartWith("frame exact");
    }

    [Theory]
    [InlineData("cutpoints", "{}")]
    [InlineData("cutpoints", "null")]
    [InlineData("cutpoints", "{\"version\":\"cutpoints-1\",\"candidates\":null,\"noCut\":null}")]
    [InlineData("cutpoints", "{\"version\":\"cutpoints-1\",\"candidates\":[null],\"noCut\":[null]}")]
    [InlineData("cutpoints", "[]")]
    [InlineData("audio", "{}")]
    [InlineData("audio", "null")]
    [InlineData("audio", "{\"spans\":[],\"events\":[],\"tempo\":{}}")]
    [InlineData("audio", "{\"spans\":[null],\"events\":[null],\"tempo\":{},\"binDbfs\":[],\"seconds\":[]}")]
    [InlineData("audio", "{\"spans\":null,\"events\":null,\"tempo\":null,\"binDbfs\":null,\"seconds\":null}")]
    [InlineData("audio", "[]")]
    [InlineData("text", "{}")]
    [InlineData("text", "null")]
    [InlineData("text", "{\"items\":null}")]
    [InlineData("text", "{\"items\":[null]}")]
    [InlineData("text", "[]")]
    [InlineData("transitions", "{}")]
    [InlineData("transitions", "null")]
    [InlineData("transitions", "{\"shots\":null,\"boundaries\":null}")]
    [InlineData("transitions", "{\"shots\":[null],\"boundaries\":[null]}")]
    [InlineData("transitions", "{\"shots\":[],\"boundaries\":[null]}")]
    [InlineData("transitions", "[]")]
    public void Probe_wrong_shape(string kind, string json)
    {
        var stored = WithAll();
        stored[kind] = ScreeningStoredKind.Ready(json);
        List<JsonObject>? rows = null;
        Exception? thrown = null;
        try { rows = Rows(stored); } catch (Exception e) { thrown = e; }
        thrown.Should().BeNull(thrown?.GetType().Name + " " + thrown?.Message);
        var inputs = rows![0]["inputs"]!.AsObject();
        inputs.ToJsonString().Should().Contain("\"" + kind + "\"");
        (inputs["notMeasured"]?[kind] is null).Should().BeTrue(inputs.ToJsonString());
        (inputs["unreadable"]?[kind] is not null).Should().BeTrue(inputs.ToJsonString());
    }

    [Theory]
    [InlineData(1.0, 1)]
    [InlineData(600.0, 400)]
    public void Probe_dense_and_short(double seconds, int shots)
    {
        var stored = WithAll();
        double len = seconds / shots;
        stored[MediaAnalysisKinds.Shots] = ScreeningStoredKind.Ready(ScreeningFixtures.Shots([.. Enumerable.Range(0, shots).Select(i => (i * len, (i + 1) * len))]));
        var a = ScreeningJoin.Build(stored, null, double.NegativeInfinity, double.PositiveInfinity);
        var b = ScreeningJoin.Build(stored, null, double.NegativeInfinity, double.PositiveInfinity);
        string.Join("\n", a.Rows.Select(r => r.GetRawText())).Should().Be(string.Join("\n", b.Rows.Select(r => r.GetRawText())));
        string all = string.Join("\n", a.Rows.Select(r => r.GetRawText()));
        all.Should().NotContain("NaN").And.NotContain("Infinity");
        int body = a.Rows.Count - 1;
        var seen = new List<string>();
        string? cursor = "0";
        int pages = 0;
        while (cursor is not null)
        {
            var page = ScreeningPaging.Page(a, int.Parse(cursor), 1);
            page.Rows[0].GetRawText().Should().Contain("\"legend\"");
            seen.AddRange(page.Rows.Skip(1).Select(r => r.GetRawText()));
            cursor = page.NextCursor;
            (++pages).Should().BeLessThan(body + 3);
        }
        seen.Should().Equal(a.Rows.Skip(1).Select(r => r.GetRawText()));
        var tiny = ScreeningJoin.Build(stored, null, double.NegativeInfinity, double.PositiveInfinity, 10);
        tiny.Rows.Count.Should().Be(a.Rows.Count);
        cursor = "0";
        pages = 0;
        var seenTiny = new List<string>();
        while (cursor is not null)
        {
            var page = ScreeningPaging.Page(tiny, int.Parse(cursor), 50, 10);
            page.Rows.Count.Should().BeGreaterThan(1);
            seenTiny.AddRange(page.Rows.Skip(1).Select(r => r.GetRawText()));
            cursor = page.NextCursor;
            (++pages).Should().BeLessThan(body + 3);
        }
        seenTiny.Should().HaveCount(body);
    }

    [Fact]
    public void Probe_empty_items()
    {
        var stored = WithAll();
        stored[MediaAnalysisKinds.Text] = ScreeningStoredKind.Ready("{\"items\":[]}");
        var rows = Rows(stored);
        rows[0]["inputs"]!["ready"]!.ToJsonString().Should().Contain("text");
        rows.Any(r => r["txt"] is not null).Should().BeFalse();
        var none = new Dictionary<string, ScreeningStoredKind>();
        var doc = ScreeningJoin.Build(none, null, double.NegativeInfinity, double.PositiveInfinity);
        doc.Rows[0].GetRawText().Should().Contain("cutpoints").And.Contain("text");
    }

}
