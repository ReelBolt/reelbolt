using System.Text.Json;
using ReelBolt.Shared.Data.Models;

namespace ReelBolt.Shared.Analysis;

/// <summary>One windowed read of a stored per-shot or per-line kind: its entries exactly as stored, in time order.</summary>
public sealed record ScreeningKindPage(IReadOnlyList<JsonElement> Items, int StoredCount, bool Truncated, bool Degraded);

/// <summary>The stored kinds the screening switch makes readable (<c>shot_captions</c>, <c>shot_look</c>, <c>subtitle_track</c>), parsed once for both readers.</summary>
public static class ScreeningKindItems
{
    public static string ArrayName(string kind) => kind == MediaAnalysisKinds.SubtitleTrack ? "lines" : "shots";

    public static string Label(string kind) => kind switch
    {
        MediaAnalysisKinds.ShotCaptions => "shot captions",
        MediaAnalysisKinds.ShotLook => "shot look",
        MediaAnalysisKinds.SubtitleTrack => "subtitle track",
        _ => kind
    };

    public static string ItemWord(string kind) => kind switch
    {
        MediaAnalysisKinds.ShotCaptions => "captioned shots",
        MediaAnalysisKinds.ShotLook => "shot looks",
        MediaAnalysisKinds.SubtitleTrack => "subtitle lines",
        _ => "items"
    };

    public static ScreeningKindPage Read(string kind, string json, double from, double to)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty(ArrayName(kind), out JsonElement array) || array.ValueKind != JsonValueKind.Array)
        {
            throw new JsonException("The stored result has no entries list.");
        }

        List<(double Start, JsonElement Item)> items = [];
        int stored = 0;
        bool degraded = false;
        foreach (JsonElement entry in array.EnumerateArray())
        {
            stored++;
            if (entry.ValueKind == JsonValueKind.Object
                && Number(entry, "startSec", out double start)
                && Number(entry, "endSec", out double end)
                && end >= start)
            {
                if (end > from && start < to) items.Add((start, entry.Clone()));
            }
            else
            {
                degraded = true;
            }
        }

        bool truncated = root.TryGetProperty("truncated", out JsonElement flag) && flag.ValueKind == JsonValueKind.True;
        return new ScreeningKindPage([.. items.OrderBy(i => i.Start).Select(i => i.Item)], stored, truncated, degraded);
    }

    private static bool Number(JsonElement element, string name, out double value)
    {
        value = 0;
        return element.TryGetProperty(name, out JsonElement property)
            && property.ValueKind == JsonValueKind.Number
            && property.TryGetDouble(out value)
            && double.IsFinite(value);
    }
}

/// <summary>The words an agent is told about the screening kinds in the <c>GetMediaAnalysis</c> tool description while the switch is on.</summary>
public static class ScreeningToolText
{
    public const string GetMediaAnalysis =
        "With the screening switch on, three more stored kinds can be read: shot_captions (what each shot shows), shot_look " +
        "(brightness and colour words per shot) and subtitle_track (the file's own caption lines). The kind screening reads the whole " +
        "film in time order as one answer: a header row (duration, frame rate, and for every input ready, notMeasured or failed with " +
        "its reason) and then SHOT rows interleaved with BOUNDARY rows. A shot row carries its id (s1, s2..), times and frame " +
        "numbers, the caption fields, look, motion, strong events, the speech inside it with word ids (w1..) and the pauses, " +
        "each value grouped by where it came from (vis, px, asr, aud, file). A boundary row says what continues across the cut: a " +
        "word being spoken, a pause, a silence, a beat within 80 ms, and how clean a cut there would be (cp). When the cutpoints, " +
        "audio and text kinds are stored, shot rows also carry the clean cut candidates (cp), the no-cut ranges (nc), what plays under " +
        "the shot (aud bed and landmarks) and the on-screen text (txt); the header says which inputs were present. A field missing from a row means its input is ready and found " +
        "nothing; an input that is notMeasured is never silently left out. Use fromSec/toSec and cursor to read a long film in parts; " +
        "a row is never split across pages.";
}
