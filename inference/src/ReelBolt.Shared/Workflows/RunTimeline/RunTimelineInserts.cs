using System.Text.Json;
using System.Text.Json.Nodes;
using ReelBolt.Shared.Editing;

namespace ReelBolt.Shared.Workflows.RunTimeline;

/// <summary>One tracked corner of an insert on the film's canvas, in output pixels: 0 = top-left, 1 = top-right, 2 = bottom-left, 3 = bottom-right.</summary>
public sealed record AnchorInsertCorner(
    long Frame,
    double X0, double Y0,
    double X1, double Y1,
    double X2, double Y2,
    double X3, double Y3);

/// <summary>One tracked frame of a curved insert's surface control grid, in canvas fractions, row-major (frame 0 is the insert's own first frame).</summary>
public sealed record AnchorInsertMeshFrame(long Frame, IReadOnlyList<QuadPoint> Points);

/// <summary>The control grid of a curved insert's surface, in canvas fractions, row-major: the first frame's points, plus every frame's grid when it moves.</summary>
public sealed record AnchorInsertMesh(
    int Columns,
    int Rows,
    IReadOnlyList<QuadPoint> Points,
    IReadOnlyList<AnchorInsertMeshFrame>? Frames = null);

/// <summary>
/// The compile's resolved content shaping for one insert, in the document's own terms: the pad (<c>contain</c>) or crop
/// (<c>cover</c>) target box, or <c>Stretch</c> with no box, plus the matted overscan pad factor the compile appended.
/// <c>null</c> warps the content whole.
/// </summary>
public sealed record AnchorInsertFit(string Word, int TargetWidth, int TargetHeight, double Overscan = 0);

/// <summary>
/// One screen insert a timeline-edition compile composited, kept in the compile's own output as the run timeline expresses it: its program window,
/// the content file (or, for a plate guard, the solid <see cref="Fill"/> colour it shows instead), the tracked quad per frame, the matte, the
/// reflections, the mesh, the content fit, the dip treatment and the sound its content carries.
/// </summary>
public sealed record AnchorInsert(
    string Id,
    double StartSec,
    double EndSec,
    Guid ContentFileId,
    IReadOnlyList<AnchorInsertCorner> Keys,
    string? MatteColor = null,
    double MatteSimilarity = 0,
    double MatteBlend = 0,
    int? MatteDominance = null,
    double ReflectionStrength = 0,
    double ReflectionBlur = 0,
    AnchorInsertMesh? Mesh = null,
    double AudioPlaySec = 0,
    double AudioGainDb = 0,
    double AudioFadeOutSec = 0,
    AnchorInsertFit? ContentFit = null,
    string? ContentDips = null,
    string? Fill = null);

/// <summary>
/// The screen inserts a timeline-edition compile composited, kept in the compile's own output so every later fold of the run (a resume, a change,
/// a replay) lays them where and how the compile did. Written only when the compile was on the new engine; every other compile output is unchanged.
/// A new-engine compile output that composited inserts but has no such member was written before it existed, and its film is refused
/// (<see cref="RunTimelineGraphics.MissingCode"/>) rather than made from a guess.
/// </summary>
public static class RunTimelineInserts
{
    /// <summary>The compile output member listing each composited insert.</summary>
    public const string Member = "insertPlacements";

    /// <summary>The compile output member the compile writes when it resolved inserts at all (with <c>appliedInsertCount</c>).</summary>
    public const string ResolvedMember = "inserts";

    /// <summary>The plain sentence of the refusal; it names the screen inserts.</summary>
    public const string MissingMessage =
        "The screen inserts in this run were made before the timeline kept them, so the film was not rendered from it. Run the video step again.";

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    /// <summary>Writes the member into <paramref name="output"/>.</summary>
    public static void Write(JsonObject output, IEnumerable<AnchorInsert> inserts) =>
        output[Member] = new JsonArray([.. inserts.Select(i => JsonSerializer.SerializeToNode(i, Options))]);

    /// <summary>The kept inserts of a compile output, or null when it has no such member (or it is unreadable). A malformed entry is skipped.</summary>
    public static IReadOnlyList<AnchorInsert>? Read(string? outputJson)
    {
        if (Parse(outputJson) is not { } o || o[Member] is not JsonArray array) return null;
        List<AnchorInsert> kept = [];
        foreach (JsonNode? node in array)
        {
            try
            {
                if (node.Deserialize<AnchorInsert>(Options) is { Id.Length: > 0 } insert && IsLaid(insert)) kept.Add(insert);
            }
            catch (JsonException)
            {
            }
        }

        return kept;
    }

    /// <summary>
    /// True when an entry holds what a fold can lay: a finite window, either a content file or a well-formed solid fill (never both), at least
    /// one finite corner row, a finite mesh grid and a well-formed content fit.
    /// </summary>
    private static bool IsLaid(AnchorInsert insert) =>
        double.IsFinite(insert.StartSec) && double.IsFinite(insert.EndSec) && insert.EndSec > insert.StartSec
        && (insert.Fill is null ? insert.ContentFileId != Guid.Empty : insert.ContentFileId == Guid.Empty && IsFillColour(insert.Fill))
        && insert.Keys.Count > 0
        && insert.Keys.All(k => double.IsFinite(k.X0) && double.IsFinite(k.Y0) && double.IsFinite(k.X1) && double.IsFinite(k.Y1)
            && double.IsFinite(k.X2) && double.IsFinite(k.Y2) && double.IsFinite(k.X3) && double.IsFinite(k.Y3))
        && (insert.Mesh is null
            || (insert.Mesh.Columns >= 2 && insert.Mesh.Rows >= 2 && insert.Mesh.Points is { } points
                && points.Count == insert.Mesh.Columns * insert.Mesh.Rows
                && points.All(p => p is not null && double.IsFinite(p.X) && double.IsFinite(p.Y)))
            && (insert.Mesh.Frames is null
                || (insert.Mesh.Frames.Count > 0
                    && insert.Mesh.Frames.All(f => f.Points is { } framePoints
                        && framePoints.Count == insert.Mesh.Columns * insert.Mesh.Rows
                        && framePoints.All(p => p is not null && double.IsFinite(p.X) && double.IsFinite(p.Y))))))
        && (insert.ContentFit is null || IsFitLaid(insert.ContentFit))
        && (insert.ContentDips is null || insert.ContentDips is "Freeze" or "Cut");

    /// <summary>True for a <c>#RRGGBB</c> colour, the document's spelling of an insert's solid fill.</summary>
    public static bool IsFillColour(string fill) => fill is { Length: 7 } && fill[0] == '#' && fill.Skip(1).All(Uri.IsHexDigit);

    /// <summary>True when a carried content fit is in the document's vocabulary and bounds.</summary>
    private static bool IsFitLaid(AnchorInsertFit fit) =>
        double.IsFinite(fit.Overscan) && fit.Overscan is >= 0 and <= 1
        && (fit.Word is "contain" or "cover"
            ? fit.TargetWidth is >= 2 and <= 32768 && fit.TargetHeight is >= 2 and <= 32768
            : fit.Word == "stretch" && fit.TargetWidth == 0 && fit.TargetHeight == 0);

    /// <summary>True when the output composited inserts but does not keep them (written before the member existed).</summary>
    public static bool IsMissing(string? outputJson) =>
        Parse(outputJson) is { } o && o[Member] is null && o[ResolvedMember] is JsonObject resolved
        && resolved["appliedInsertCount"] is JsonValue count && count.TryGetValue(out int applied) && applied > 0;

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
