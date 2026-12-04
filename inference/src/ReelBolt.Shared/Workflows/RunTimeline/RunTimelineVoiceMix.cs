using System.Text.Json;
using System.Text.Json.Nodes;

namespace ReelBolt.Shared.Workflows.RunTimeline;

/// <summary>
/// The spoken lines a timeline-edition compile placed and what it did to the film's own sound under them (the duck and mute windows, the dip
/// and the ramp), kept in the compile's own output so every later fold of the run lays them out as the compile did. Written only by a
/// timeline-edition compile that placed lines or gated the dialogue; every other compile output is unchanged.
/// </summary>
public static class RunTimelineVoiceMix
{
    /// <summary>The compile output member holding the voice mix.</summary>
    public const string Member = "voiceMix";

    /// <summary>The plain sentence of the refusal; it names the voice-over and the pick-up lines.</summary>
    public const string MissingMessage =
        "The voice-over or pick-up lines in this run were made before the timeline kept them, so the film was not rendered from it. Run the compile step again.";

    /// <summary>The step failure code of a refused voice: the Voiceover step's own (a user-input failure, never refunded).</summary>
    public const string ConsentCode = "VOICE_CONSENT_MISSING";

    /// <summary>The plain sentence when a spoken line cannot be used (its voice may no longer be used, or the line is gone from the project).</summary>
    public const string LineGoneMessage =
        "A voiceover line of this film cannot be used: the voice it was spoken in may no longer be used, or the line is no longer in the project, so the film was not made. Run the steps that speak the lines again with a voice you may use.";

    /// <summary>True when any kept line has no file of the run (never registered, or deleted from the project since). A stored compile result is no reuse of such a line.</summary>
    public static bool AnyLineGone(AnchorVoiceMix? mix, IReadOnlySet<Guid> presentFileIds) =>
        mix is not null && mix.Lines.Any(l => l.FileId == Guid.Empty || !presentFileIds.Contains(l.FileId));

    /// <summary>The <see cref="AnchorVoiceLine.Voice"/> of a line spoken in a library or other vendor voice that no project voice of the run names.</summary>
    public const string LibraryVoice = "library";

    /// <summary>
    /// True when a kept line was spoken in a project voice that may not be spoken now (revoked, past its retention, or deleted), or names no voice at all.
    /// The voice is the one recorded on the line when it was registered, so moving or renaming the file changes nothing; whether the file's row is still
    /// there is not asked here. A line recorded as <see cref="LibraryVoice"/> belongs to no clone.
    /// </summary>
    public static bool AnyLineRefused(IEnumerable<AnchorVoiceLine> lines, IReadOnlyDictionary<Guid, Data.Models.ProjectVoice> voices, DateTime utcNow) =>
        lines.Any(l => string.IsNullOrWhiteSpace(l.Voice)
            || (!string.Equals(l.Voice, LibraryVoice, StringComparison.Ordinal)
                && !(Guid.TryParse(l.Voice, out Guid voice) && voices.TryGetValue(voice, out Data.Models.ProjectVoice? row) && row.IsSelectable(utcNow))));

    /// <summary>
    /// True when a spoken-line file placed in the document by hand (one the compile did not keep) lies in the folder of a project voice that may not be
    /// spoken now, or outside every line folder (a moved line of unknown voice). A file in the library folder is not refused.
    /// </summary>
    public static bool AnyHandPlacedRefused(Guid projectId, IEnumerable<string> storageKeys, IReadOnlyDictionary<Guid, Data.Models.ProjectVoice> voices, DateTime utcNow) =>
        storageKeys.Any(key => Data.Models.VoiceLineStorage.VoiceOf(projectId, key) is { } voice
            ? !voices.TryGetValue(voice, out Data.Models.ProjectVoice? row) || !row.IsSelectable(utcNow)
            : !key.StartsWith(Data.Models.VoiceLineStorage.ObjectPrefix(projectId, null), StringComparison.Ordinal));

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    /// <summary>Writes the member into <paramref name="output"/>; nothing when there is neither a line nor a gate.</summary>
    public static void Write(JsonObject output, AnchorVoiceMix mix)
    {
        if (mix.Lines.Count == 0 && mix.Gate is null && mix.HoldSec <= 0) return;
        output[Member] = JsonSerializer.SerializeToNode(mix, Options);
    }

    /// <summary>The kept mix of a compile output, or null when it has no such member (or it is unreadable). A malformed line or window is refused whole.</summary>
    public static AnchorVoiceMix? Read(string? outputJson)
    {
        if (Parse(outputJson) is not { } o || o[Member] is not JsonObject node) return null;
        try
        {
            AnchorVoiceMix? mix = node.Deserialize<AnchorVoiceMix>(Options);
            if (mix is null) return null;
            bool lines = mix.Lines.All(l => !string.IsNullOrWhiteSpace(l.LineId) && double.IsFinite(l.StartSec) && l.StartSec >= 0 && double.IsFinite(l.DurationSec) && l.DurationSec > 0);
            bool gate = mix.Gate is not { } g || (double.IsFinite(g.DuckGainDb) && g.RampMs >= 0
                && g.DuckWindows.Concat(g.MuteWindows).All(w => double.IsFinite(w.StartSec) && double.IsFinite(w.EndSec) && w.EndSec > w.StartSec));
            return lines && gate && double.IsFinite(mix.HoldSec) && mix.HoldSec >= 0 ? mix : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>True when the output placed voice-over or pick-up lines but does not keep them (written before the member existed).</summary>
    public static bool IsMissing(string? outputJson) =>
        Parse(outputJson) is { } o && o[Member] is null
        && (Applied(o["voiceover"]) || Applied(o["pickups"]));

    private static bool Applied(JsonNode? node) =>
        node is JsonObject n && n["appliedLineCount"] is JsonValue v && v.TryGetValue(out int count) && count > 0;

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
