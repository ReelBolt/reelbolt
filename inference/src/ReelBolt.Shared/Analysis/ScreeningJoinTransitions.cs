using System.Text.Json;
using System.Text.Json.Nodes;

namespace ReelBolt.Shared.Analysis;

internal sealed record ScreeningTransitionsRead(ScreeningExtraInput Extra, List<ScreeningShot>? Shots);

internal static class ScreeningTransitions
{
    public static ScreeningTransitionsRead? From(IReadOnlyDictionary<string, ScreeningStoredKind> stored)
    {
        if (!stored.TryGetValue(ScreeningInputNames.Transitions, out ScreeningStoredKind? row))
        {
            return null;
        }

        if (row.State == ScreeningInputStates.Failed)
        {
            return new ScreeningTransitionsRead(new ScreeningExtraInput(ScreeningInputStates.Failed, row.Reason), null);
        }

        if (row.State != ScreeningInputStates.Ready || row.Json is null)
        {
            return new ScreeningTransitionsRead(ScreeningExtraInput.NotMeasured(row.Reason ?? "not stored"), null);
        }

        TransitionsResult result;
        try
        {
            result = StoredRowShape.Transitions(row.Json);
        }
        catch (JsonException)
        {
            return new ScreeningTransitionsRead(new ScreeningExtraInput(ScreeningInputStates.Unreadable, TransitionsFormat.ResultUnreadable), null);
        }

        double tolerance = result.FpsNum > 0 ? 0.5 * result.FpsDen / result.FpsNum + 1e-6 : 0.02;
        List<ScreeningShot> shots = [.. result.Shots
            .Where(s => double.IsFinite(s.StartSec) && double.IsFinite(s.EndSec) && s.EndSec > s.StartSec)
            .OrderBy(s => s.StartSec)
            .Select((s, i) => new ScreeningShot(i + 1, s.StartSec, s.EndSec))];
        ScreeningExtraInput extra = new(
            ScreeningInputStates.Ready,
            null,
            (start, end) => Inside(result, start, end, tolerance),
            t => AtBoundary(result, t, tolerance));
        return new ScreeningTransitionsRead(extra, shots.Count > 0 ? shots : null);
    }

    private static JsonNode? AtBoundary(TransitionsResult result, double t, double tolerance)
    {
        TransitionBoundaryItem? boundary = result.Boundaries.FirstOrDefault(b => b.SplitsShot && Math.Abs(b.EndSec - t) <= tolerance);
        return boundary is null ? null : Describe(boundary);
    }

    private static JsonNode? Inside(TransitionsResult result, double start, double end, double tolerance)
    {
        JsonArray inside = [.. result.Boundaries
            .Where(b => !b.SplitsShot && b.StartSec >= start - tolerance && b.EndSec <= end + tolerance)
            .Select(Describe)];
        return inside.Count == 0 ? null : inside;
    }

    private static JsonNode Describe(TransitionBoundaryItem boundary)
    {
        string confidence = Math.Round(boundary.Confidence, 2).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);
        return JsonValue.Create(string.Equals(boundary.Type, "cut", StringComparison.Ordinal)
            ? $"cut {confidence}"
            : $"{boundary.Type} f{boundary.FirstFrame}-{boundary.LastFrame} {confidence}")!;
    }
}
