using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace ReelBolt.Shared.Editing;

/// <summary>
/// The one set of JSON options every stored or received edit timeline document is read with.
/// </summary>
/// <remarks>
/// Items are polymorphic, discriminated by <c>type</c>, and System.Text.Json by default refuses a
/// discriminator that is not the object's FIRST property. Two writers never put it first:
/// PostgreSQL <c>jsonb</c>, which stores object keys ordered by length (so <c>id</c> and
/// <c>name</c> always come back ahead of <c>type</c>), and the browser, whose object literals keep
/// whatever key order the code wrote. Without <see cref="JsonSerializerOptions.AllowOutOfOrderMetadataProperties"/>
/// every timeline holding a clip failed to load ("must specify a type discriminator", a 500) the
/// moment it had been saved once.
/// </remarks>
public static class EditTimelineJson
{
    private static readonly JsonSerializerOptions BaseOptions = new(JsonSerializerDefaults.Web)
    {
        AllowOutOfOrderMetadataProperties = true,
    };

    /// <summary>
    /// The options every stored document is read with. A stored <c>playbackRate</c> outside the
    /// renderer's <c>[0.1, 10]</c> range is clamped on read, so a legacy document the old engine
    /// accepted loads as the rate the renderer actually played and can be saved again; a fresh save
    /// that sets an out-of-range rate is still refused by <see cref="EditTimelineValidator"/>.
    /// </summary>
    public static readonly JsonSerializerOptions Options = new(BaseOptions)
    {
        AllowOutOfOrderMetadataProperties = true,
        Converters = { new StoredTimelineConverter() },
    };

    /// <summary>The raw bind options, without the stored-read normalization (the PATCH-body shape).</summary>
    public static readonly JsonSerializerOptions BodyOptions = BaseOptions;

    private sealed class StoredTimelineConverter : JsonConverter<EditTimeline>
    {
        public override EditTimeline? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            using JsonDocument document = JsonDocument.ParseValue(ref reader);
            JsonNode? root = JsonNode.Parse(document.RootElement.GetRawText());
            if (root is null) return null;
            NormalizePlaybackRates(root);
            return root.Deserialize<EditTimeline>(BaseOptions);
        }

        public override void Write(Utf8JsonWriter writer, EditTimeline value, JsonSerializerOptions options) =>
            JsonSerializer.Serialize(writer, value, BaseOptions);
    }

    private static void NormalizePlaybackRates(JsonNode root)
    {
        if (root is not JsonObject document) return;
        ClampTracks(document["tracks"] as JsonArray);
        if (document["sequences"] is not JsonArray sequences) return;
        foreach (JsonNode? sequence in sequences) ClampTracks((sequence as JsonObject)?["tracks"] as JsonArray);
    }

    private static void ClampTracks(JsonArray? tracks)
    {
        if (tracks is null) return;
        foreach (JsonNode? track in tracks)
        {
            if ((track as JsonObject)?["items"] is not JsonArray items) continue;
            foreach (JsonNode? item in items) ClampPlaybackRate(item as JsonObject);
        }
    }

    private static void ClampPlaybackRate(JsonObject? item)
    {
        if (item is null || item["type"] is not JsonValue typeValue || !typeValue.TryGetValue(out string? type) || type != "mediaClip") return;
        if (item["playbackRate"] is not JsonValue value || !value.TryGetValue(out double rate)) return;
        if (double.IsFinite(rate) && rate >= EditTimelineValidator.MinPlaybackRate && rate <= EditTimelineValidator.MaxPlaybackRate) return;
        item["playbackRate"] = Math.Clamp(rate, EditTimelineValidator.MinPlaybackRate, EditTimelineValidator.MaxPlaybackRate);
    }
}
