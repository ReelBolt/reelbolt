using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using ReelBolt.Shared.Analysis;
using ReelBolt.Shared.Data.Models;
using Xunit;
using static ReelBolt.Engine.Local.Tests.ScreeningFixtures;

namespace ReelBolt.Engine.Local.Tests;

public sealed class ScreeningTransitionsJoinTests
{
    private static string Transitions() => TransitionsResultBuilder.Serialize(TransitionsResultBuilder.Build(
        new TransitionAnalysis(
            360,
            [
                new TransitionCandidate(TransitionTypes.Cut, 89, 90, 0.9, TransitionEffect.Split, new Dictionary<string, double>()),
                new TransitionCandidate(TransitionTypes.Flash, 120, 122, 0.8, TransitionEffect.None, new Dictionary<string, double>()),
                new TransitionCandidate(TransitionTypes.Dissolve, 179, 190, 0.8, TransitionEffect.Split, new Dictionary<string, double>()),
            ],
            [new TransitionShotFrames(0, 89), new TransitionShotFrames(90, 179), new TransitionShotFrames(190, 359)]),
        30, 1, 0, []));

    private static List<JsonObject> Rows(Dictionary<string, ScreeningStoredKind> stored) =>
        [.. ScreeningJoin.Build(stored, null, double.NegativeInfinity, double.PositiveInfinity).Rows.Select(r => JsonNode.Parse(r.GetRawText())!.AsObject())];

    private static Dictionary<string, ScreeningStoredKind> WithTransitions(ScreeningStoredKind kind)
    {
        var stored = FilmStored();
        stored[MediaAnalysisKinds.Transitions] = kind;
        return stored;
    }

    [Fact]
    public void A_stored_transitions_kind_gives_the_shot_rows_and_types_the_cut_rows_frame_exact()
    {
        var rows = Rows(WithTransitions(ScreeningStoredKind.Ready(Transitions())));

        rows[0]["shotsFrom"]!.ToString().Should().Be("transitions: frame exact");
        rows.Where(r => r["shot"] is not null).Select(r => r["shot"]!.ToString()).Should().Equal("s1", "s2", "s3");
        rows.First(r => r["shot"]?.ToString() == "s2")["f"]!.ToJsonString().Should().Be("[90,180]");
        var firstCut = rows.First(r => r["cut"]?.ToString() == "s1|s2");
        firstCut["transition"]!.ToString().Should().Be("cut 0.90");
        rows.First(r => r["cut"]?.ToString() == "s2|s3")["transition"]!.ToString().Should().StartWith("dissolve f179-190 ");
        rows.First(r => r["shot"]?.ToString() == "s2")["transitions"]!.AsArray()[0]!.ToString().Should().StartWith("flash f120-122 ");
        ((JsonArray)rows[0]["inputs"]!["ready"]!).Select(n => n!.ToString()).Should().Contain("transitions");
    }

    [Fact]
    public void Without_a_stored_transitions_kind_the_stored_shots_are_used_and_the_header_says_so()
    {
        var rows = Rows(WithTransitions(ScreeningStoredKind.NotMeasured("not stored")));

        rows[0]["shotsFrom"]!.ToString().Should().Be("shots");
        rows[0]["inputs"]!["notMeasured"]!["transitions"]!.ToString().Should().Be("not stored");
        rows.Where(r => r["shot"] is not null).Should().HaveCount(4);
        rows.Any(r => r["transition"] is not null).Should().BeFalse();
    }

    [Fact]
    public void A_failed_transitions_kind_is_named_failed_and_the_shots_still_read()
    {
        var rows = Rows(WithTransitions(ScreeningStoredKind.Failed("transitions_decode_failed")));

        rows[0]["inputs"]!["failed"]!["transitions"]!.ToString().Should().Be("transitions_decode_failed");
        rows.Where(r => r["shot"] is not null).Should().HaveCount(4);
    }

    [Fact]
    public void An_unreadable_transitions_result_is_named_unreadable_not_silently_dropped()
    {
        var rows = Rows(WithTransitions(ScreeningStoredKind.Ready("{not json")));

        rows[0]["inputs"]!["unreadable"]!["transitions"]!.ToString().Should().Be("transitions_result_unreadable");
    }

    [Fact]
    public void Without_the_transitions_key_in_the_input_the_header_is_what_it_was()
    {
        var rows = Rows(FilmStored());

        rows[0].ContainsKey("shotsFrom").Should().BeFalse();
        rows[0]["inputs"]!["notMeasured"]!["transitions"]!.ToString().Should().Be("not stored");
    }
}
