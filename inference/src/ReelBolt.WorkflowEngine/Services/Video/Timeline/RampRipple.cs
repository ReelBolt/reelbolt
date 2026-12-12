using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.WorkflowEngine.Services.Video.TimelineRender;

namespace ReelBolt.WorkflowEngine.Services.Video.Timeline;

/// <summary>
/// S13: applies a compile-style <see cref="RampTimeline"/> to a document, the way the render plan retimes the whole composed program.
/// A document stores output positions, so a ramp is a ripple: every media clip is cut at the ramp's window edges and each piece plays
/// at its window's rate (a freeze becomes a held-frame clip on picture tracks and a gap on sound tracks), and every other item
/// (captions, titles, overlays, markers, keyframes) moves through the same input-to-output mapping, so everything after a ramp shifts by
/// the length the ramp adds or removes and an item inside a window stretches with it. Pure; the identity timeline returns the document.
/// </summary>
internal static class RampRipple
{
    // Audio can follow a rate only inside this range (the compile's own limit, SpeedRampPlanner.MinAudioRate/MaxAudioRate).
    private const double MinAudio = SpeedRampPlanner.MinAudioRate;
    private const double MaxAudio = SpeedRampPlanner.MaxAudioRate;

    internal static EditTimeline Apply(EditTimeline document, RampTimeline timeline, ICollection<Guid>? dropped = null)
    {
        if (timeline.IsIdentity) return document;

        // An editor-authored speedRamp is bladed into constant-rate clips first, so a split never leaves the same ramp on two pieces.
        // Only the ones a compile window touches: the rest keep their ramp for the renderer.
        double rate = document.Settings.Rate.Num / (double)document.Settings.Rate.Den;
        document = SpeedRampExpander.Expand(document, c => Touches(c, timeline, rate));

        double fps = document.Settings.Rate.Num / (double)document.Settings.Rate.Den;
        long Map(long frame) => (long)Math.Round(timeline.MapToOutput(frame / fps) * fps, MidpointRounding.AwayFromZero);
        long FrameOf(double sec) => (long)Math.Round(sec * fps, MidpointRounding.AwayFromZero);

        Dictionary<Guid, List<Guid>> pieces = [];
        List<Track> tracks = [];
        foreach (Track track in document.Tracks)
        {
            bool audio = track.Kind == TrackKind.Audio;
            List<Item> items = [];
            for (int index = 0; index < track.Items.Count; index++)
            {
                Item item = track.Items[index];
                if (item is MediaClip clip)
                {
                    // A piece stretched to one frame must not run into the next item on the track.
                    long? limit = index + 1 < track.Items.Count ? Map(track.Items[index + 1].RecordIn) : null;
                    List<Item> parts = Split(clip, audio, timeline, fps, Map, FrameOf, limit).ToList();
                    if (parts.Count == 0) dropped?.Add(clip.Id);
                    if (parts.Count != 1 || parts[0].Id != clip.Id) pieces[clip.Id] = parts.Select(i => i.Id).ToList();
                    items.AddRange(parts);
                }
                else
                    items.Add(Move(item, Map(item.RecordIn), Math.Max(Map(item.RecordIn) + 1, Map(item.RecordOut)), Map));
            }

            // The track fader and duck envelopes are keyed in program frames too: they move through the same mapping.
            tracks.Add(track with
            {
                Items = items,
                GainDb = RemapKeyed(track.GainDb, Map),
                Duck = RemapKeyed(track.Duck, Map),
                MutedSpans = RemapSpans(track.MutedSpans, Map)
            });
        }

        List<Marker> markers = document.Markers.Select(m => m with { Frame = Map(m.Frame) }).ToList();

        // A colour group names its clips by id: it follows every piece a clip became.
        IReadOnlyList<ColorGroup>? groups = document.ColorGroups?
            .Select(g => new ColorGroup(g.Id, g.Name, g.ClipIds.SelectMany(id => pieces.TryGetValue(id, out List<Guid>? ids) ? ids : [id]).ToList(), g.Grade, g.LookGroupId))
            .ToList();
        EditRange? inOut = document.InOut is { } io ? new EditRange(Map(io.InFrame), Math.Max(Map(io.InFrame) + 1, Map(io.OutFrame))) : null;
        return new EditTimeline(document.Id, document.ProjectId, document.Name, document.Settings, tracks, markers, inOut, document.Seed, groups, document.Sequences, document.Buses, document.Annotations);
    }

    private static IEnumerable<Item> Split(MediaClip c, bool audioTrack, RampTimeline timeline, double fps, Func<long, long> map, Func<double, long> frameOf, long? limit)
    {
        List<(int Index, long In, long Out, long SourceIn, double Rate, bool Hold)> parts = [];
        for (int i = 0; i < timeline.Pieces.Count; i++)
        {
            RampPiece piece = timeline.Pieces[i];
            if (piece.IsFreeze)
            {
                long at = frameOf(piece.SrcStart);
                if (audioTrack || c.RecordIn > at || at >= c.RecordOut) continue;
                long held = c.Hold ? c.SourceIn : c.Reverse ? c.SourceIn + (long)Math.Round((c.RecordOut - at) * c.PlaybackRate) : c.SourceIn + (long)Math.Round((at - c.RecordIn) * c.PlaybackRate);
                long hIn = frameOf(piece.OutStart);
                long hOut = Math.Max(hIn + 1, frameOf(piece.OutEnd));
                parts.Add((i, hIn, hOut, held, c.PlaybackRate, true));
                continue;
            }

            long a = Math.Max(c.RecordIn, frameOf(piece.SrcStart));
            long b = Math.Min(c.RecordOut, frameOf(piece.SrcEnd));
            if (b <= a) continue;

            long outA = PieceOut(piece, a, fps), outB = PieceOut(piece, b, fps);
            // A clip of a frame or two inside a fast window keeps one frame, if the next clip on its track starts after it; else it is dropped.
            if (outB <= outA)
            {
                if (limit is { } next && outA + 1 > next) continue;
                outB = outA + 1;
            }

            double rate = c.Hold ? c.PlaybackRate : c.PlaybackRate * piece.Rate;
            // The compile's audio can follow a rate only inside [0.25, 4]; outside it the sound is silent, so the piece is left out.
            if (audioTrack && (rate < MinAudio - 1e-9 || rate > MaxAudio + 1e-9)) continue;
            long sourceIn = c.Hold ? c.SourceIn : c.Reverse
                ? c.SourceIn + (long)Math.Round((c.RecordOut - b) * c.PlaybackRate)
                : c.SourceIn + (long)Math.Round((a - c.RecordIn) * c.PlaybackRate);
            parts.Add((i, outA, outB, sourceIn, rate, c.Hold));
        }

        if (parts.Count == 0)
            return [];

        // Rounding must never overlap two pieces of one clip: each starts at or after the previous end.
        for (int k = 1; k < parts.Count; k++)
        {
            var prev = parts[k - 1];
            var cur = parts[k];
            if (cur.In < prev.Out) parts[k] = (cur.Index, prev.Out, Math.Max(prev.Out + 1, cur.Out), cur.SourceIn, cur.Rate, cur.Hold);
        }

        // The intra-clip pass can push a piece's end past where the next clip on the track starts: clamp to it after that pass, dropping a piece it empties.
        if (limit is { } trackNext)
        {
            for (int k = parts.Count - 1; k >= 0; k--)
            {
                var part = parts[k];
                if (part.Out > trackNext) part = (part.Index, part.In, trackNext, part.SourceIn, part.Rate, part.Hold);
                if (part.Out <= part.In) parts.RemoveAt(k);
                else parts[k] = part;
            }

            if (parts.Count == 0) return [];
        }

        List<Item> result = [];
        for (int k = 0; k < parts.Count; k++)
        {
            var p = parts[k];
            bool first = k == 0, last = k == parts.Count - 1;
            bool freezePart = p.Hold && !c.Hold;
            JsonObject node = ToNode(c);
            RemapKeys(node, map);
            node["id"] = first ? c.Id.ToString() : DerivedId(c.Id, p.Index).ToString();
            node["recordIn"] = p.In;
            node["recordOut"] = p.Out;
            node["sourceIn"] = p.SourceIn;
            if (c.ReframeZoompan is { } track)
            {
                double pieceStart = (p.SourceIn - c.SourceIn) / fps;
                double pieceEnd = pieceStart + ((p.Out - p.In) * p.Rate / fps);
                ReframeZoompanTrack? sliced = track.Slice(pieceStart, pieceEnd);
                node["reframeZoompan"] = sliced is null ? null : JsonSerializer.SerializeToNode(sliced, EditTimelineJson.Options);
            }

            node["playbackRate"] = Math.Round(p.Rate, 6);
            node["hold"] = p.Hold;
            node["fadeInFrames"] = first && !freezePart ? Math.Min(c.FadeInFrames, p.Out - p.In) : 0;
            node["fadeOutFrames"] = last && !freezePart ? Math.Min(c.FadeOutFrames, p.Out - p.In) : 0;
            // A link names a picture/sound pair: every piece is suffixed with its ramp piece index (the same for both partners, even when one
            // of them has no piece in a freeze); a held frame has no sound partner, so it carries no link.
            if (c.LinkId is { } link) node["linkId"] = freezePart ? null : PieceLink(link, p.Index);
            result.Add(JsonSerializer.Deserialize<Item>(node, EditTimelineJson.Options)!);
        }

        return result;
    }

    /// <summary>Whether a compile window (a rate other than 1, or a freeze) falls inside the clip.</summary>
    private static bool Touches(MediaClip c, RampTimeline timeline, double fps)
    {
        double from = c.RecordIn / fps, to = c.RecordOut / fps;
        return timeline.Pieces.Any(p => p.IsFreeze
            ? p.SrcStart >= from && p.SrcStart < to
            : Math.Abs(p.Rate - 1.0) > 1e-9 && p.SrcStart < to && p.SrcEnd > from);
    }

    private static long PieceOut(RampPiece piece, long frame, double fps)
    {
        double sec = piece.OutStart + (frame / fps - piece.SrcStart) * (piece.OutDuration / (piece.SrcEnd - piece.SrcStart));
        return (long)Math.Round(sec * fps, MidpointRounding.AwayFromZero);
    }

    private static Item Move(Item item, long recordIn, long recordOut, Func<long, long> map)
    {
        JsonObject node = ToNode(item);
        RemapKeys(node, map);
        node["recordIn"] = recordIn;
        node["recordOut"] = recordOut;
        return JsonSerializer.Deserialize<Item>(node, EditTimelineJson.Options)!;
    }

    /// <summary>A keyed channel with its frames mapped; keys on one mapped frame collapse to the last, so frames stay strictly increasing.</summary>
    private static Keyframed<double>? RemapKeyed(Keyframed<double>? channel, Func<long, long> map)
    {
        if (channel?.Keys is not { Count: > 0 } keys) return channel;
        List<Keyframe<double>> mapped = [];
        foreach (Keyframe<double> key in keys)
        {
            Keyframe<double> moved = new(map(key.Frame), key.Value, key.Interp);
            if (mapped.Count > 0 && mapped[^1].Frame == moved.Frame) mapped.RemoveAt(mapped.Count - 1);
            mapped.Add(moved);
        }

        return new Keyframed<double>(channel.Value, mapped);
    }

    /// <summary>A track's muted spans through the same input-to-output mapping; spans that meet collapse and an emptied one is dropped.</summary>
    private static IReadOnlyList<MutedSpan>? RemapSpans(IReadOnlyList<MutedSpan>? spans, Func<long, long> map)
    {
        if (spans is not { Count: > 0 }) return spans;
        List<MutedSpan> mapped = [];
        foreach (MutedSpan span in spans)
        {
            long start = map(span.StartFrame);
            long end = Math.Max(start + 1, map(span.EndFrame));
            if (mapped.Count > 0 && start < mapped[^1].EndFrame) start = mapped[^1].EndFrame;
            if (end <= start) continue;
            mapped.Add(new MutedSpan(start, end));
        }

        return mapped;
    }

    private static JsonObject ToNode(Item item) => (JsonObject)JsonSerializer.SerializeToNode(item, EditTimelineJson.Options)!;

    private static void RemapKeys(JsonNode? node, Func<long, long> map)
    {
        switch (node)
        {
            case JsonObject obj:
                if (obj["keys"] is JsonArray keys && keys.Any(k => k is JsonObject o && o["frame"] is not null))
                {
                    List<JsonNode> mapped = [];
                    foreach (JsonNode? key in keys)
                    {
                        if (key is not JsonObject k || k["frame"] is not { } f) continue;
                        k["frame"] = map(f.GetValue<long>());
                        // Keys that land on one frame collapse to the last one, so the frames stay strictly increasing.
                        if (mapped.Count > 0 && mapped[^1]["frame"]!.GetValue<long>() == k["frame"]!.GetValue<long>()) mapped.RemoveAt(mapped.Count - 1);
                        mapped.Add(k.DeepClone());
                    }

                    keys.Clear();
                    foreach (JsonNode key in mapped) keys.Add(key);
                }

                foreach (KeyValuePair<string, JsonNode?> child in obj.ToList())
                {
                    if (child.Key != "keys") RemapKeys(child.Value, map);
                }

                break;
            case JsonArray arr:
                foreach (JsonNode? child in arr) RemapKeys(child, map);
                break;
        }
    }

    /// <summary>The link of one ripple piece: the link ids are [A-Za-z0-9_-]{1,64}, so the piece suffix is "-r{n}" and a long link is shortened by a hash.</summary>
    private static string PieceLink(string link, int piece)
    {
        string suffix = $"-r{piece}";
        if (link.Length + suffix.Length <= 64) return link + suffix;
        string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(link)))[..32].ToLowerInvariant();
        return hash + suffix;
    }

    private static Guid DerivedId(Guid id, int piece) =>
        new(SHA256.HashData(Encoding.UTF8.GetBytes($"ramp-ripple:{id:N}:{piece}")).AsSpan(0, 16));
}
