using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace ReelBolt.Shared.Editing.CutPlanning;

/// <summary>
/// Wave C (#93 phase 4): the dailies room's answer, applied to the manifest. Deterministic and
/// id-anchored: a clip whose <c>clipId</c> is selected is admitted; a clip belonging to a shot
/// (by the id's v{n}, else the manifest's one-based <c>shotIndex</c>) that HAS a selection but is not the selected take
/// is dropped with <c>take_not_selected</c>; a shot the room left unselected keeps its FIRST
/// delivered take only (later ones drop with the same reason), which is what "no dailies
/// room at all" effectively meant when every shot had one take.
/// </summary>
public class TakeSelectionFilter
{
    private static readonly Regex TakeIdPattern = new(@"^v(\d{1,4})(?:t\d{1,2})?$", RegexOptions.Compiled);

    private readonly HashSet<string> _selected;
    private readonly HashSet<int> _shotsWithSelection;
    private readonly HashSet<int> _firstTakeSeen = new();

    public TakeSelectionFilter(IEnumerable<string> selectedTakeIds)
    {
        _selected = new HashSet<string>(selectedTakeIds.Where(id => !string.IsNullOrWhiteSpace(id)).Select(id => id.Trim()), StringComparer.Ordinal);
        _shotsWithSelection = new HashSet<int>();
        foreach (string id in _selected)
        {
            Match m = TakeIdPattern.Match(id);
            if (m.Success && int.TryParse(m.Groups[1].Value, out int shot))
                _shotsWithSelection.Add(shot);
        }
    }

    public IReadOnlyCollection<string> SelectedTakeIds => _selected;

    private readonly HashSet<int> _shotsWithCleanTake = new();

    /// <summary>
    /// Object fidelity (docs/design/avatar-objects.md): notes which shots have a delivered take that the subject check did
    /// not call a mismatch, so a mismatched take of such a shot is never admitted (selected or not). A shot whose every take
    /// mismatches is left as it is: no shot is emptied by the check.
    /// </summary>
    public void Prime(JsonArray clips)
    {
        foreach (JsonNode? node in clips)
        {
            if (node is not JsonObject clip || IsMismatch(clip)
                || !string.Equals(clip["status"]?.GetValue<string>(), "succeeded", StringComparison.OrdinalIgnoreCase))
                continue;
            if (ShotNumber(clip, clip["clipId"]?.GetValue<string>() ?? string.Empty) is { } shot)
                _shotsWithCleanTake.Add(shot);
        }
    }

    private static bool IsMismatch(JsonObject clip) =>
        clip["subjectFidelity"]?["status"] is JsonValue v && v.TryGetValue(out string? word) && word == "mismatch";

    /// <summary>The one-based shot number of a clip: the <c>v{n}</c> of its id (what the selection is keyed by), else the manifest <c>shotIndex</c> (one-based, as VideoGenerate writes it).</summary>
    private static int? ShotNumber(JsonObject clip, string clipId)
    {
        Match m = TakeIdPattern.Match(clipId);
        if (m.Success && int.TryParse(m.Groups[1].Value, out int fromId))
            return fromId;
        return clip["shotIndex"] is JsonValue v && v.TryGetValue(out int si) ? si : null;
    }

    /// <summary>Whether the clip is admitted, and why not when it is not: the selection may only be read as one-based, so a manifest's one-based shotIndex is never read as zero-based.</summary>
    public bool Admits(JsonObject clip, string clipId, out string reason)
    {
        reason = string.Empty;
        if (IsMismatch(clip) && ShotNumber(clip, clipId) is { } mismatchedShot && _shotsWithCleanTake.Contains(mismatchedShot))
        {
            reason = "take_subject_mismatch";
            return false;
        }

        if (_selected.Contains(clipId))
            return true;

        if (ShotNumber(clip, clipId) is not { } shotNumber)
            return true;

        if (_shotsWithSelection.Contains(shotNumber))
        {
            reason = "take_not_selected";
            return false;
        }

        string? status = clip["status"]?.GetValue<string>();
        if (!string.Equals(status, "succeeded", StringComparison.OrdinalIgnoreCase))
            return true;

        if (_firstTakeSeen.Add(shotNumber))
            return true;

        reason = "take_not_selected";
        return false;
    }
}
