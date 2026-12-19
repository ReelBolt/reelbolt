using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using ReelBolt.Shared.Analysis;
using ReelBolt.Shared.Data.Models;
using Xunit;
using static ReelBolt.Engine.Local.Tests.ScreeningExtraFixtures;
using static ReelBolt.Engine.Local.Tests.ScreeningFixtures;

namespace ReelBolt.Engine.Local.Tests;

public sealed class ScreeningDenseFilmTests
{
    private const double FilmSec = 90.0;

    private static Dictionary<string, ScreeningStoredKind> Dense(
        int words = 220, int texts = 60, int candidates = 150, int noCuts = 80, int spans = 15, int shots = 30)
    {
        var (Shots, ShotSec) = (shots, FilmSec / shots);
        var ranges = Enumerable.Range(0, Shots).Select(i => (i * ShotSec, (i + 1) * ShotSec)).ToArray();
        var captions = Captions([.. ranges.Select((r, i) => Caption(r.Item1, r.Item2, $"A person {i} walks across a bright room and looks at the camera", "lively"))]);
        var wordList = Enumerable.Range(0, words)
            .Select(i => ($"parola{i}", 0.2 + i * (Shots * ShotSec - 1) / words, 0.2 + i * (Shots * ShotSec - 1) / words + 0.2))
            .Select(w => (w.Item1 + (w.Item1.EndsWith('9') ? "." : string.Empty), w.Item2, w.Item3))
            .ToList();
        var film = new Dictionary<string, string>
        {
            [MediaAnalysisKinds.Shots] = ScreeningFixtures.Shots(ranges),
            [MediaAnalysisKinds.ShotCaptions] = captions,
            [MediaAnalysisKinds.ShotLook] = Looks([.. ranges.Select(r => (r.Item1, r.Item2, "balanced light", "cool tones"))]),
            [MediaAnalysisKinds.Transcript] = Transcript(wordList),
            [MediaAnalysisKinds.Silence] = Silence(Shots * ShotSec, (10.0, 10.4), (40.0, 40.5)),
            [MediaAnalysisKinds.Motion] = Motion([.. ranges.Select(r => (r.Item1, r.Item2, 8.0, "medium"))]),
            [MediaAnalysisKinds.Events] = Events(30, (int)(Shots * ShotSec * 30), ("e1", "camera_move_start", 5.0, 0.9, null), ("e2", "appear", 20.0, 0.9, null)),
            [MediaAnalysisKinds.Cutpoints] = DenseCutpoints(candidates, noCuts, shots),
            [MediaAnalysisKinds.Audio] = DenseAudio(spans, shots),
            [MediaAnalysisKinds.Text] = DenseText(texts)
        };
        return film.ToDictionary(p => p.Key, p => ScreeningStoredKind.Ready(p.Value));
    }

    private static string DenseCutpoints(int count, int noCuts, int Shots)
    {
        var ShotSec = FilmSec / Shots;
        var total = Shots * ShotSec;
        var boundaries = Enumerable.Range(1, Shots - 1).Select(i => Candidate($"c{i}", i * ShotSec, "clean", 0.8, new { shotBoundary = true, transitionType = "cut" }, i * ShotSec - 0.2, i * ShotSec + 0.2));
        var others = Enumerable.Range(0, count - (Shots - 1)).Select(i =>
            Candidate($"c{100 + i}", 0.1 + i * (total - 0.2) / count, i % 4 == 0 ? "clean" : i % 4 == 1 ? "usable" : "risky", i % 4 == 0 ? 0.7 : 0.2,
                new { dipDb = 18, widthMs = 220, sentenceEnd = i % 8 == 0 }, 0.05 + i * (total - 0.2) / count, 0.3 + i * (total - 0.2) / count));
        var ranges = Enumerable.Range(0, noCuts).Select(i => NoCut(0.5 + i * (total - 1) / noCuts, 0.5 + i * (total - 1) / noCuts + 0.3, "word"));
        return Cutpoints([.. boundaries, .. others], [.. ranges]);
    }

    private static string DenseAudio(int spans, int Shots)
    {
        var ShotSec = FilmSec / Shots;
        return JsonSerializer.Serialize(new
        {
            version = 2,
            durationSec = Shots * ShotSec,
            analysedSec = Shots * ShotSec,
            binMs = 100,
            binDbfs = Enumerable.Repeat(-30.0, (int)(Shots * ShotSec * 10)),
            seconds = Enumerable.Range(0, (int)(Shots * ShotSec)).Select(_ => new { pulse = 0.5, zcr = 0.05 }),
            spans = Enumerable.Range(0, spans).Select(i => new { label = i % 2 == 0 ? "music" : "speech-over-music", startSec = i * Shots * ShotSec / spans, endSec = (i + 1) * Shots * ShotSec / spans, confidence = 0.7 }),
            events = Enumerable.Range(0, 8).Select(i => new { type = "rise", timeSec = 5.0 + i * 10, strength = "gentle", confidence = 0.5 }),
            tempo = new { measured = true, bpm = 96.2, confidence = 0.3, steady = false, word = "medium", reason = "not steady" },
            truncated = false,
            spanEvidence = "transcript"
        });
    }

    private static string DenseText(int count) =>
        JsonSerializer.Serialize(new
        {
            items = Enumerable.Range(0, count).Select(i => new
            {
                id = $"x{i}",
                startSec = i * 1.4,
                endSec = i * 1.4 + 1.2,
                startFrame = 0,
                endFrame = 0,
                precisionFrames = 1,
                text = i % 3 == 0 ? "TITOLO DELLA SCENA" : "Una frase breve",
                role = i % 3 == 0 ? "title" : "caption",
                box = new { x = 0.1, y = 0.8, w = 0.6, h = 0.08 },
                confidence = 0.9,
                readFrom = "vis"
            }),
            summary = (object?)null
        });

    private static int ToolPathCharacters(ScreeningPage page) =>
        page.Rows.Sum(r => ReelBolt.Engine.Agentic.TimelineAnalysisFence.Item("screening", JsonNode.Parse(r.GetRawText()))!
            .ToJsonString(new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }).Length);

    [Fact]
    public void A_ninety_second_film_of_twelve_shots_with_every_input_fits_one_page_on_the_tool_path()
    {
        var document = ScreeningJoin.Build(Dense(words: 60, texts: 12, candidates: 30, noCuts: 15, spans: 8, shots: 12));

        var page = ScreeningPaging.Page(document, 0, 200);

        page.HasMore.Should().BeFalse(ToolPathCharacters(ScreeningPaging.Page(document, 0, 100000, 10_000_000)).ToString());
        ToolPathCharacters(page).Should().BeLessThanOrEqualTo(ScreeningJoin.PageBudgetCharacters);
        JsonNode.Parse(page.Rows[0].GetRawText())!["inputs"]!["ready"]!.AsArray().Select(n => n!.ToString())
            .Should().Contain(["cutpoints", "audio", "text"]);
    }

    [Fact]
    public void A_ninety_second_film_at_the_full_density_is_two_pages_each_under_the_budget_and_each_self_describing()
    {
        var document = ScreeningJoin.Build(Dense());
        var pages = new List<ScreeningPage>();
        var offset = 0;
        while (true)
        {
            var page = ScreeningPaging.Page(document, offset, 200);
            pages.Add(page);
            if (!page.HasMore) break;
            offset = int.Parse(page.NextCursor!);
        }

        pages.Should().HaveCount(2);
        pages.Should().OnlyContain(p => ToolPathCharacters(p) <= ScreeningJoin.PageBudgetCharacters);
        pages.Select(p => JsonNode.Parse(p.Rows[0].GetRawText())!["legend"]!.ToString()).Distinct().Should().ContainSingle();
        pages.Sum(p => p.Rows.Count - 1).Should().Be(document.Rows.Count - 1);
    }

    [Fact]
    public void A_film_too_dense_for_one_page_is_paged_with_the_legend_and_the_row_range_on_every_page_and_no_row_lost()
    {
        var document = ScreeningJoin.Build(Dense(words: 600, texts: 240, candidates: 400, noCuts: 240), null, double.NegativeInfinity, double.PositiveInfinity);
        var body = document.Rows.Skip(1).Select(r => r.GetRawText()).ToList();
        var seen = new List<string>();
        var offset = 0;
        var pages = 0;

        for (; pages < 50; pages++)
        {
            var page = ScreeningPaging.Page(document, offset, 200);
            var header = JsonNode.Parse(page.Rows[0].GetRawText())!.AsObject();
            header["legend"]!.ToString().Should().Contain("cp on a shot");
            header["inputs"].Should().NotBeNull();
            header["page"]!.ToString().Should().Be($"rows {offset + 1}-{offset + page.Rows.Count - 1} of {body.Count}");
            ToolPathCharacters(page).Should().BeLessThanOrEqualTo(ScreeningJoin.PageBudgetCharacters);
            seen.AddRange(page.Rows.Skip(1).Select(r => r.GetRawText()));
            if (!page.HasMore) break;
            page.NextCursor.Should().Be((offset + page.Rows.Count - 1).ToString());
            offset = int.Parse(page.NextCursor!);
        }

        pages.Should().BeGreaterThan(0);
        seen.Should().Equal(body);
    }

    [Fact]
    public void A_page_that_starts_on_a_cut_row_still_names_what_is_in_the_header_and_the_cursor_continues_at_a_row_boundary()
    {
        var document = ScreeningJoin.Build(Dense(words: 600, texts: 240, candidates: 400, noCuts: 240));

        var first = ScreeningPaging.Page(document, 0, 200);
        first.HasMore.Should().BeTrue();
        var second = ScreeningPaging.Page(document, int.Parse(first.NextCursor!), 200);

        second.Rows[1].GetRawText().Should().Be(document.Rows[int.Parse(first.NextCursor!) + 1].GetRawText());
        JsonNode.Parse(second.Rows[0].GetRawText())!["page"]!.ToString().Should().StartWith($"rows {int.Parse(first.NextCursor!) + 1}-");
    }
}
