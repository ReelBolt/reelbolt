using System.Text.Json;

namespace ReelBolt.Shared.Analysis;

/// <summary>
/// Reads the stored results of the other kinds into scorer inputs, by field name and defensively: a result that cannot be read is
/// named failed, never an empty claim. Anchor ids follow the existing catalogue: words <c>w{n}</c> over the non-blank words in start
/// order, shots <c>s{n}</c>, silences <c>g{n}</c>, both in stored order.
/// </summary>
public static class CutPointStoredInputs
{
    public static CutPointInputs Assemble(
        string mediaKey,
        double durationSec,
        double? fps,
        CutPointEnvelope? envelope,
        IReadOnlyDictionary<string, string> stored,
        ISet<string> failed)
    {
        double? storedFps = null;
        IReadOnlyList<CutPointWord>? words = null;
        IReadOnlyList<CutPointSpan>? gaps = null;
        IReadOnlyList<CutPointSpan>? silences = null;
        IReadOnlyList<CutPointSpan>? shots = null;
        IReadOnlyList<CutPointBoundary>? transitions = null;
        CutPointBeats? beats = null;
        IReadOnlyList<CutPointMotion>? motion = null;
        IReadOnlyList<CutPointEvent>? events = null;
        IReadOnlyList<CutPointText>? texts = null;
        HashSet<string> readNotUsed = [];

        void Read(string kind, string input, Action<JsonElement> parse)
        {
            if (!stored.TryGetValue(kind, out string? json))
            {
                return;
            }

            try
            {
                parse(StoredRowShape.Root(json));
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException or KeyNotFoundException)
            {
                failed.Add(input);
            }
        }

        Read("transcript", CutPointInputNames.Transcript, root =>
        {
            words = ReadWords(root);
            gaps = root.TryGetProperty("gaps", out JsonElement g) && g.ValueKind == JsonValueKind.Array
                ? g.EnumerateArray().Select((x, i) => new CutPointSpan("gap" + (i + 1), Num(x, "startSec"), Num(x, "endSec"))).ToList()
                : null;
        });
        Read("silence", CutPointInputNames.Silence, root => silences = Spans(root, "ranges", "g"));
        Read("shots", CutPointInputNames.Shots, root => shots = Spans(root, "shots", "s"));
        Read("transitions", CutPointInputNames.Transitions, root =>
        {
            transitions = Items(root, "boundaries")
                .Select(b => new CutPointBoundary(Str(b, "type") ?? "unknown", Num(b, "startSec"), Num(b, "endSec"), Num(b, "confidence")))
                .ToList();
            if (root.TryGetProperty("fps", out JsonElement f) && f.TryGetDouble(out double v) && v > 0)
            {
                storedFps = v;
            }
        });
        Read("beats", CutPointInputNames.Beats, root => beats = new CutPointBeats(
            Items(root, "beatTimesSec").Select(t => t.GetDouble()).ToList(),
            (int)Num(root, "beatsPerBar"),
            (int)Num(root, "firstDownbeatIndex"),
            Num(root, "confidence"),
            root.TryGetProperty("steady", out JsonElement s) && s.ValueKind == JsonValueKind.True));
        Read("motion", CutPointInputNames.Motion, root => motion = Items(root, "windows")
            .Select(w => new CutPointMotion(Num(w, "startSec"), Num(w, "endSec"), Str(w, "motionClass") ?? string.Empty, Num(w, "mean")))
            .ToList());
        Read("events", CutPointInputNames.Events, root =>
        {
            double eventFps = root.TryGetProperty("fps", out JsonElement f) && f.TryGetDouble(out double v) && v > 0 ? v : 0;
            storedFps ??= eventFps > 0 ? eventFps : null;
            events = Items(root, "events")
                .Select((e, i) => new CutPointEvent(
                    Str(e, "id") ?? "e" + (i + 1),
                    Str(e, "type") ?? string.Empty,
                    Num(e, "timeSec"),
                    e.TryGetProperty("endFrame", out JsonElement end) && end.TryGetDouble(out double endFrame) && eventFps > 0 ? endFrame / eventFps : null))
                .ToList();
        });
        Read("text", CutPointInputNames.Text, root => texts = Items(root, "items")
            .Select((t, i) => new CutPointText(Str(t, "id") ?? "t" + (i + 1), Num(t, "startSec"), Num(t, "endSec")))
            .ToList());
        Read("audio", CutPointInputNames.Audio, _ => readNotUsed.Add(CutPointInputNames.Audio));

        return new CutPointInputs(
            mediaKey,
            durationSec,
            fps ?? storedFps,
            envelope,
            words,
            gaps,
            silences,
            shots,
            transitions,
            beats,
            motion,
            events,
            texts,
            failed.ToHashSet(),
            readNotUsed);
    }

    private static List<CutPointWord> ReadWords(JsonElement root) =>
        Items(root, "words")
            .Where(w => !string.IsNullOrWhiteSpace(Str(w, "text")) && Has(w, "startSec") && Has(w, "endSec"))
            .OrderBy(w => Num(w, "startSec"))
            .Select((w, i) => new CutPointWord(
                "w" + (i + 1),
                Str(w, "text")!,
                Num(w, "startSec"),
                Num(w, "endSec"),
                w.TryGetProperty("estimated", out JsonElement e) && e.ValueKind == JsonValueKind.True))
            .ToList();

    private static List<CutPointSpan> Spans(JsonElement root, string array, string prefix) =>
        Items(root, array)
            .Select((r, i) => new CutPointSpan(prefix + (i + 1), Num(r, "startSec"), Num(r, "endSec")))
            .ToList();

    private static IEnumerable<JsonElement> Items(JsonElement root, string name) =>
        root.TryGetProperty(name, out JsonElement array) && array.ValueKind == JsonValueKind.Array
            ? array.EnumerateArray()
            : throw new JsonException($"The stored result has no '{name}' list.");

    private static bool Has(JsonElement e, string name) =>
        e.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out double d) && double.IsFinite(d);

    private static double Num(JsonElement e, string name) =>
        e.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out double d) ? d : 0;

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
