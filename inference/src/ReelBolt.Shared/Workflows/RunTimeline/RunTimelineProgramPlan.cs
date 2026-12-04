using ReelBolt.Shared.Editing;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ReelBolt.Shared.Workflows.RunTimeline;

/// <summary>
/// What a timeline-edition compile resolved for the whole program (the music level, the start and end fades, each seam's treatment), kept in
/// the compile's own output so every later fold of the run (a resume, a change, a replay) lays them out as the compile did. Written only by a
/// timeline-edition compile that resolved any; every other compile output is unchanged. A timeline-edition compile output that used one of
/// them but has no such member was written before it existed, and its film is refused
/// (<see cref="RunTimelineGraphics.MissingCode"/>) rather than made from a guess.
/// </summary>
public static class RunTimelineProgramPlan
{
    /// <summary>The compile output member holding the plan.</summary>
    public const string Member = "programPlan";

    /// <summary>The plain sentence of the refusal; it names the sound level, the fades and the transitions.</summary>
    public const string MissingMessage =
        "The music volume, the start and end fades or the transitions between shots in this run were made before the timeline kept them, so the film was not rendered from it. Run the compile step again.";

    /// <summary>The longest seam duration, in seconds, a kept plan may hold (the compile's own longest transition is 1.2 s).</summary>
    public const double MaxSeamDurationSec = 10;

    /// <summary>The longest seam overlap, in seconds, a kept plan may hold.</summary>
    public const double MaxSeamOverlapSec = 10;

    /// <summary>The lowest music level, in dB, a kept plan may hold (the compile accepts -40).</summary>
    public const double MinMusicGainDb = -60;

    /// <summary>The highest music level, in dB, a kept plan may hold (the compile accepts +6).</summary>
    public const double MaxMusicGainDb = 12;

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    /// <summary>Writes the member into <paramref name="output"/>. The compile decides whether it has a plan to keep: a plan with nothing in it still says the output was written after the member existed.</summary>
    public static void Write(JsonObject output, AnchorProgramPlan plan)
    {
        output[Member] = JsonSerializer.SerializeToNode(plan, Options);
    }

    /// <summary>The kept plan of a compile output, or null when it has no such member (or it is unreadable).</summary>
    public static AnchorProgramPlan? Read(string? outputJson)
    {
        if (Parse(outputJson) is not { } o || o[Member] is not JsonObject node) return null;
        try
        {
            AnchorProgramPlan? plan = node.Deserialize<AnchorProgramPlan>(Options);
            if (plan is null) return null;
            bool musicOk = plan.MusicGainDb is not { } g || (double.IsFinite(g) && g >= MinMusicGainDb && g <= MaxMusicGainDb);
            bool fadeOk = plan.Fade is not { } f || (double.IsFinite(f.VideoInSec) && double.IsFinite(f.VideoOutSec) && double.IsFinite(f.AudioInSec)
                && double.IsFinite(f.AudioOutSec) && f.VideoInSec >= 0 && f.VideoOutSec >= 0 && f.AudioInSec >= 0 && f.AudioOutSec >= 0
                && (f.Color is "black" or "white"));
            AnchorSeam[] seams = [.. (plan.Seams ?? []).Where(s => s is { SpanId.Length: > 0 } && double.IsFinite(s.DurationSec) && double.IsFinite(s.OverlapSec)
                && s.DurationSec >= 0 && s.OverlapSec >= 0 && s.DurationSec <= MaxSeamDurationSec && s.OverlapSec <= MaxSeamOverlapSec && s.Treatment is "audioOnly" or "dipCut" or "blend")];
            bool layoutOk = plan.AudioLayout is null || ProgramAudioLayout.Words.Contains(plan.AudioLayout);
            return musicOk && fadeOk && layoutOk ? plan with { Seams = seams } : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// True when the output keeps a plan that cannot be read back whole: a value past its bound, an unknown sound layout, a value that is not
    /// finite, or a seam that is not understood. The render refuses such a film instead of laying it out without the plan.
    /// </summary>
    public static bool IsRefused(string? outputJson)
    {
        if (Parse(outputJson) is not { } o || o[Member] is not JsonObject node) return false;
        try
        {
            AnchorProgramPlan? raw = node.Deserialize<AnchorProgramPlan>(Options);
            if (raw is null) return true;
            AnchorProgramPlan? read = Read(outputJson);
            return read is null || read.Seams.Count != (raw.Seams?.Count ?? 0);
        }
        catch (JsonException)
        {
            return true;
        }
    }

    /// <summary>
    /// True when the output used the music level, the fades or the transitions but does not keep the plan (written before the member existed).
    /// </summary>
    public static bool IsMissing(string? outputJson)
    {
        if (Parse(outputJson) is not { } o || o[Member] is not null) return false;
        bool fades = o["programFade"] is JsonObject;
        bool music = o["music"] is JsonObject m && m["gain"] is JsonObject g && g["source"] is JsonValue s && s.TryGetValue(out string? src) && src == "absolute";
        bool seams = o["transitions"] is JsonObject t && t["treatments"] is JsonObject treatments
            && treatments.Any(kv => !string.Equals(kv.Key, "HardCut", StringComparison.OrdinalIgnoreCase)
                && kv.Value is JsonValue c && c.TryGetValue(out int count) && count > 0);
        return fades || music || seams;
    }

    private static JsonObject? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            return JsonNode.Parse(json) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
