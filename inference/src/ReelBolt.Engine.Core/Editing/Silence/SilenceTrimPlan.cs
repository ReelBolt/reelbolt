using System.Text.Json.Serialization;

namespace ReelBolt.Shared.Editing.Silence;

/// <summary>
/// A silence gap the planner may trim. The transcript's measured gap record implements this directly, so the
/// transcript catalogue and the analysis silence catalogue plug into the planner without an adapter.
/// </summary>
public interface ISilenceGap
{
    /// <summary>Gap start, in seconds from the start of the source.</summary>
    double StartSec { get; }

    /// <summary>Gap end, in seconds from the start of the source.</summary>
    double EndSec { get; }
}

/// <summary>A spoken word's bounds, in seconds. Only used to prove a planned range never clips speech.</summary>
public readonly record struct SpokenWordRange(double StartSec, double EndSec);

/// <summary>
/// The gap catalogue a policy is applied to: Scribe's <c>spacing</c> gaps first, the analysis silence ranges as
/// the fallback when a provider reports no spacing.
/// </summary>
public sealed record SilenceGapCatalogue(
    IReadOnlyList<ISilenceGap>? ScribeGaps = null,
    IReadOnlyList<ISilenceGap>? AnalysisSilences = null);

/// <summary>The catalogue the policy was applied to, and the spoken words used to keep every cut out of speech.</summary>
public sealed record SilenceTrimRequest(
    SilencePolicy Policy,
    SilenceGapCatalogue Gaps,
    IReadOnlyList<SpokenWordRange>? Words = null);

/// <summary>Where the gaps came from. <b>APPEND ONLY</b> - persisted by name.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<SilenceGapSource>))]
public enum SilenceGapSource
{
    /// <summary>Neither catalogue had anything: there was nothing to trim.</summary>
    None,

    /// <summary>Scribe's <c>spacing</c> entries: the vendor-measured silence between words.</summary>
    ScribeSpacing,

    /// <summary>The analysis silence ranges, used because no Scribe spacing was reported.</summary>
    AnalysisFallback
}

/// <summary>Whether a planned range is removed (the picture ripples) or only muted (the picture is untouched). <b>APPEND ONLY</b>.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<SilenceEditKind>))]
public enum SilenceEditKind
{
    Remove,
    Mute
}

/// <summary>Why a gap the policy considered produced no range. <b>APPEND ONLY</b> - persisted by name.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<SilenceGapLeftAloneReason>))]
public enum SilenceGapLeftAloneReason
{
    /// <summary>The gap had no positive duration once normalised.</summary>
    EmptyGap,

    /// <summary>Shorter than the policy's minimum silence.</summary>
    BelowMinSilence,

    /// <summary>It only touches speech on a side the policy did not select.</summary>
    SideNotSelected,

    /// <summary>Cap was asked for without a positive maximum gap.</summary>
    CapNotConfigured,

    /// <summary>The gap is at or under the cap, so Cap has nothing to shorten.</summary>
    CapNotReached,

    /// <summary>The pads at both ends meet, so Pad has no middle to remove.</summary>
    PadConsumesGap,

    /// <summary>A range would have covered a spoken word; the whole gap is left alone rather than clip it.</summary>
    WouldClipSpeech
}

/// <summary>One concrete edit: <see cref="SilenceEditKind.Remove"/> ripples the picture, <see cref="SilenceEditKind.Mute"/> does not.</summary>
public sealed record SilenceRange(double StartSec, double EndSec, SilenceEditKind Kind);

/// <summary>A gap the planner considered and did not touch, with the reason.</summary>
public sealed record SilenceGapLeftAlone(double StartSec, double EndSec, SilenceGapLeftAloneReason Reason);

/// <summary>What the planner did: the source used, the gaps touched, the time removed or muted, and what it left alone.</summary>
public sealed record SilenceTrimReport(
    SilenceGapSource Source,
    int GapsConsidered,
    int GapsTouched,
    double SecondsRemoved,
    double SecondsMuted,
    IReadOnlyList<SilenceGapLeftAlone> LeftAlone);

/// <summary>The concrete ranges a policy produced and the report that says what and why.</summary>
public sealed record SilenceTrimPlan(
    SilencePolicy Policy,
    IReadOnlyList<SilenceRange> Ranges,
    SilenceTrimReport Report)
{
    /// <summary>True when any range removes picture, so a caller must ripple it; Mute alone leaves the picture in place.</summary>
    public bool Ripples => Ranges.Any(range => range.Kind == SilenceEditKind.Remove);
}
