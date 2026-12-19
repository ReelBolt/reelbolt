using System.Text.Json;
using System.Text.Json.Serialization;
using ReelBolt.Shared.Data.Models;

namespace ReelBolt.Inference.Api.Services.Analysis;

/// <summary>
/// The closed set of stored analysis kinds <see cref="MediaAnalysisReader"/> serves. No free-form kind and no
/// "all kinds" request exist. Scenes are not modelled and are not an analysis kind.
/// </summary>
public enum MediaAnalysisKind
{
    /// <summary>Cut points in the file: the stored <c>shots</c> kind.</summary>
    Shots,

    /// <summary>Silent ranges in the file: the stored <c>silence</c> kind.</summary>
    Silences,

    /// <summary>Motion windows with their mean and class: the stored <c>motion</c> kind.</summary>
    Motion,

    /// <summary>Frame-anchored detected events: the stored <c>events</c> kind.</summary>
    Events,

    /// <summary>The tracked beat grid: the stored <c>beats</c> kind.</summary>
    Beats,

    /// <summary>
    /// The silences the recogniser measured between words, read from the stored transcript: the same ranges the silence
    /// planner uses, so a tool and the planner can never disagree about them.
    /// </summary>
    Gaps
}

/// <summary>The wire names of <see cref="MediaAnalysisKind"/> and the stored kind each one reads.</summary>
public static class MediaAnalysisKindNames
{
    public const string Shots = "shots";
    public const string Silences = "silences";
    public const string Motion = "motion";
    public const string Events = "events";
    public const string Beats = "beats";
    public const string Gaps = "gaps";

    public static readonly IReadOnlyList<string> All = [Shots, Silences, Motion, Events, Beats, Gaps];

    public static bool TryParse(string? value, out MediaAnalysisKind kind)
    {
        switch (value?.Trim().ToLowerInvariant())
        {
            case Shots:
                kind = MediaAnalysisKind.Shots;
                return true;
            case Silences:
                kind = MediaAnalysisKind.Silences;
                return true;
            case Motion:
                kind = MediaAnalysisKind.Motion;
                return true;
            case Events:
                kind = MediaAnalysisKind.Events;
                return true;
            case Beats:
                kind = MediaAnalysisKind.Beats;
                return true;
            case Gaps:
                kind = MediaAnalysisKind.Gaps;
                return true;
            default:
                kind = default;
                return false;
        }
    }

    public static string WireName(MediaAnalysisKind kind) => kind switch
    {
        MediaAnalysisKind.Shots => Shots,
        MediaAnalysisKind.Silences => Silences,
        MediaAnalysisKind.Motion => Motion,
        MediaAnalysisKind.Events => Events,
        MediaAnalysisKind.Beats => Beats,
        MediaAnalysisKind.Gaps => Gaps,
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    /// <summary>
    /// The stored <c>media_analysis_requests.kind</c> the wire name reads; silences are stored as <c>silence</c>, and gaps
    /// are stored inside the transcript row they were measured with.
    /// </summary>
    public static string StoredKind(MediaAnalysisKind kind) => kind switch
    {
        MediaAnalysisKind.Silences => MediaAnalysisKinds.Silence,
        MediaAnalysisKind.Gaps => MediaAnalysisKinds.Transcript,
        _ => WireName(kind)
    };
}

/// <summary>
/// The status every analysis answer carries. A not-analysed file and a genuinely empty result never share an
/// answer: <see cref="NotAnalysed"/> carries the analysis to request, <see cref="Degraded"/> says the stored data
/// is incomplete, and only <see cref="Ready"/> may carry an empty item list.
/// </summary>
public static class AnalysisAnswerStatus
{
    public const string Ready = "ready";
    public const string Degraded = "degraded";
    public const string NotAnalysed = "notAnalysed";

    /// <summary>The kind cannot apply to this file (no audio, no picture); it is not a failure and there is nothing to request.</summary>
    public const string NotApplicable = "notApplicable";

    public const string Working = "working";
    public const string Failed = "failed";
    public const string Refused = "refused";
    public const string Forbidden = "forbidden";
    public const string NotFound = "notFound";
    public const string Unavailable = "unavailable";
}

/// <summary>What a caller can do when an analysis is missing or has to be made again.</summary>
public sealed record MediaAnalysisNextStep(string Kind, string Cost, string Instruction);

/// <summary>The cost words <see cref="MediaAnalysisNextStep.Cost"/> uses.</summary>
public static class AnalysisCost
{
    public const string Free = "free";
    public const string Metered = "metered";
}

/// <summary>One request for a stored analysis kind of one media file.</summary>
/// <param name="FromSec">The first second of the window; null is the start of the file.</param>
/// <param name="ToSec">The second the window ends; null is the end of the file.</param>
/// <param name="Cursor">The <see cref="MediaAnalysisAnswer.NextCursor"/> of the previous page.</param>
/// <param name="Limit">The most items one page returns; null is <see cref="AnalysisReaderBounds.DefaultLimit"/> and more is capped.</param>
/// <param name="MinGrade">Cut points only: <c>clean</c>, <c>usable</c> or <c>risky</c>; null shows clean candidates and shot boundaries. Any other value is refused by name.</param>
public sealed record MediaAnalysisQuery(
    string MediaRef,
    string Kind,
    double? FromSec = null,
    double? ToSec = null,
    string? Cursor = null,
    int? Limit = null,
    string? MinGrade = null);

/// <summary>
/// The items of one stored analysis kind, bounded by rows and characters. Item shapes follow the stored result:
/// shots and silences are <c>{ startSec, endSec }</c>, motion is <c>{ startSec, endSec, mean, motionClass }</c>,
/// events are the stored event fields, beats are start times in seconds, and gaps are the transcript's measured
/// <c>{ startSec, endSec, durationSec }</c>. This list is null unless
/// <see cref="Status"/> is <see cref="AnalysisAnswerStatus.Ready"/> or <see cref="AnalysisAnswerStatus.Degraded"/>,
/// so an empty list never stands for "nobody ran this analysis". No answer carries a storage key.
/// </summary>
/// <param name="Summary">The stored counts for the kind, when the request row has a readable summary.</param>
/// <param name="Truncated">True when this page is not the whole window: more items remain at <see cref="NextCursor"/>, or one item alone exceeds the page's character cap.</param>
public sealed record MediaAnalysisAnswer(
    string MediaRef,
    string Kind,
    string Status,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Note = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] MediaAnalysisNextStep? NextStep = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<JsonElement>? Items = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] MediaAnalysisBeatGrid? BeatGrid = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] JsonElement? Summary = null,
    bool Truncated = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? NextCursor = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Code = null);

/// <summary>The grid fields of a stored <c>beats</c> result, beside its beat times in <see cref="MediaAnalysisAnswer.Items"/>.</summary>
public sealed record MediaAnalysisBeatGrid(
    double Bpm,
    double BeatSec,
    int BeatsPerBar,
    double Confidence,
    bool Steady,
    double DurationSec,
    double AnalysedSec,
    double? DropSec,
    double? OutroSec);

/// <summary>One transcript word in a time window.</summary>
/// <param name="Estimated">True when the recogniser gave no timing for this word and one was estimated.</param>
/// <param name="Confidence">The recogniser's per-word confidence; null when the stored result carries none.</param>
public sealed record TranscriptWord(string Text, double StartSec, double EndSec, bool Estimated, double? Confidence);

/// <summary>One request for the transcript words of one media file inside a required time window.</summary>
/// <param name="Cursor">The <see cref="TranscriptAnswer.NextCursor"/> of the previous page.</param>
/// <param name="Limit">The most words one page returns; null is <see cref="AnalysisReaderBounds.DefaultLimit"/> and more is capped.</param>
public sealed record TranscriptQuery(
    string MediaRef,
    double FromSec,
    double ToSec,
    string? Cursor = null,
    int? Limit = null);

/// <summary>
/// The transcript words of one media file in a time window. Words is null unless the transcript was stored, so an
/// empty list means the transcript was made and has no words in the window, never that nobody transcribed the file.
/// <c>Truncated</c> is true when more words remain at <c>NextCursor</c>, one word alone exceeds the page's character
/// cap, or the stored transcript was cut short. No answer carries a storage key.
/// </summary>
public sealed record TranscriptAnswer(
    string MediaRef,
    string Status,
    double FromSec,
    double ToSec,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Language = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<TranscriptWord>? Words = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Note = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] MediaAnalysisNextStep? NextStep = null,
    bool Truncated = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? NextCursor = null);
