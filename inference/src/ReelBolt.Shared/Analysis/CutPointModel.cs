using System.Text.Json;
using System.Text.Json.Serialization;

namespace ReelBolt.Shared.Analysis;

/// <summary>The stored form of the <c>cutpoints</c> kind, its words and the named codes it refuses with.</summary>
public static class CutPointFormat
{
    public const string Kind = "cutpoints";
    public const string Version = "cutpoints-1";

    public const string SourceTooLong = "cutpoints_source_too_long";
    public const string NothingToMeasure = "cutpoints_nothing_to_measure";
    public const string NotProducedLocally = "cutpoints_not_produced_locally";
    public const string DecodeFailed = "cutpoints_decode_failed";

    public const string Clean = "clean";
    public const string Usable = "usable";
    public const string Risky = "risky";

    public const string SideAudio = "audio";
    public const string SidePicture = "picture";
    public const string SideBoth = "both";

    public const string Ready = "ready";
    public const string NotMeasured = "notMeasured";
    public const string Failed = "failed";

    public const string CandidateEntry = "cut";
    public const string NoCutEntry = "noCut";
    public const string InputsEntry = "inputs";

    public const string ReasonWord = "word";
    public const string ReasonTransition = "transition";
    public const string ReasonCameraMove = "cameraMove";
    public const string ReasonMovement = "movement";
    public const string ReasonMotion = "motion";

    public const string Agree = "agree";
    public const string RecogniserOnly = "recogniserOnly";
    public const string Disagree = "disagree";

    public const int MaxDurationSec = 7200;
    public const int MaxCandidates = 2000;

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static string GradeOf(double score) => score >= CutPointWeights.CleanFrom ? Clean : score >= CutPointWeights.UsableFrom ? Usable : Risky;

    public static bool IsGrade(string? grade) => grade is Clean or Usable or Risky;

    public const string MinGradeInvalidCode = "cutpoints_min_grade_invalid";

    public static int GradeRank(string? grade) => grade switch { Clean => 2, Usable => 1, _ => 0 };
}

/// <summary>A fine energy envelope: one dBFS value per hop, hop <c>i</c> covering <c>[i * HopSec, (i + 1) * HopSec)</c>.</summary>
public sealed record CutPointEnvelope(double HopSec, IReadOnlyList<float> Db);

/// <summary>One recogniser word. <see cref="Id"/> is the local anchor id of the word (<c>w1</c>, <c>w2</c>...).</summary>
public sealed record CutPointWord(string Id, string Text, double StartSec, double EndSec, bool Estimated);

/// <summary>A stretch of time with a local anchor id (a recogniser gap, a silence, a shot).</summary>
public sealed record CutPointSpan(string Id, double StartSec, double EndSec);

/// <summary>A typed picture boundary. A <c>cut</c> changes at <see cref="EndSec"/>; any other type is gradual over the whole span.</summary>
public sealed record CutPointBoundary(string Type, double StartSec, double EndSec, double Confidence);

public sealed record CutPointBeats(IReadOnlyList<double> TimesSec, int BeatsPerBar, int FirstDownbeatIndex, double Confidence, bool Steady);

public sealed record CutPointMotion(double StartSec, double EndSec, string MotionClass, double Mean = 0);

public sealed record CutPointEvent(string Id, string Type, double TimeSec, double? EndSec);

public sealed record CutPointText(string Id, double StartSec, double EndSec);

/// <summary>
/// Everything the scorer may use. A null list means that input was not measured; the scorer says so and claims less. An empty list
/// means it was measured and found nothing. <see cref="Failed"/> names the inputs that were tried and failed.
/// </summary>
public sealed record CutPointInputs(
    string MediaKey,
    double DurationSec,
    double? Fps,
    CutPointEnvelope? Envelope,
    IReadOnlyList<CutPointWord>? Words,
    IReadOnlyList<CutPointSpan>? Gaps,
    IReadOnlyList<CutPointSpan>? Silences,
    IReadOnlyList<CutPointSpan>? Shots,
    IReadOnlyList<CutPointBoundary>? Transitions,
    CutPointBeats? Beats,
    IReadOnlyList<CutPointMotion>? Motion,
    IReadOnlyList<CutPointEvent>? Events,
    IReadOnlyList<CutPointText>? Texts,
    IReadOnlySet<string>? Failed = null,
    IReadOnlySet<string>? ReadNotUsed = null);

public static class CutPointInputNames
{
    public const string Acoustics = "acoustics";
    public const string Transcript = "transcript";
    public const string Silence = "silence";
    public const string Shots = "shots";
    public const string Transitions = "transitions";
    public const string Beats = "beats";
    public const string Motion = "motion";
    public const string Events = "events";
    public const string Text = "text";
    public const string Audio = "audio";

    public static readonly IReadOnlyList<string> All = [Acoustics, Transcript, Silence, Shots, Transitions, Beats, Motion, Events, Text, Audio];
}

public sealed record CutPointInputState(string Name, string State, string? Note = null);

/// <summary>The measured values behind a candidate. A field is null, and left out of the JSON, when it was not measured or does not apply.</summary>
public sealed record CutPointReasons(
    double? GapMs = null,
    double? DipDb = null,
    double? WidthMs = null,
    double? SilenceMs = null,
    bool? SentenceEnd = null,
    bool? PhraseEnd = null,
    bool? ShotBoundary = null,
    string? TransitionType = null,
    double? BeatOffsetMs = null,
    bool? DownBeat = null,
    bool? AfterMovement = null,
    bool? DuringMovement = null,
    bool? SpeechStart = null,
    bool? SpeechEnd = null,
    bool? InsideWord = null,
    bool? CarryAudio = null,
    string? Agreement = null,
    double? DisagreementMs = null);

public sealed record CutPointCandidate(
    string Id,
    double TimeSec,
    int? Frame,
    double Score,
    string Grade,
    string Sides,
    CutPointReasons Reasons,
    IReadOnlyList<string> Anchors,
    double? WindowStartSec = null,
    double? WindowEndSec = null);

public sealed record CutPointNoCut(double StartSec, double EndSec, string Reason, string Scope, double Sure, int Count = 1);

public sealed record CutPointCounts(int Clean, int Usable, int Risky, int NoCutRanges, double NoCutSec, double NoCutShare, int SuppressedInsideNoCut);

public sealed record CutPointResult(
    string Version,
    string MediaKey,
    double DurationSec,
    double? Fps,
    IReadOnlyList<CutPointInputState> Inputs,
    IReadOnlyList<CutPointCandidate> Candidates,
    IReadOnlyList<CutPointNoCut> NoCut,
    CutPointCounts Counts,
    IReadOnlyList<string> Notes);
