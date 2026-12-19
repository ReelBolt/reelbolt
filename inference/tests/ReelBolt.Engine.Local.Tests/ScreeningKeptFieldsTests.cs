using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using ReelBolt.Shared.Analysis;
using ReelBolt.Shared.Data.Models;
using Xunit;
using static ReelBolt.Engine.Local.Tests.ScreeningFixtures;

namespace ReelBolt.Engine.Local.Tests;

public sealed class ScreeningKeptFieldsTests
{
    private static List<JsonObject> Rows(ScreeningDocument document) => [.. document.Rows.Select(r => JsonNode.Parse(r.GetRawText())!.AsObject())];

    private static string SpeakerTranscript(bool? provided, params (string Text, double Start, double End, string? Speaker)[] words) =>
        Json(new
        {
            language = "en",
            words = words.Select(w => new { text = w.Text, startSec = w.Start, endSec = w.End, estimated = false, speaker = w.Speaker }),
            truncated = false,
            speakerLabelsProvided = provided
        });

    private static ScreeningDocument Join(string transcript)
    {
        var film = Film();
        film[MediaAnalysisKinds.Transcript] = transcript;
        return ScreeningJoin.Build(film.ToDictionary(p => p.Key, p => ScreeningStoredKind.Ready(p.Value)), null, double.NegativeInfinity, double.PositiveInfinity);
    }

    private static string Speakers(ScreeningDocument document) => Rows(document)[0]["speakers"]!.GetValue<string>();

    [Fact]
    public void Every_kept_caption_field_is_read_into_the_shot_row_when_present_and_absent_ones_leave_no_trace()
    {
        var film = Film();
        film[MediaAnalysisKinds.ShotCaptions] = Captions(new JsonObject
        {
            ["startSec"] = 0,
            ["endSec"] = 3,
            ["summary"] = "A harbour.",
            ["subjects"] = new JsonArray("boats"),
            ["mood"] = "calm",
            ["action"] = "boats rock",
            ["setting"] = "harbour",
            ["shotScale"] = "wide",
            ["cameraAngle"] = "eye level",
            ["onScreenText"] = new JsonArray("Titolo"),
            ["framing"] = "centred",
            ["technicalIssues"] = new JsonArray("slight blur")
        });

        var rows = Rows(ScreeningJoin.Build(film.ToDictionary(p => p.Key, p => ScreeningStoredKind.Ready(p.Value)), null, double.NegativeInfinity, double.PositiveInfinity));

        var vis = rows.First(r => r["shot"]?.ToString() == "s1")["vis"]!.AsObject();
        vis["action"]!.ToString().Should().Be("boats rock");
        vis["setting"]!.ToString().Should().Be("harbour");
        vis["shotScale"]!.ToString().Should().Be("wide");
        vis["cameraAngle"]!.ToString().Should().Be("eye level");
        vis["onScreenText"]!.ToJsonString().Should().Be("[\"Titolo\"]");
        vis["framing"]!.ToString().Should().Be("centred");
        vis["technicalIssues"]!.ToJsonString().Should().Be("[\"slight blur\"]");
        vis.ContainsKey("tags").Should().BeFalse();
        vis.ContainsKey("lighting").Should().BeFalse();
    }

    [Fact]
    public void A_speaker_change_is_shown_on_the_speech_lines_and_splits_a_line()
    {
        var document = Join(SpeakerTranscript(true,
            ("Hello", 0.5, 0.9, "A"), ("there", 0.95, 1.2, "A"), ("Hi", 1.25, 1.5, "B"), ("friend", 1.55, 1.9, "B"),
            ("Benvenuti", 2.7, 3.2, "B"), ("nel", 3.4, 3.6, "A")));

        var first = Rows(document).First(r => r["shot"]?.ToString() == "s1")["asr"]!["speech"]!.AsArray().Select(l => l!.ToString()).ToList();

        first.Should().Equal("w1-w2 0.5-1.2 [A] Hello there", "w3-w4 1.25-1.9 [B] Hi friend", "w5 2.7-3.2 Benvenuti");
        Speakers(document).Should().Be("2 speakers");
    }

    [Fact]
    public void Speaker_labels_not_provided_is_distinct_from_one_speaker_and_from_a_row_that_never_recorded_them()
    {
        Speakers(Join(SpeakerTranscript(false, ("a", 0.5, 0.9, null)))).Should().StartWith("labels not provided");
        Speakers(Join(SpeakerTranscript(true, ("a", 0.5, 0.9, "A"), ("b", 1.0, 1.2, "A")))).Should().Be("1 speaker");
        Speakers(Join(SpeakerTranscript(null, ("a", 0.5, 0.9, null)))).Should().StartWith("not recorded");
        var plain = Rows(Join(SpeakerTranscript(false, ("a", 0.5, 0.9, null))))
            .First(r => r["shot"]?.ToString() == "s1")["asr"]!["speech"]!.AsArray()[0]!.ToString();
        plain.Should().NotContain("[");
    }
}
