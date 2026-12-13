using System.Text.Json;
using System.Text.Json.Nodes;

namespace ReelBolt.Shared.Editing;

/// <summary>
/// The one shape of a camera-audio companion: a <see cref="MediaClip"/> on an audio track carrying the same
/// source and range as the placed picture, linked to it through <see cref="MediaClip.LinkId"/>.
/// </summary>
public static class AudioCompanionBuilder
{
    /// <summary>The link id a placed picture and its companion share: the picture's own, or its id as the stable default.</summary>
    public static string LinkIdFor(MediaClip picture) =>
        picture.LinkId is { Length: > 0 } link ? link : picture.Id.ToString("N");

    /// <summary>The companion clip for <paramref name="picture"/>; its id is derived from the picture's so a retry adds none.</summary>
    public static MediaClip CompanionOf(MediaClip picture, string linkId) =>
        new(
            TimelineFlattener.DeriveId(picture.Id, "audio"),
            picture.Name,
            picture.RecordIn,
            picture.RecordOut,
            picture.AssetRef,
            picture.SourceIn,
            picture.PlaybackRate,
            true,
            picture.Provenance,
            picture.GainDb,
            Reverse: picture.Reverse,
            FadeInFrames: picture.FadeInFrames,
            FadeOutFrames: picture.FadeOutFrames,
            ChannelMap: picture.ChannelMap,
            LinkId: linkId,
            InputProfile: picture.InputProfile);

    /// <summary>The <c>insert</c> op that places a companion clip on <paramref name="trackId"/>.</summary>
    public static JsonObject InsertOp(string trackId, MediaClip companion, long index) => new()
    {
        ["type"] = "insert",
        ["trackId"] = trackId,
        ["index"] = index,
        ["item"] = JsonSerializer.SerializeToNode<Item>(companion, EditTimelineJson.Options),
    };
}
