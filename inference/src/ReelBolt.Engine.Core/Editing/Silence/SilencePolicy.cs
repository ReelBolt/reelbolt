using System.Text.Json.Serialization;

namespace ReelBolt.Shared.Editing.Silence;

/// <summary>How a silence gap is turned into an edit. <b>APPEND ONLY</b> - persisted by name.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<SilenceTrimMode>))]
public enum SilenceTrimMode
{
    /// <summary>The gap goes entirely and the picture ripples.</summary>
    Remove,

    /// <summary>A gap longer than the cap is shortened to it, split evenly so the kept air stays centred.</summary>
    Cap,

    /// <summary>Keep the pad either side of the speech and remove the middle.</summary>
    Pad,

    /// <summary>The same ranges as Remove, audio only: the picture is untouched and does not ripple.</summary>
    Mute
}

/// <summary>Which side of a speech unit a gap must touch to be trimmed. <b>APPEND ONLY</b> - persisted by name.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<SilenceSides>))]
public enum SilenceSides
{
    /// <summary>Every gap, including a silence that leads into or trails after the only speech.</summary>
    Both,

    /// <summary>Only silence that leads into a following spoken unit (the lead-in before speech).</summary>
    Before,

    /// <summary>Only silence that follows a preceding spoken unit (the tail after speech).</summary>
    After
}

/// <summary>
/// One silence-trimming policy, shared by the editor, the MCP tool, the assistant and a run step. The defaults
/// trim every gap of at least 300 ms whole.
/// </summary>
public sealed record SilencePolicy(
    SilenceTrimMode Mode = SilenceTrimMode.Remove,
    int MinSilenceMs = 300,
    int PadMs = 0,
    int MaxGapMs = 0,
    SilenceSides Sides = SilenceSides.Both)
{
    /// <summary>The floor below which a gap is left alone, clamped to zero.</summary>
    public double MinSilenceSec => Math.Max(0, MinSilenceMs) / 1000d;

    /// <summary>Air kept either side of the speech under Pad, clamped to zero.</summary>
    public double PadSec => Math.Max(0, PadMs) / 1000d;

    /// <summary>The Cap length; PadMs is its floor, so a cap below the pad is raised to the pad.</summary>
    public double EffectiveCapSec => MaxGapMs <= 0 ? 0 : Math.Max(MaxGapMs, Math.Max(0, PadMs)) / 1000d;
}
