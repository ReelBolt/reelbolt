using System.Text.Json.Nodes;

namespace ReelBolt.Engine.Agentic;

/// <summary>
/// Fences the media-derived text of the screening kinds on the tool path the way <c>ReadProjectTranscript</c> fences words:
/// each text leaf becomes <c>&lt;untrusted&gt;...&lt;/untrusted&gt;</c>. Numbers, ids, times and the words the detectors
/// generate are left alone. The REST reads stay raw, as they do for every existing kind.
/// </summary>
public static class TimelineAnalysisFence
{
    private const string ShotCaptions = "shot_captions";
    private const string SubtitleTrack = "subtitle_track";
    private const string Screening = "screening";
    private const int LeafMax = 400;
    private const int SpeechMax = 2000;
    private const int TextPosition = 3;

    public static bool Fences(string kind) =>
        kind is ShotCaptions or SubtitleTrack or Screening;

    public static JsonNode? Item(string kind, JsonNode? item)
    {
        if (item is not JsonObject row)
            return item;
        switch (kind)
        {
            case ShotCaptions:
                FenceLeaves(row, LeafMax);
                break;
            case SubtitleTrack:
                FenceField(row, "text", LeafMax);
                break;
            case Screening:
                ScreeningRow(row);
                break;
        }

        return row;
    }

    private static void ScreeningRow(JsonObject row)
    {
        if (row["vis"] is JsonObject vis && !IsNoCaptionMarker(vis))
            FenceLeaves(vis, LeafMax);
        if (row["asr"] is JsonObject asr)
            FenceField(asr, "speech", SpeechMax);
        if (row["file"] is JsonObject file && file["subtitles"] is JsonArray lines)
        {
            foreach (JsonNode? line in lines)
            {
                if (line is JsonObject lineObject)
                    FenceField(lineObject, "text", LeafMax);
            }
        }

        FenceField(row, "speechAcross", LeafMax);
        if (row["txt"] is JsonArray texts)
        {
            foreach (JsonNode? entry in texts)
            {
                if (entry is JsonArray parts && parts.Count > TextPosition && parts[TextPosition] is { } text && FenceNode(text, LeafMax) is { } fenced)
                    parts[TextPosition] = fenced;
            }
        }
    }

    private static bool IsNoCaptionMarker(JsonObject vis) =>
        vis.Count == 1 && vis["caption"] is JsonValue marker && marker.TryGetValue(out string? text) && text == "none";

    private static void FenceField(JsonObject owner, string name, int max)
    {
        if (owner[name] is { } value)
            Replace(owner, name, value, max);
    }

    private static void Replace(JsonObject owner, string name, JsonNode value, int max)
    {
        JsonNode? fenced = FenceNode(value, max);
        if (!ReferenceEquals(fenced, value))
            owner[name] = fenced;
    }

    private static void FenceLeaves(JsonObject owner, int max)
    {
        foreach (string name in owner.Select(p => p.Key).ToList())
        {
            if (owner[name] is { } value)
                Replace(owner, name, value, max);
        }
    }

    private static JsonNode? FenceNode(JsonNode node, int max)
    {
        switch (node)
        {
            case JsonValue value when value.TryGetValue(out string? text):
                return JsonValue.Create(TimelineAnswers.Fence(text, max));
            case JsonArray array:
                for (int i = 0; i < array.Count; i++)
                {
                    if (array[i] is { } element && FenceNode(element, max) is { } fenced && !ReferenceEquals(fenced, element))
                        array[i] = fenced;
                }

                return array;
            case JsonObject nested:
                FenceLeaves(nested, max);
                return nested;
            default:
                return node;
        }
    }
}
