using System.Text.Json.Serialization;

namespace ReelBolt.Shared.Editing;

/// <summary>
/// The closed catalogue of things a point, an item or an effect can attach to. <see cref="All"/> is the vocabulary
/// a filter accepts; a kind listed here that the readers cannot produce yet is answered as not analysed, never as an
/// empty list that would read as "there is nothing".
/// </summary>
public static class TimelineAnchorKinds
{
    /// <summary>Detected events, and declared render events merged into them with a declared source.</summary>
    public const string Event = "event";
    public const string Shot = "shot";
    public const string Speech = "speech";
    public const string Word = "word";
    public const string Beat = "beat";
    public const string Downbeat = "downbeat";
    public const string Silence = "silence";
    public const string Gap = "gap";
    public const string Subject = "subject";
    public const string Insert = "insert";
    public const string Region = "region";
    public const string Section = "section";
    public const string Marker = "marker";

    public static readonly IReadOnlyList<string> All =
    [
        Event, Shot, Speech, Word, Beat, Downbeat, Silence, Gap, Subject, Insert, Region, Section, Marker
    ];

    /// <summary>The kinds an on-demand per-file analysis can produce today.</summary>
    public static readonly IReadOnlyList<string> Analysed =
    [
        Event, Shot, Speech, Word, Beat, Downbeat, Silence
    ];

    /// <summary>The kinds that need the run's <c>VideoAnalyze</c> artifact, reported not analysed in this half.</summary>
    public static readonly IReadOnlyList<string> ArtifactBacked =
    [
        Subject, Insert, Region, Section
    ];
}

/// <summary>
/// Where the anchor sits in its source media (seconds from the source's first frame). <see cref="Frame"/> is the
/// source-grid frame when the producer measured one. <see cref="MediaRef"/> is the same opaque project token every
/// media route uses (<c>file:guid</c> or <c>step_result:guid</c>), never a storage key. A document marker carries
/// <see cref="TimelineRef"/> because it has no media of its own.
/// </summary>
public sealed record TimelineAnchorSource(
    string MediaRef,
    double StartSec,
    double EndSec,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? Frame = null)
{
    /// <summary>The token a marker's source time is expressed against: the timeline itself, not a media file.</summary>
    public const string TimelineRef = "timeline";
}

/// <summary>One placement on the output clock, in seconds from the timeline's first record frame.</summary>
public sealed record TimelineAnchorOutput(double StartSec, double EndSec);

/// <summary>
/// What a kind's state means, with the plain next step when there is one. These are the engine's fixed wire words
/// (the analysis readers use the same nine): the REST answer and every MCP consumer use them verbatim, never a
/// snake_case variant.
/// </summary>
public static class TimelineAnchorStates
{
    public const string Ready = "ready";
    public const string NotAnalysed = "notAnalysed";
    public const string Degraded = "degraded";
    public const string Working = "working";
    public const string Failed = "failed";
    public const string Refused = "refused";
    public const string Forbidden = "forbidden";
    public const string NotFound = "notFound";
    public const string Unavailable = "unavailable";
}

/// <summary>
/// The state of one anchor kind for one media (or the timeline document), reported beside the anchors so an empty
/// answer never reads as "there is nothing": <see cref="TimelineAnchorStates.NotAnalysed"/> tells the caller what to
/// run, <see cref="TimelineAnchorStates.Degraded"/> says the stored result is partial or of an older version, and a
/// ready kind with no anchors is genuinely empty.
/// </summary>
public sealed record TimelineAnchorKindState(
    string Kind,
    string State,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Hint = null,
    bool Degraded = false);

/// <summary>The per-media report: one state per anchor kind this route can speak about.</summary>
public sealed record TimelineAnchorMediaReport(
    string MediaRef,
    IReadOnlyDictionary<string, TimelineAnchorKindState> Kinds);

/// <summary>
/// One catalogue entry. <see cref="Id"/> is namespaced and permanent: <c>kind:{mediaKey}:{localId}</c> for anything
/// that comes from a media file (<c>event:1a2b3c4d:e1</c>, <c>shot:1a2b3c4d:s3</c>, <c>speech:1a2b3c4d:t4</c>,
/// <c>word:1a2b3c4d5e6f7a8b:w17</c>, <c>silence:1a2b3c4d5e6f7a8b:g2</c>, <c>beat:1a2b3c4d5e6f7a8b:17</c>), where
/// <c>mediaKey</c> is the first sixteen hex of the media's analysis digest (or of a SHA-256 of the media token when no
/// digest exists); a document marker stays <c>marker:guid</c>. The internal id is kept as it is, the media namespace is
/// always present so adding a second media never changes an id, and a published id is retired, never reused. <see cref="Output"/> is the first placement
/// through the cut (null = unplaced, never a guessed time); <see cref="Placements"/> is every clip that plays the source.
/// </summary>
public sealed record TimelineAnchor(
    string Id,
    string Kind,
    string Label,
    TimelineAnchorSource Source,
    TimelineAnchorOutput? Output,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? Confidence = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? Strength = null,
    bool Degraded = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] TimelineAnchorNotAnalysed? NotAnalysed = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<TimelineAnchorOutput>? Placements = null);

/// <summary>
/// Why a kind has no anchors and what to do about it, for a reader that wants the reason on the row rather than only
/// on <see cref="TimelineAnchorMediaReport"/>. Never a guess and never a raw storage key.
/// </summary>
public sealed record TimelineAnchorNotAnalysed(string Reason, string WhatToDo);

/// <summary>
/// One page of the catalogue. <see cref="Media"/> carries the honesty states, <see cref="Anchors"/> the page itself
/// and <see cref="NextCursor"/> the token for the next page (null on the last).
/// </summary>
public sealed record TimelineAnchorsResponse(
    IReadOnlyList<TimelineAnchor> Anchors,
    IReadOnlyList<TimelineAnchorMediaReport> Media,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? NextCursor = null);

/// <summary>
/// The one filter shape both anchor routes share: repeatable kinds, an explicit source or output window, a minimum
/// confidence, a label substring, and cursor/limit pagination.
/// </summary>
public sealed record TimelineAnchorQuery(
    IReadOnlyList<string>? Kinds = null,
    double? FromSec = null,
    double? ToSec = null,
    string Clock = TimelineAnchorQuery.OutputClock,
    double? MinConfidence = null,
    string? Q = null,
    string? Cursor = null,
    int? Limit = null)
{
    public const string SourceClock = "source";
    public const string OutputClock = "output";
}
