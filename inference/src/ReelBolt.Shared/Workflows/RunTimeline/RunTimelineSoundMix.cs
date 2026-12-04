using System.Text.Json;
using System.Text.Json.Nodes;

namespace ReelBolt.Shared.Workflows.RunTimeline;

/// <summary>
/// The sound-effect cues (and, with them, the music bed) a timeline-edition compile resolved, kept in the compile's own output so every later
/// fold lays them at the level, length and fade the compile used. Written only by a timeline-edition compile that mixed such sound.
/// </summary>
public static class RunTimelineSoundMix
{
    /// <summary>The compile output member holding the sound mix.</summary>
    public const string Member = "soundMix";

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    /// <summary>Writes the member into <paramref name="output"/>; nothing when there is neither a cue nor a bed.</summary>
    public static void Write(JsonObject output, AnchorSoundMix mix)
    {
        if (mix.Sfx.Count == 0 && mix.Music is null) return;
        output[Member] = JsonSerializer.SerializeToNode(mix, Options);
    }

    /// <summary>The kept mix of a compile output, or null when it has no such member or it is unreadable. A cue with a value that is not finite is refused whole.</summary>
    public static AnchorSoundMix? Read(string? outputJson)
    {
        if (string.IsNullOrWhiteSpace(outputJson)) return null;
        try
        {
            if (JsonNode.Parse(outputJson) is not JsonObject o || o[Member] is not JsonObject node) return null;
            AnchorSoundMix? mix = node.Deserialize<AnchorSoundMix>(Options);
            if (mix?.Sfx is null) return null;
            bool cues = mix.Sfx.All(c => !string.IsNullOrWhiteSpace(c.SfxId) && !string.IsNullOrWhiteSpace(c.AnchorId)
                && double.IsFinite(c.GainDb) && double.IsFinite(c.PlaySec) && c.PlaySec > 0 && double.IsFinite(c.FadeOutSec) && c.FadeOutSec >= 0
                && double.IsFinite(c.StartSec) && c.StartSec >= 0);
            bool bed = mix.Music is not { } m || (!string.IsNullOrWhiteSpace(m.TrackId)
                && new[] { m.BedGainDb, m.DuckGainDb, m.RampSec, m.FadeInSec, m.FadeOutSec, m.PlayEndSec, m.StartShiftSec }.All(double.IsFinite)
                && m.RampSec >= 0 && m.FadeInSec >= 0 && m.FadeOutSec >= 0 && m.PlayEndSec > 0 && m.LiftWindows is not null
                && m.LiftWindows.All(w => double.IsFinite(w.StartSec) && double.IsFinite(w.EndSec) && w.EndSec > w.StartSec));
            return cues && bed ? mix : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
