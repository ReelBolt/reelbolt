using System.Text.Json;
using System.Text.Json.Nodes;
using ReelBolt.Shared.Analysis;
using ReelBolt.Shared.Data.Models;

namespace ReelBolt.Engine.Local.Tests;

internal static class ScreeningFixtures
{
    public static string Json(object value) => JsonSerializer.Serialize(value);

    public static string Shots(params (double Start, double End)[] ranges) =>
        Json(new { shots = ranges.Select(r => new { startSec = r.Start, endSec = r.End }), truncated = false });

    public static string Transcript(IEnumerable<(string Text, double Start, double End)> words, IEnumerable<(double Start, double End)>? gaps = null) =>
        Json(new
        {
            language = "it",
            words = words.Select(w => new { text = w.Text, startSec = w.Start, endSec = w.End, estimated = false }),
            gaps = gaps?.Select(g => new { startSec = g.Start, endSec = g.End, durationSec = g.End - g.Start }),
            truncated = false
        });

    public static string Events(double fps, int frames, params (string Id, string Type, double Time, double Strength, int? EndFrame)[] events) =>
        Json(new
        {
            fps,
            frameCount = frames,
            version = "edit-moments-1",
            suppressed = 0,
            truncated = false,
            events = events.Select(e => new
            {
                id = e.Id,
                type = e.Type,
                frame = (int)Math.Round(e.Time * fps),
                timeSec = e.Time,
                strength = e.Strength,
                confidence = 0.8,
                endFrame = e.EndFrame
            })
        });

    public static string Beats(params double[] times) =>
        Json(new
        {
            bpm = 120.0,
            beatSec = 0.5,
            beatPhaseSec = 0.0,
            barPhaseSec = 0.0,
            beatsPerBar = 4,
            beatTimesSec = times,
            firstDownbeatIndex = 0,
            durationSec = 12.0,
            analysedSec = 12.0,
            confidence = 0.9,
            steady = true,
            tempoWord = "steady",
            halfTempoScore = 0.1,
            doubleTempoScore = 0.1,
            truncated = false
        });

    public static string Silence(double duration, params (double Start, double End)[] ranges) =>
        Json(new { durationSec = duration, ranges = ranges.Select(r => new { startSec = r.Start, endSec = r.End }), truncated = false });

    public static string Motion(params (double Start, double End, double Mean, string Class)[] windows) =>
        Json(new { windows = windows.Select(w => new { startSec = w.Start, endSec = w.End, mean = w.Mean, motionClass = w.Class }), truncated = false });

    public static string Captions(params JsonObject[] shots) => new JsonObject { ["shots"] = new JsonArray([.. shots]), ["truncated"] = false }.ToJsonString();

    public static JsonObject Caption(double start, double end, string summary, string mood, params string[] subjects) => new()
    {
        ["startSec"] = start,
        ["endSec"] = end,
        ["summary"] = summary,
        ["subjects"] = new JsonArray([.. subjects.Select(s => (JsonNode)JsonValue.Create(s)!)]),
        ["mood"] = mood
    };

    public static string Looks(params (double Start, double End, string Brightness, string Colour)[] looks) =>
        Json(new { shots = looks.Select(l => new { startSec = l.Start, endSec = l.End, brightness = l.Brightness, colour = l.Colour }), truncated = false });

    public static string Subtitles(params (double Start, double End, string Text)[] lines) =>
        Json(new { lines = lines.Select(l => new { startSec = l.Start, endSec = l.End, text = l.Text }), truncated = false });

    public static Dictionary<string, ScreeningStoredKind> Only(params (string Kind, string Json)[] kinds) =>
        kinds.ToDictionary(k => k.Kind, k => ScreeningStoredKind.Ready(k.Json));

    public static Dictionary<string, string> Film()
    {
        var captions = Captions(
            Caption(0, 3, "A harbour at dawn with small boats.", "calm", "boats", "harbour").WithField("onScreenText", "Titolo"),
            Caption(3, 6, "A man speaks to camera.", "casual", "man"),
            Caption(9, 12, "Closing title over the water.", "epic", "title"));
        return new Dictionary<string, string>
        {
            [MediaAnalysisKinds.Shots] = Shots((0, 3), (3, 6), (6, 9), (9, 12)),
            [MediaAnalysisKinds.ShotCaptions] = captions,
            [MediaAnalysisKinds.ShotLook] = Looks((0, 3, "balanced light", "cool tones"), (3, 6, "bright light", "warm tones"), (6, 9, "dim light", "flat contrast"), (9, 12, "balanced light", "vivid colour")),
            [MediaAnalysisKinds.Transcript] = Transcript(
                [("Ciao", 0.5, 0.9), ("a", 0.95, 1.0), ("tutti.", 1.05, 1.5), ("Benvenuti", 2.7, 3.2), ("nel", 3.4, 3.6), ("film", 3.7, 4.0), ("Fine", 10.0, 10.4)],
                [(1.5, 2.7), (4.0, 4.1)]),
            [MediaAnalysisKinds.Silence] = Silence(12, (8.8, 9.2)),
            [MediaAnalysisKinds.Motion] = Motion((0, 1, 5.0, "low"), (1, 2, 20.0, "high"), (2, 3, 20.0, "high"), (3, 6, 10.0, "medium")),
            [MediaAnalysisKinds.Events] = Events(
                30, 360,
                ("e0", "transition", 0, 1, null), ("e1", "camera_move_start", 1.2, 0.9, null), ("e2", "change", 2.0, 0.3, null),
                ("e3", "beat", 2.5, 0.8, null), ("e4", "appear", 4.0, 0.8, null), ("e5", "transition", 6.0, 1, 220)),
            [MediaAnalysisKinds.Beats] = Beats(2.97, 3.5, 5.0),
            [MediaAnalysisKinds.SubtitleTrack] = Subtitles((0.4, 1.6, "Ciao a tutti"), (2.9, 3.3, "Benvenuti"))
        };
    }

    public static Dictionary<string, ScreeningStoredKind> FilmStored() =>
        Film().ToDictionary(p => p.Key, p => ScreeningStoredKind.Ready(p.Value));

    private static JsonObject WithField(this JsonObject node, string name, string value)
    {
        node[name] = value;
        return node;
    }
}
