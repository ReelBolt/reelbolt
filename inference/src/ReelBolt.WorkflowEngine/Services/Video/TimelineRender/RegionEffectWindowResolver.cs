using System.Globalization;
using ReelBolt.Shared.Editing;

namespace ReelBolt.WorkflowEngine.Services.Video.TimelineRender;

/// <summary>
/// S13: the optional <c>fromId</c>/<c>toId</c> window of a region effect (flash, glow, blur...). Before planning, each id is resolved
/// against the document (a marker named after it, else an item whose <c>provenance.offeredId</c> or id equals it) to that instant; the window is
/// then carried on the effect as <c>frame:N</c> tokens (or <c>never</c> when an id cannot be placed or the window is empty, like the
/// compile's <c>RegionEffectWindows</c>: held off, never silently the whole clip). The builder turns the tokens into the compile's
/// overlay <c>enable</c> gate. A document with no windows is returned as the same instance.
/// </summary>
internal static class RegionEffectWindowResolver
{
    internal const string Never = "never";
    private const string FramePrefix = "frame:";

    internal static EditTimeline Resolve(EditTimeline document)
    {
        if (!document.Tracks.Any(t => t.Items.Any(i => i is MediaClip m && HasWindow(m))))
            return document;

        // The compile anchors a window end to the EVENT's instant: a marker named after the event id holds it (the fold writes one);
        // failing that, an item that names the id (provenance.offeredId, or its own id) stands for it at its recordIn.
        Dictionary<string, long> anchors = new(StringComparer.Ordinal);
        foreach (Marker marker in document.Markers)
        {
            if (!string.IsNullOrEmpty(marker.Name)) anchors.TryAdd(marker.Name, marker.Frame);
        }
        foreach (Item item in document.Tracks.SelectMany(t => t.Items))
        {
            if (item.Provenance?.OfferedId is { Length: > 0 } offered) anchors.TryAdd(offered, item.RecordIn);
            anchors.TryAdd(item.Id.ToString(), item.RecordIn);
        }

        List<Track> tracks = [];
        foreach (Track track in document.Tracks)
        {
            List<Item> items = [];
            foreach (Item item in track.Items)
            {
                items.Add(item is MediaClip m && HasWindow(m)
                    ? SpeedRampExpander.Clone(m, m.RegionEffects!.Select(e => Resolve(e, anchors)).ToList())
                    : item);
            }

            tracks.Add(track with { Items = items });
        }

        return document with { Tracks = tracks };
    }

    /// <summary>The overlay gate for an effect whose window is already resolved to tokens; null when the effect has no window.</summary>
    internal static RegionEffectWindow? ToWindow(RegionClipEffect effect, long originFrame, double fps)
    {
        if (effect.FromId is null && effect.ToId is null) return null;
        (bool fromOk, long? from) = Parse(effect.FromId);
        (bool toOk, long? to) = Parse(effect.ToId);
        if (!fromOk || !toOk) return new RegionEffectWindow(null, null, Never: true);
        double? fromSec = from is { } f && f > originFrame ? (f - originFrame) / fps : null;
        if (to is { } t)
        {
            if (t <= originFrame) return new RegionEffectWindow(null, null, Never: true);
            return new RegionEffectWindow(fromSec, (t - originFrame) / fps);
        }

        return new RegionEffectWindow(fromSec, null);
    }

    /// <summary>The window as hash tokens relative to the region start (so a shifted region hashes the same); empty without a window.</summary>
    internal static string HashToken(RegionClipEffect effect, long regionStart)
    {
        if (effect.FromId is null && effect.ToId is null) return string.Empty;
        string Rel(string? id)
        {
            (bool ok, long? frame) = Parse(id);
            return !ok ? Never : frame is { } f ? (f - regionStart).ToString(CultureInfo.InvariantCulture) : "open";
        }

        return $"window:{Rel(effect.FromId)}:{Rel(effect.ToId)}";
    }

    private static bool HasWindow(MediaClip clip) => clip.RegionEffects is { Count: > 0 } all && all.Any(e => e is { } && (e.FromId is not null || e.ToId is not null));

    private static RegionClipEffect Resolve(RegionClipEffect e, Dictionary<string, long> anchors)
    {
        if (e.FromId is null && e.ToId is null) return e;
        string? from = Token(e.FromId, anchors);
        string? to = Token(e.ToId, anchors);
        bool empty = from is not null && to is not null && from != Never && to != Never
            && long.Parse(to[FramePrefix.Length..], CultureInfo.InvariantCulture) <= long.Parse(from[FramePrefix.Length..], CultureInfo.InvariantCulture);
        if (empty) { from = Never; to = Never; }
        return new RegionClipEffect(e.Effect, e.Strength, e.Mask, e.Enabled, from, to, e.Opacity);
    }

    private static string? Token(string? id, Dictionary<string, long> anchors) =>
        id is null ? null : anchors.TryGetValue(id, out long frame) ? FramePrefix + frame.ToString(CultureInfo.InvariantCulture) : Never;

    private static (bool Ok, long? Frame) Parse(string? token)
    {
        if (token is null) return (true, null);
        if (token.StartsWith(FramePrefix, StringComparison.Ordinal) && long.TryParse(token[FramePrefix.Length..], NumberStyles.Integer, CultureInfo.InvariantCulture, out long f))
            return (true, f);
        return (false, null);
    }
}
