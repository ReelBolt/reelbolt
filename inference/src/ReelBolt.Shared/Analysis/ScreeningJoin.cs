using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using ReelBolt.Shared.Data.Models;

namespace ReelBolt.Shared.Analysis;

/// <summary>The three states one input of the screening read can be in. "Not measured" is never the same as "measured, nothing found".</summary>
public static class ScreeningInputStates
{
    public const string Ready = "ready";
    public const string NotMeasured = "notMeasured";
    public const string Failed = "failed";
    public const string Unreadable = "unreadable";
}

/// <summary>The names the inputs of the screening read carry in its header.</summary>
public static class ScreeningInputNames
{
    public const string Shots = MediaAnalysisKinds.Shots;
    public const string ShotCaptions = MediaAnalysisKinds.ShotCaptions;
    public const string ShotLook = MediaAnalysisKinds.ShotLook;
    public const string Transcript = MediaAnalysisKinds.Transcript;
    public const string Gaps = "gaps";
    public const string Silence = MediaAnalysisKinds.Silence;
    public const string Motion = MediaAnalysisKinds.Motion;
    public const string Events = MediaAnalysisKinds.Events;
    public const string Beats = MediaAnalysisKinds.Beats;
    public const string SubtitleTrack = MediaAnalysisKinds.SubtitleTrack;
    public const string Audio = MediaAnalysisKinds.Audio;
    public const string Transitions = MediaAnalysisKinds.Transitions;
    public const string Cutpoints = MediaAnalysisKinds.Cutpoints;

    public static readonly IReadOnlyList<string> Stored =
        [Shots, ShotCaptions, ShotLook, Transcript, Silence, Motion, Events, Beats, SubtitleTrack];

    public static readonly IReadOnlyList<string> Loaded = [.. Stored, Transitions, Cutpoints, Audio, Text];

    public static readonly IReadOnlyList<string> Extra = [Transitions];

    public const string Text = MediaAnalysisKinds.Text;
}

/// <summary>One stored kind as a reader found it: its state, why it is not measured or failed, and its result JSON when ready.</summary>
public sealed record ScreeningStoredKind(string State, string? Reason, string? Json)
{
    /// <summary>Set when the stored result is usable but known to be incomplete (cut short, older detector).</summary>
    public string? Degraded { get; init; }

    public static ScreeningStoredKind Ready(string json) => new(ScreeningInputStates.Ready, null, json);

    public static ScreeningStoredKind NotMeasured(string reason) => new(ScreeningInputStates.NotMeasured, reason, null);

    public static ScreeningStoredKind Failed(string reason) => new(ScreeningInputStates.Failed, reason, null);
}

/// <summary>
/// An input a later layer adds (audio, transitions, cutpoints) without changing the row shape: its state goes to the header and, when
/// ready, what it says about a shot or a boundary is added to that row under the input's name.
/// </summary>
public sealed record ScreeningExtraInput(
    string State,
    string? Reason,
    Func<double, double, JsonNode?>? ForShot = null,
    Func<double, JsonNode?>? ForBoundary = null)
{
    public static ScreeningExtraInput NotMeasured(string reason) => new(ScreeningInputStates.NotMeasured, reason);
}

/// <summary>The rows of one screening read in time order, header first, and whether the read could be made at all.</summary>
public sealed record ScreeningDocument(IReadOnlyList<JsonElement> Rows, string? BlockedState, string? BlockedReason, string? DegradedNote)
{
    public bool Blocked => BlockedState is not null;
}

/// <summary>
/// The pure join behind the <c>screening</c> kind: one time-ordered read of a film that works like watching it. It joins whatever
/// kinds are stored for the media by time overlap, never by shared ids, and states for every input whether it was measured.
/// </summary>
public static class ScreeningJoin
{
    public const int PageBudgetCharacters = 16000;

    public const double LongGapSec = 0.25;
    public const double BeatBoundarySec = 0.08;
    public const double SpeechPauseSec = 0.7;
    public const int MaxWordsPerLine = 14;
    public const double MinimumCoverage = 0.5;
    public const double StrongEventStrength = 0.75;
    public const int MaxStrongEventsPerShot = 6;
    public const int CompactEdgeWords = 3;
    public const string NotStoredReason = "not stored";
    public const string NotBuiltReason = "not built";

    internal static readonly JsonSerializerOptions Output = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static ScreeningDocument Build(
        IReadOnlyDictionary<string, ScreeningStoredKind> stored,
        IReadOnlyDictionary<string, ScreeningExtraInput>? extras = null,
        double fromSec = double.NegativeInfinity,
        double toSec = double.PositiveInfinity,
        int pageBudgetCharacters = PageBudgetCharacters)
    {
        ScreeningFilm film = ScreeningFilm.Parse(stored, extras);
        if (film.Shots.State != ScreeningInputStates.Ready)
        {
            JsonObject header = ScreeningRows.Header(film, fromSec, toSec, 0, ScreeningDetail.Full);
            string state = film.Shots.State is ScreeningInputStates.Failed or ScreeningInputStates.Unreadable ? ScreeningInputStates.Failed : ScreeningInputStates.NotMeasured;
            return new ScreeningDocument([ToElement(header)], state, film.Shots.Reason, null);
        }

        List<JsonObject>? rows = null;
        foreach (ScreeningDetail step in ScreeningDetail.Ladder)
        {
            List<JsonObject> attempt = ScreeningRows.Render(film, fromSec, toSec, step);
            if (Characters(attempt) > pageBudgetCharacters) continue;
            rows = attempt;
            break;
        }

        rows ??= ScreeningRows.Render(film, fromSec, toSec, ScreeningDetail.Full);
        return new ScreeningDocument([.. rows.Select(ToElement)], null, null, film.DegradedNote());
    }

    private static int Characters(List<JsonObject> rows) => rows.Sum(ScreeningCost.Of);

    internal static JsonElement ToElement(JsonObject row)
    {
        using JsonDocument document = JsonDocument.Parse(row.ToJsonString(Output));
        return document.RootElement.Clone();
    }
}

internal sealed record ScreeningDetail(bool SpeechInline, bool OtherEvents, bool Subjects, bool Look, bool NoCut, bool Landmarks, string[] Trimmed)
{
    public static readonly ScreeningDetail Full = new(true, true, true, true, true, true, []);

    public static readonly IReadOnlyList<ScreeningDetail> Ladder =
    [
        Full,
        new(true, false, true, true, true, true, ["otherEvents"]),
        new(true, false, false, true, true, true, ["otherEvents", "subjects"]),
        new(true, false, false, false, true, true, ["otherEvents", "subjects", "look"]),
        new(true, false, false, false, false, true, ["otherEvents", "subjects", "look", "noCutRanges"]),
        new(true, false, false, false, false, false, ["otherEvents", "subjects", "look", "noCutRanges", "audioLandmarks"]),
        new(false, false, false, false, false, false, ["otherEvents", "subjects", "look", "noCutRanges", "audioLandmarks", "speechWords"])
    ];
}

/// <summary>What a row costs on the tool path, where the media-derived text of a row is fenced, so a page budget counts the fence.</summary>
internal static class ScreeningCost
{
    public static int Of(JsonObject row) => Fenced(row).ToJsonString(ScreeningJoin.Output).Length;

    public static int Of(JsonElement row) => Fenced(JsonNode.Parse(row.GetRawText())!).ToJsonString(ScreeningJoin.Output).Length;

    private static JsonNode Fenced(JsonNode row)
    {
        JsonNode copy = row.DeepClone();
        return ReelBolt.Engine.Agentic.TimelineAnalysisFence.Item("screening", copy) ?? copy;
    }
}

/// <summary>One page of the screening rows: the header first on every page, then whole body rows.</summary>
public sealed record ScreeningPage(IReadOnlyList<JsonElement> Rows, bool HasMore, string? NextCursor, bool OverCharacters);

public static class ScreeningPaging
{
    private const int PageMarkerReserve = 40;

    public static ScreeningPage Page(ScreeningDocument document, int offset, int limit, int pageBudgetCharacters = ScreeningJoin.PageBudgetCharacters)
    {
        JsonElement header = document.Rows[0];
        int bodyCount = document.Rows.Count - 1;
        int index = Math.Min(Math.Max(offset, 0), bodyCount);
        int first = index;
        List<JsonElement> body = [];
        int used = ScreeningCost.Of(header);
        while (index < bodyCount && body.Count < limit)
        {
            JsonElement row = document.Rows[index + 1];
            int size = ScreeningCost.Of(row);
            if (body.Count > 0 && used + size > pageBudgetCharacters - PageMarkerReserve) break;
            body.Add(row);
            used += size;
            index++;
        }

        bool hasMore = index < bodyCount;
        List<JsonElement> page = [first > 0 || hasMore ? Marked(header, first, index, bodyCount) : header, .. body];
        return new ScreeningPage(page, hasMore, hasMore ? index.ToString(System.Globalization.CultureInfo.InvariantCulture) : null, used > pageBudgetCharacters);
    }

    private static JsonElement Marked(JsonElement header, int first, int end, int total)
    {
        JsonObject marked = JsonNode.Parse(header.GetRawText())!.AsObject();
        marked["page"] = $"rows {first + 1}-{end} of {total}";
        return ScreeningJoin.ToElement(marked);
    }
}
