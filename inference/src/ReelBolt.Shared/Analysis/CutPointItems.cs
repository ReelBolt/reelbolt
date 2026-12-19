using System.Text.Json;

namespace ReelBolt.Shared.Analysis;

public sealed record CutPointInputsItem(
    string Entry,
    string MediaKey,
    double DurationSec,
    double? Fps,
    IReadOnlyList<CutPointInputState> Inputs,
    CutPointCounts Counts,
    IReadOnlyList<string> Notes,
    int? HiddenUsable = null,
    int? HiddenRisky = null);

public sealed record CutPointCandidateItem(
    string Entry,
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

public sealed record CutPointNoCutItem(string Entry, double StartSec, double EndSec, string Reason, string Scope, double Sure, int? Count);

/// <summary>Turns a stored <c>cutpoints</c> result into the items both readers page, identically: the inputs first, then time order.</summary>
public static class CutPointItems
{
    public sealed record Shaped(IReadOnlyList<JsonElement> Items, int StoredCount);

    public static Shaped Shape(string json, double from, double to, string? minGrade = null)
    {
        CutPointResult result = StoredRowShape.Cutpoints(json);
        int floor = CutPointFormat.GradeRank(minGrade ?? CutPointFormat.Clean);
        bool Shown(CutPointCandidate c) => CutPointFormat.GradeRank(c.Grade) >= floor || c.Reasons.ShotBoundary == true;
        List<CutPointCandidate> hiddenOnes = result.Candidates.Where(c => c.TimeSec >= from && c.TimeSec <= to && !Shown(c)).ToList();
        int hiddenUsable = hiddenOnes.Count(c => c.Grade == CutPointFormat.Usable);
        int hiddenRisky = hiddenOnes.Count - hiddenUsable;
        List<(double Start, int Order, JsonElement Element)> items = [];
        foreach (CutPointCandidate c in result.Candidates)
        {
            if (c.TimeSec >= from && c.TimeSec <= to && Shown(c))
            {
                items.Add((c.TimeSec, 1, JsonSerializer.SerializeToElement(
                    new CutPointCandidateItem(CutPointFormat.CandidateEntry, c.Id, c.TimeSec, c.Frame, c.Score, c.Grade, c.Sides, c.Reasons, c.Anchors, c.WindowStartSec, c.WindowEndSec),
                    CutPointFormat.Json)));
            }
        }

        foreach (CutPointNoCut r in result.NoCut)
        {
            if (r.EndSec > from && r.StartSec < to)
            {
                items.Add((r.StartSec, 0, JsonSerializer.SerializeToElement(
                    new CutPointNoCutItem(CutPointFormat.NoCutEntry, r.StartSec, r.EndSec, r.Reason, r.Scope, r.Sure, r.Count > 1 ? r.Count : null),
                    CutPointFormat.Json)));
            }
        }

        List<JsonElement> ordered =
        [
            JsonSerializer.SerializeToElement(
                new CutPointInputsItem(CutPointFormat.InputsEntry, result.MediaKey, result.DurationSec, result.Fps, result.Inputs, result.Counts, result.Notes, hiddenUsable > 0 ? hiddenUsable : null, hiddenRisky > 0 ? hiddenRisky : null),
                CutPointFormat.Json),
            .. items.OrderBy(i => i.Start).ThenBy(i => i.Order).Select(i => i.Element),
        ];
        return new Shaped(ordered, result.Candidates.Count + result.NoCut.Count);
    }
}
