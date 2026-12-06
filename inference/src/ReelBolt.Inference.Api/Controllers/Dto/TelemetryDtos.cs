using System.Text.Json.Serialization;

namespace ReelBolt.Inference.Api.Controllers.Dto;

/// <summary>One event from the browser (alpha-launch T-018): a funnel step or a consent decision.</summary>
public sealed class ClientFunnelEventDto
{
    /// <summary>
    /// A client funnel name (<c>AlphaFunnelDiagnostics.ClientEventNames</c>) or a consent-decision name
    /// (<c>AlphaFunnelDiagnostics.ConsentEventNames</c>). Any other value is refused with 400, and the
    /// whole batch with it. There is no field for a payload: the name is the entire vocabulary.
    /// </summary>
    public string? Name { get; set; }

    /// <summary>
    /// A closed token, required on the two upgrade events (<c>ProductEventNames.UpgradeSurfaces</c>: the surface)
    /// and on <c>alpha.run_blocked</c> (<c>AlphaFunnelDiagnostics.RunBlockedDetails</c>: the reason). Any other
    /// event carrying a detail is refused.
    /// </summary>
    public string? Detail { get; set; }

    /// <summary>
    /// The aggregate numbers of one sampled editor session. Accepted only on <c>editor.perf_summary</c>;
    /// on any other event the whole batch is refused with <c>400 invalid_metrics</c>.
    /// </summary>
    public EditorPerfMetricsDto? Metrics { get; set; }
}

/// <summary>
/// One sampled editor session's aggregate numbers (<c>editor.perf_summary</c>). Every field is required
/// and bounded, no field is free text, and an unknown field is refused. The schema is documented in
/// <c>docs/product-events.md</c>.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class EditorPerfMetricsDto
{
    /// <summary>Random v4 UUID of the editor session; never a user, project or timeline id.</summary>
    public required string SessionId { get; set; }

    /// <summary>The sampling rate the session was chosen with (0..1).</summary>
    public required double SampledFraction { get; set; }

    /// <summary>How long the session was measured for, in seconds (0..86400).</summary>
    public required double DurationSec { get; set; }

    /// <summary>Frames presented (0..10000000).</summary>
    public required long FramesPresented { get; set; }

    /// <summary>Frames dropped (0..10000000).</summary>
    public required long FramesDropped { get; set; }

    /// <summary>Frames presented per second (0..240).</summary>
    public required double AchievedFps { get; set; }

    /// <summary>Frame time, median, in milliseconds (0..10000).</summary>
    public required double FrameTimeMsP50 { get; set; }

    /// <summary>Frame time, 95th percentile, in milliseconds (0..10000).</summary>
    public required double FrameTimeMsP95 { get; set; }

    /// <summary>Average visible layers (0..64).</summary>
    public required double LayersVisibleAvg { get; set; }

    /// <summary>Average drawn layers (0..64).</summary>
    public required double LayersDrawnAvg { get; set; }

    /// <summary>Which decode path ran: <c>worker</c> or <c>main</c>.</summary>
    public required string DecodePath { get; set; }

    /// <summary>Whether the browser fell back to software GL.</summary>
    public required bool SoftwareGl { get; set; }

    /// <summary>Governor quality steps taken (0..100000).</summary>
    public required long GovernorSteps { get; set; }

    /// <summary>The governor's starting scale: 1, 0.75, 0.5 or 0.375.</summary>
    public required double GovernorStartScale { get; set; }

    /// <summary>The governor's ending scale: 1, 0.75, 0.5 or 0.375.</summary>
    public required double GovernorEndScale { get; set; }

    /// <summary>Seeks performed (0..100000).</summary>
    public required long Seeks { get; set; }

    /// <summary>Seeks that failed (0..100000).</summary>
    public required long SeekFailures { get; set; }

    /// <summary>Seek latency, median, in milliseconds (0..60000).</summary>
    public required double SeekLatencyMsP50 { get; set; }

    /// <summary>Seek latency, 95th percentile, in milliseconds (0..60000).</summary>
    public required double SeekLatencyMsP95 { get; set; }

    /// <summary>End-to-end lag, median, in milliseconds (0..60000).</summary>
    public required double E2eLagMsP50 { get; set; }

    /// <summary>End-to-end lag, 95th percentile, in milliseconds (0..60000).</summary>
    public required double E2eLagMsP95 { get; set; }

    /// <summary>Tracks on the timeline (0..100000).</summary>
    public required long Tracks { get; set; }

    /// <summary>Video tracks on the timeline (0..100000).</summary>
    public required long VideoTracks { get; set; }

    /// <summary>Audio tracks on the timeline (0..100000).</summary>
    public required long AudioTracks { get; set; }

    /// <summary>Clips on the timeline (0..100000).</summary>
    public required long Clips { get; set; }

    /// <summary>Caption clips on the timeline (0..100000).</summary>
    public required long CaptionClips { get; set; }

    private static readonly string[] DecodePaths = ["worker", "main"];

    private static readonly double[] GovernorScales = [1d, 0.75d, 0.5d, 0.375d];

    /// <summary>True only for the lowercase hyphenated 36-character spelling of a v4 GUID.</summary>
    public static bool IsCanonicalV4SessionId(string? value)
        => value is not null
            && Guid.TryParseExact(value, "D", out Guid parsed)
            && parsed.Version == 4
            && value == parsed.ToString("D");

    /// <summary>True when every field is present and inside its listed bound.</summary>
    public bool IsValid()
        => IsCanonicalV4SessionId(SessionId)
            && InRange(SampledFraction, 0, 1)
            && InRange(DurationSec, 0, 86400)
            && InRange(FramesPresented, 0, 10_000_000)
            && InRange(FramesDropped, 0, 10_000_000)
            && InRange(AchievedFps, 0, 240)
            && InRange(FrameTimeMsP50, 0, 10000)
            && InRange(FrameTimeMsP95, 0, 10000)
            && InRange(LayersVisibleAvg, 0, 64)
            && InRange(LayersDrawnAvg, 0, 64)
            && DecodePath is not null && Array.IndexOf(DecodePaths, DecodePath) >= 0
            && InRange(GovernorSteps, 0, 100000)
            && Array.IndexOf(GovernorScales, GovernorStartScale) >= 0
            && Array.IndexOf(GovernorScales, GovernorEndScale) >= 0
            && InRange(Seeks, 0, 100000)
            && InRange(SeekFailures, 0, 100000)
            && InRange(SeekLatencyMsP50, 0, 60000)
            && InRange(SeekLatencyMsP95, 0, 60000)
            && InRange(E2eLagMsP50, 0, 60000)
            && InRange(E2eLagMsP95, 0, 60000)
            && InRange(Tracks, 0, 100000)
            && InRange(VideoTracks, 0, 100000)
            && InRange(AudioTracks, 0, 100000)
            && InRange(Clips, 0, 100000)
            && InRange(CaptionClips, 0, 100000);

    private static bool InRange(double value, double min, double max)
        => double.IsFinite(value) && value >= min && value <= max;

    private static bool InRange(long value, long min, long max) => value >= min && value <= max;
}

/// <summary>The batch the web client posts to <c>POST /api/v1/telemetry/events</c>.</summary>
public sealed class ClientEventsDto
{
    /// <summary>
    /// The events observed since the last flush. A funnel event appears at most once per user; a
    /// consent decision may repeat, because a later choice is a later row.
    /// </summary>
    public List<ClientFunnelEventDto>? Events { get; set; }
}

/// <summary>
/// A browser error report (alpha-launch T-018). Exactly two fields, because those are the only two
/// the server keeps: the error's class name and the route it happened on. A client's message and
/// stack are deliberately absent — they can carry user content, and the server does not rely on a
/// client's own redaction. Any extra JSON field a caller sends is ignored by model binding.
/// </summary>
public sealed class ClientErrorDto
{
    /// <summary>The error's class name, e.g. <c>TypeError</c>. Bounded and recorded as the error type.</summary>
    public string? Name { get; set; }

    /// <summary>The route the error happened on. Redacted server-side before it is recorded.</summary>
    public string? Route { get; set; }
}

/// <summary>
/// The body of <c>POST /api/v1/telemetry/visit</c> (docs/design/new-user-funnel.md sections 4 and 6).
/// <see cref="Event"/> and <see cref="VisitorId"/> are validated, and so is <see cref="Detail"/> on the two
/// events that carry one of their own. The attribution fields are sanitized and dropped when malformed,
/// never refused: they are the visitor's first touch, stored once per visitor in <c>visitor_attribution</c>.
/// </summary>
public sealed class VisitEventDto
{
    /// <summary><c>site.visit</c>, <c>site.page_view</c>, <c>site.cta_click</c>, <c>signup.started</c> or <c>signup.submitted</c>.</summary>
    public string? Event { get; set; }

    /// <summary>Random UUID v4 identifying the browser.</summary>
    public string? VisitorId { get; set; }

    /// <summary>utm_source.</summary>
    public string? Source { get; set; }

    /// <summary>utm_medium.</summary>
    public string? Medium { get; set; }

    /// <summary>utm_campaign.</summary>
    public string? Campaign { get; set; }

    /// <summary>utm_content. On a tracked link this is the link code.</summary>
    public string? Content { get; set; }

    /// <summary>utm_term.</summary>
    public string? Term { get; set; }

    /// <summary>Landing path (query and fragment are stripped).</summary>
    public string? LandingPath { get; set; }

    /// <summary>Referrer hostname.</summary>
    public string? ReferrerHost { get; set; }

    /// <summary>
    /// The page key on <c>site.page_view</c> and the CTA location on <c>site.cta_click</c>: required there,
    /// one closed token. Ignored on the other three events, whose stored detail the server decides (the
    /// source label on <c>site.visit</c> and <c>signup.started</c>, nothing on <c>signup.submitted</c>).
    /// </summary>
    public string? Detail { get; set; }
}
