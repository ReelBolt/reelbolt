using System.Text.Json;

namespace ReelBolt.Shared.Analysis;

/// <summary>The stored form of the <c>transitions</c> kind and the named codes it refuses with.</summary>
public static class TransitionsFormat
{
    public const string Kind = "transitions";
    public const string Version = "transitions-1";

    public const string SourceTooLong = "transitions_source_too_long";
    public const string NoPicture = "transitions_no_picture";
    public const string NotProducedLocally = "transitions_not_produced_locally";
    public const string DecodeFailed = "transitions_decode_failed";
    public const string NoFrameRate = "transitions_no_frame_rate";
    public const string ResultUnreadable = "transitions_result_unreadable";

    public const string BoundaryEntry = "boundary";
    public const string ShotEntry = "shot";

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
}

public sealed record TransitionBoundaryItem(
    string Entry,
    int Index,
    string Type,
    int FirstFrame,
    int LastFrame,
    double StartSec,
    double EndSec,
    double DurationSec,
    double Confidence,
    bool SplitsShot,
    IReadOnlyDictionary<string, double> Evidence,
    string? Note);

public sealed record TransitionShotItem(string Entry, int Index, int StartFrame, int EndFrame, double StartSec, double EndSec);

public sealed record TransitionsResult(
    string Version,
    int FpsNum,
    int FpsDen,
    double Fps,
    double StartTimeSec,
    int FrameCount,
    double DurationSec,
    IReadOnlyList<TransitionBoundaryItem> Boundaries,
    IReadOnlyList<TransitionShotItem> Shots,
    IReadOnlyList<string> NotMeasured);

public static class TransitionsResultBuilder
{
    public static TransitionsResult Build(TransitionAnalysis analysis, int fpsNum, int fpsDen, double startTimeSec, IReadOnlyList<string> notMeasured)
    {
        double Time(int frame) => Math.Round(startTimeSec + frame * (double)fpsDen / fpsNum, 6);
        List<TransitionBoundaryItem> boundaries = analysis.Boundaries
            .Select((b, i) => new TransitionBoundaryItem(
                TransitionsFormat.BoundaryEntry,
                i,
                b.Type,
                b.FirstFrame,
                b.LastFrame,
                Time(b.FirstFrame),
                Time(b.LastFrame),
                Math.Round(Time(b.LastFrame) - Time(b.FirstFrame), 6),
                b.Confidence,
                b.Effect == TransitionEffect.Split,
                b.Evidence,
                b.Note))
            .ToList();
        List<TransitionShotItem> shots = analysis.Shots
            .Select((s, i) => new TransitionShotItem(TransitionsFormat.ShotEntry, i, s.StartFrame, s.EndFrame, Time(s.StartFrame), Time(s.EndFrame + 1)))
            .ToList();
        return new TransitionsResult(
            TransitionsFormat.Version,
            fpsNum,
            fpsDen,
            Math.Round(fpsNum / (double)fpsDen, 6),
            Math.Round(startTimeSec, 6),
            analysis.FrameCount,
            Math.Round(analysis.FrameCount * (double)fpsDen / fpsNum, 6),
            boundaries,
            shots,
            notMeasured);
    }

    public static string Serialize(TransitionsResult result) => JsonSerializer.Serialize(result, TransitionsFormat.Json);
}

/// <summary>Turns a stored <c>transitions</c> result into the items both readers page, identically.</summary>
public static class TransitionsItems
{
    public sealed record Shaped(IReadOnlyList<JsonElement> Items, int StoredCount);

    public static Shaped Shape(string json, double from, double to)
    {
        TransitionsResult result = StoredRowShape.Transitions(json);

        List<(double Start, int Order, JsonElement Element)> items = [];
        foreach (TransitionBoundaryItem b in result.Boundaries)
        {
            if (b.EndSec > from && b.StartSec < to)
            {
                items.Add((b.StartSec, 0, JsonSerializer.SerializeToElement(b, TransitionsFormat.Json)));
            }
        }

        foreach (TransitionShotItem s in result.Shots)
        {
            if (s.EndSec > from && s.StartSec < to)
            {
                items.Add((s.StartSec, 1, JsonSerializer.SerializeToElement(s, TransitionsFormat.Json)));
            }
        }

        return new Shaped(
            items.OrderBy(i => i.Start).ThenBy(i => i.Order).Select(i => i.Element).ToList(),
            result.Boundaries.Count + result.Shots.Count);
    }
}
