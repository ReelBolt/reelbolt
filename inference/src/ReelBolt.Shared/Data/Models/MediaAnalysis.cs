namespace ReelBolt.Shared.Data.Models;

/// <summary>Editor v2 Wave 2 (R09.1): the closed set of analysis kinds. Wire names are lower-case (<see cref="MediaAnalysisKinds"/>).</summary>
public static class MediaAnalysisKinds
{
    public const string Silence = "silence";
    public const string Shots = "shots";
    public const string Motion = "motion";
    public const string Transcript = "transcript";
    public const string Beats = "beats";

    /// <summary>Typed, frame-anchored events (layer-1 detector): deterministic and free.</summary>
    public const string Events = "events";

    /// <summary>Per-shot colour and brightness words (deterministic, free). Appended: existing kinds keep their order.</summary>
    public const string ShotLook = "shot_look";

    /// <summary>The caption lines the file itself carries as a subtitle track (deterministic, free).</summary>
    public const string SubtitleTrack = "subtitle_track";

    /// <summary>
    /// Vision descriptions of what each shot shows (VideoAnalyze's phase 2 captions). METERED: it calls the Vision provider, so it
    /// gets an estimate and never starts without the person's agreement.
    /// </summary>
    public const string ShotCaptions = "shot_captions";

    public static readonly IReadOnlyList<string> All = [Silence, Shots, Motion, Transcript, Beats, Events, ShotLook, SubtitleTrack, ShotCaptions];

    public const string ScreeningScan = "screening";
    public const string Audio = "audio";
    public const string Transitions = "transitions";
    public const string Cutpoints = "cutpoints";
    public const string Text = "text";

    /// <summary>The kinds the screening switch gates. They are not in <see cref="All"/>: nothing that enumerates the stored kinds sees them.</summary>
    public static readonly IReadOnlyList<string> Screening = [ScreeningScan, Audio, Transitions, Cutpoints, Text];

    /// <summary>Stored kinds the readers name only while the screening switch is on.</summary>
    public static readonly IReadOnlyList<string> ScreeningReadable = [ShotCaptions, ShotLook, SubtitleTrack];

    public static bool IsScreening(string? kind) => kind is not null && Screening.Contains(kind.Trim().ToLowerInvariant());

    /// <summary>The transcript and the shot captions call a paid provider; the rest is deterministic ffmpeg and free.</summary>
    public static bool IsMetered(string kind) => kind is Transcript or ShotCaptions;

    /// <summary>Screening kinds that call a paid provider. Empty until such a kind is built; a layer adds its constant here.</summary>
    public static readonly IReadOnlyList<string> MeteredScreening = [];

    /// <summary>As <see cref="IsMetered(string)"/>, plus the metered screening kinds while the screening switch is on. With the switch off it answers exactly as the one-argument form.</summary>
    public static bool IsMetered(string kind, bool screeningEnabled) => IsMetered(kind, screeningEnabled, MeteredScreening);

    internal static bool IsMetered(string kind, bool screeningEnabled, IReadOnlyCollection<string> meteredScreening) =>
        IsMetered(kind) || (screeningEnabled && meteredScreening.Contains(kind.Trim().ToLowerInvariant()));
}

/// <summary>The states a kind moves through. Stored as the lower-case word.</summary>
public static class MediaAnalysisStates
{
    public const string Queued = "queued";
    public const string Running = "running";
    public const string Ready = "ready";
    public const string Failed = "failed";

    /// <summary>The kind cannot apply to this file (no audio, no picture). Informational, never a failure and never charged.</summary>
    public const string NotApplicable = "not_applicable";

    /// <summary>
    /// An upload-time transcript whose media length is not stored yet. It is durable: a later sweep makes the decision
    /// once the derivative probe lands, or records a visible failure at the deadline.
    /// </summary>
    public const string Pending = "pending";

    /// <summary>
    /// One replica has atomically claimed the pending transcript and is deciding it. The claim carries the
    /// <c>UpdatedAt</c> lease: a crashed claimant's row is reclaimed once the lease lapses.
    /// </summary>
    public const string Claimed = "claimed";
}

/// <summary>
/// One analysis result cached by FILE DIGEST: the same bytes in the same organization reuse it, in any project.
/// Never shared across organizations. API-owned (migration); the engine reads it to skip work and the API writes it.
/// </summary>
public class MediaAnalysisResult
{
    public Guid Id { get; set; }

    public Guid OrganizationId { get; set; }

    /// <summary>Lower-case hex SHA-256 of the file's bytes.</summary>
    public string Digest { get; set; } = string.Empty;

    public string Kind { get; set; } = string.Empty;

    /// <summary>The transcript language asked for; empty for every other kind and for "detect".</summary>
    public string Language { get; set; } = string.Empty;

    public string ResultJson { get; set; } = "{}";

    /// <summary>A small JSON summary (counts) so listing never loads <see cref="ResultJson"/>.</summary>
    public string SummaryJson { get; set; } = "{}";

    /// <summary>Seconds of audio the recogniser was billed for (transcript only).</summary>
    public double? MeasuredSeconds { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// One requested kind for one media file in one project, and where it stands. Reached only through the project's
/// media routes (guarded at the project), so it carries no tenant filter.
/// </summary>
public class MediaAnalysisRequest
{
    public Guid Id { get; set; }

    /// <summary>Groups the kinds of one POST.</summary>
    public Guid RequestId { get; set; }

    public Guid ProjectId { get; set; }

    public Guid OrganizationId { get; set; }

    /// <summary>The opaque media token (<c>file:guid</c> or <c>step_result:guid</c>).</summary>
    public string MediaRef { get; set; } = string.Empty;

    public string Kind { get; set; } = string.Empty;

    public string Language { get; set; } = string.Empty;

    public string State { get; set; } = MediaAnalysisStates.Queued;

    /// <summary>Plain-language reason, set when <see cref="State"/> is failed.</summary>
    public string? Reason { get; set; }

    public string? Digest { get; set; }

    public Guid? ResultId { get; set; }

    /// <summary>The credit hold taken at request time for a metered kind; settled or released when the run finishes.</summary>
    public Guid? HoldReservationId { get; set; }

    public long HoldMillis { get; set; }

    public bool HoldSettled { get; set; }

    public Guid? RequestedByUserId { get; set; }

    /// <summary>
    /// True when the request came from the upload-time auto-analysis rather than from the editor. Such a result is still
    /// a real analysis and shows in the Analyse tab, but the editing panels do not treat it as an analysis the person
    /// asked for; a later explicit request for the same kind clears the flag.
    /// </summary>
    public bool AutoUploaded { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}
