using System.Text.Json;
using System.Text.Json.Nodes;

namespace ReelBolt.Shared.Workflows.RunTimeline;

/// <summary>One tracked corner of a censor target on one output frame, in canvas pixels.</summary>
public sealed record AnchorCensorBox(long FrameIndex, double X0, double Y0, double X1, double Y1, double X2, double Y2, double X3, double Y3);

/// <summary>
/// One labelled region a censoring compile resolved: the label it hid, how it hid it (the style word), the margin it grew the tracked box by and the
/// hold it kept the ends for, the source it lives in, the program window it survives into and the tracked corners of every frame. The render obscures
/// exactly this box through the compile's own censor builder.
/// </summary>
public sealed record AnchorCensorRegion(
    string Key, string? Label, string Style, double Padding, double HoldSec, int SourceIndex,
    double OutputStartSec, double OutputEndSec, int FpsNum, int FpsDen, IReadOnlyList<AnchorCensorBox> Boxes);

/// <summary>The censored regions of one compile, with the canvas their boxes are measured on.</summary>
public sealed record AnchorCensorPlan(int CanvasWidth, int CanvasHeight, IReadOnlyList<AnchorCensorRegion> Regions);

/// <summary>
/// The censor targets a compile resolved, kept in its own output so the render of the run timeline obscures the same boxes as the compile: each region's
/// label, style, padding, hold, source and program window, and the tracked corners of its frames. Written only by a compile that censors; every other
/// compile output is unchanged.
/// </summary>
public static class RunTimelineCensorRegions
{
    /// <summary>The compile output member holding the resolved regions (distinct from the compile's own <c>censor</c> EDL node).</summary>
    public const string Member = "censorRegionPlan";

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    /// <summary>Writes the member into <paramref name="output"/>.</summary>
    public static void Write(JsonObject output, AnchorCensorPlan plan) => output[Member] = JsonSerializer.SerializeToNode(plan, Options);

    /// <summary>The kept regions of a compile output, or null when it has no such member (or it is unreadable).</summary>
    public static AnchorCensorPlan? Read(string? outputJson)
    {
        if (Parse(outputJson) is not { } o || o[Member] is not JsonObject node) return null;
        try
        {
            AnchorCensorPlan? plan = node.Deserialize<AnchorCensorPlan>(Options);
            if (plan is null || plan.CanvasWidth <= 0 || plan.CanvasHeight <= 0) return null;
            if (plan.Regions is null) return null;
            return plan with { Regions = [.. plan.Regions.Where(IsSane)] };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool IsSane(AnchorCensorRegion? r) =>
        r is { Key.Length: >= 1 and <= 64 } && Styles.Contains(r.Style)
        && double.IsFinite(r.Padding) && r.Padding is >= 0 and <= 1
        && double.IsFinite(r.HoldSec) && r.HoldSec is >= 0 and <= 3
        && double.IsFinite(r.OutputStartSec) && double.IsFinite(r.OutputEndSec) && r.OutputEndSec > r.OutputStartSec
        && r.FpsNum > 0 && r.FpsDen > 0 && r.Boxes is { Count: > 0 }
        && r.Boxes.All(b => b is not null && b.FrameIndex >= 0
            && double.IsFinite(b.X0) && double.IsFinite(b.Y0) && double.IsFinite(b.X1) && double.IsFinite(b.Y1)
            && double.IsFinite(b.X2) && double.IsFinite(b.Y2) && double.IsFinite(b.X3) && double.IsFinite(b.Y3));

    /// <summary>The censor styles the compile draws, as the words the plan keeps.</summary>
    public static readonly IReadOnlySet<string> Styles = new HashSet<string>(StringComparer.Ordinal) { "Blur", "Pixelate", "Fill" };

    private static JsonObject? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            return JsonNode.Parse(json) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
