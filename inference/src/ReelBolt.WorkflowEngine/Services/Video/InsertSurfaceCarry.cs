using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;

namespace ReelBolt.WorkflowEngine.Services.Video;

/// <summary>
/// The one conversion of the compile's resolved insert into the document's carried surface, matte and reflections.
/// The compile's kept insert record (<c>insertPlacements</c>) and the timeline manifest both read it, so the two
/// cannot describe the same insert differently.
/// </summary>
public static class InsertSurfaceCarry
{
    /// <summary>
    /// The compile's resolved mesh as a document surface: the same <c>(Rows+1) x (Cols+1)</c> control grid, in canvas
    /// fractions and insert-relative frames, with every frame kept only when the grid moves. A grid that does not match
    /// its declared shape yields <c>null</c>.
    /// </summary>
    public static InsertSurface? SurfaceOf(InsertMeshPlan? plan, int canvasWidth, int canvasHeight)
    {
        if (plan is null || plan.Keyframes is not { Count: > 0 }) return null;
        int columns = plan.Cols + 1, rows = plan.Rows + 1;
        double cw = Math.Max(2, canvasWidth), ch = Math.Max(2, canvasHeight);
        List<QuadPoint>? first = null;
        bool moving = false;
        List<InsertSurfaceFrame> frames = [];
        foreach (InsertMeshFrame frame in plan.Keyframes)
        {
            (double X, double Y)[][] grid = frame.ControlPoints;
            if (grid.Length != rows || grid.Any(row => row.Length != columns)) return null;
            List<QuadPoint> points = [];
            foreach ((double X, double Y)[] row in grid)
                foreach ((double X, double Y) point in row)
                    points.Add(new QuadPoint(Math.Clamp(point.X / cw, -1, 2), Math.Clamp(point.Y / ch, -1, 2)));
            first ??= points;
            if (!moving && !SameGrid(first, points)) moving = true;
            frames.Add(new InsertSurfaceFrame(frame.FrameIndex, points));
        }

        if (first is null) return null;
        return new InsertSurface("mesh", columns, rows, first, moving && frames.Count > 1 ? frames : null);
    }

    /// <summary>The compile's applied chroma matte as the document's keyer. <c>null</c> is an opaque insert.</summary>
    public static ChromaKeyer? MatteOf(VideoInsertChromaKey? key) =>
        key is null ? null : new ChromaKeyer($"#{key.R:X2}{key.G:X2}{key.B:X2}", key.Similarity, key.Blend, 0, key.PlateDominance);

    /// <summary>The compile's reflection transfer as the document's reflections. <c>null</c> is none.</summary>
    public static InsertReflections? ReflectionsOf(bool transfer) => transfer ? new InsertReflections(1, 0) : null;

    private static bool SameGrid(IReadOnlyList<QuadPoint> a, IReadOnlyList<QuadPoint> b)
    {
        if (a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
            if (a[i].X != b[i].X || a[i].Y != b[i].Y) return false;
        return true;
    }
}
