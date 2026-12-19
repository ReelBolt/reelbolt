using System.Text.Json;
using System.Text.Json.Nodes;
using ReelBolt.Shared.Analysis;
using ReelBolt.Shared.Data.Models;

namespace ReelBolt.Engine.Local.Tests;

internal static class ScreeningExtraFixtures
{
    public static string Candidate(string id, double time, string grade, double score, object reasons, double? from = null, double? to = null) =>
        JsonSerializer.Serialize(new
        {
            id,
            timeSec = time,
            frame = (int)Math.Round(time * 30),
            score,
            grade,
            sides = "both",
            reasons,
            anchors = Array.Empty<string>(),
            windowStartSec = from,
            windowEndSec = to
        });

    public static string NoCut(double start, double end, string reason) =>
        JsonSerializer.Serialize(new { startSec = start, endSec = end, reason, scope = "audio", sure = 0.9, count = 1 });

    public static string Cutpoints(IEnumerable<string> candidates, IEnumerable<string> noCut, string version = "cutpoints-1") =>
        "{\"version\":\"" + version + "\",\"mediaKey\":\"0123456789abcdef\",\"durationSec\":12,\"fps\":30,\"inputs\":[],"
        + "\"candidates\":[" + string.Join(',', candidates) + "],\"noCut\":[" + string.Join(',', noCut) + "],"
        + "\"counts\":{\"clean\":0,\"usable\":0,\"risky\":0,\"noCutRanges\":0,\"noCutSec\":0,\"noCutShare\":0,\"suppressedInsideNoCut\":0},\"notes\":[]}";

    public static string Cutpoints() => Cutpoints(
        [
            Candidate("c1", 3.0, "clean", 0.9, new { shotBoundary = true, transitionType = "cut" }, 2.8, 3.2),
            Candidate("c2", 1.5, "clean", 0.8, new { dipDb = 20, widthMs = 200, sentenceEnd = true }, 1.4, 1.7),
            Candidate("c3", 2.0, "usable", 0.4, new { gapMs = 200 }, 1.9, 2.1),
            Candidate("c4", 2.2, "risky", 0.1, new { insideWord = true }),
            Candidate("c5", 6.0, "risky", 0.2, new { shotBoundary = true, transitionType = "dissolve" }, 5.9, 6.4)
        ],
        [NoCut(1.0, 1.4, "word"), NoCut(2.8, 3.4, "transition:dissolve")]);

    public static string Audio(bool truncated = false) =>
        JsonSerializer.Serialize(new
        {
            version = 2,
            durationSec = 12.0,
            analysedSec = 12.0,
            binMs = 100,
            binDbfs = Enumerable.Repeat(-30.0, 120),
            seconds = Enumerable.Range(0, 12).Select(_ => new { pulse = 0.5, zcr = 0.05 }),
            spans = new object[]
            {
                new { label = "music", startSec = 0.0, endSec = 4.0, confidence = 0.8 },
                new { label = "speech-over-music", startSec = 4.0, endSec = 12.0, confidence = 0.7 }
            },
            events = new object[]
            {
                new { type = "section", timeSec = 4.0, strength = "clear", confidence = 0.8 },
                new { type = "rise", timeSec = 8.5, strength = "gentle", confidence = 0.5 }
            },
            tempo = new { measured = true, bpm = 96.21, confidence = 0.3, steady = false, word = "medium", reason = "The beats are not steady." },
            truncated,
            spanEvidence = "transcript"
        });

    public static string Text() =>
        JsonSerializer.Serialize(new
        {
            items = new object[]
            {
                Item("x1", 0.5, 2.0, "TITOLO", "title"),
                Item("x2", 3.5, 5.0, "Ciao a tutti", "caption"),
                Item("x3", 6.2, 7.0, null, "unreadable"),
                Item("x4", 20.0, 21.0, "outside", "caption")
            },
            summary = (object?)null
        });

    private static object Item(string id, double start, double end, string? text, string role) => new
    {
        id,
        startSec = start,
        endSec = end,
        startFrame = (int)(start * 30),
        endFrame = (int)(end * 30),
        precisionFrames = 1,
        text,
        role,
        box = new { x = 0.1, y = 0.8, w = 0.6, h = 0.08 },
        confidence = 0.9,
        readFrom = "vis"
    };

    public static Dictionary<string, string> FilmWithAllInputs()
    {
        var film = ScreeningFixtures.Film();
        film[MediaAnalysisKinds.Cutpoints] = Cutpoints();
        film[MediaAnalysisKinds.Audio] = Audio();
        film[MediaAnalysisKinds.Text] = Text();
        return film;
    }

    public static Dictionary<string, ScreeningStoredKind> WithAll() =>
        FilmWithAllInputs().ToDictionary(p => p.Key, p => ScreeningStoredKind.Ready(p.Value));
}
