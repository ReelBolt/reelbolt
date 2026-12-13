using System.Security.Cryptography;
using System.Text;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Services.Video.TimelineRender;

namespace ReelBolt.WorkflowEngine.Services.Video;

/// <summary>
/// The host's resolved answer for one insert intent, as it travels over the engine protocol
/// (docs/engine-binary.md). It mirrors the numbers <see cref="ResolvedScreenInsert"/> carries for
/// the renderer's geometry and matte, and deliberately carries no filter text, no path and no
/// storage key: the engine rebuilds every string from these numbers and the content asset the
/// request already staged. Coordinates are PIXEL space on the canonical canvas, exactly like
/// <see cref="InsertQuadFrame"/> and <see cref="InsertMeshFrame"/>.
/// </summary>
public sealed record InsertResolutionWire(
    IReadOnlyList<InsertQuadFrameWire> Keyframes,
    InsertMeshWire? Mesh = null,
    InsertMatteWire? Matte = null,
    bool TransferReflections = false,
    InsertContentFitWire? ContentFit = null,
    double ContentOverscan = 0,
    int CanvasWidth = 0,
    int CanvasHeight = 0)
{
    /// <summary>How many corner keyframes one insert may carry; the compile's own <c>MaxInsertExprKeyframes</c> ceiling.</summary>
    public const int MaxKeyframes = 5000;

    /// <summary>Most mesh cells (rows × cols) one insert may carry, matching the compile's mesh limits.</summary>
    public const int MaxMeshCells = 64;

    /// <summary>Largest canvas side the engine will render.</summary>
    public const int MaxCanvasSide = 8192;

    /// <summary>Largest fit target box side the compile can produce (<c>InsertContentFitFilter.MaxFitTargetPx</c>).</summary>
    public const int MaxFitTargetPx = 32768;

    /// <summary>Most insert intents one document may carry.</summary>
    public const int MaxInsertsPerDocument = 16;

    /// <summary>Total corner and mesh keyframes across every insert in one render.</summary>
    public const long TotalKeyframeCap = 80_000;

    /// <summary>Largest UTF-8 size of the <c>insertResolutions</c> object, checked before it is deserialized.</summary>
    public const int MaxPayloadBytes = 4 * 1024 * 1024;

    /// <summary>
    /// Builds the wire form from a hosted resolver's answer. The canvas is the canonical encode frame the
    /// resolver measured against (<see cref="VideoAnalysisMedia.Width"/>/<see cref="VideoAnalysisMedia.Height"/>).
    /// </summary>
    public static InsertResolutionWire From(ResolvedScreenInsert insert, int canvasWidth, int canvasHeight) => new(
        insert.Keyframes
            .Select(k => new InsertQuadFrameWire(k.FrameIndex, k.X0, k.Y0, k.X1, k.Y1, k.X2, k.Y2, k.X3, k.Y3))
            .ToList(),
        insert.Mesh is { } mesh
            ? new InsertMeshWire(
                mesh.Rows,
                mesh.Cols,
                mesh.Keyframes
                    .Select(f => new InsertMeshFrameWire(
                        f.FrameIndex,
                        f.ControlPoints.SelectMany(row => row.Select(p => new[] { p.X, p.Y })).ToList()))
                    .ToList())
            : null,
        insert.Matte is { } matte
            ? new InsertMatteWire(matte.R, matte.G, matte.B, matte.Similarity, matte.Blend, matte.PlateDominance)
            : null,
        insert.TransferReflections,
        insert.ContentFit is { } fit
            ? new InsertContentFitWire(WordOf(fit.Word), fit.TargetWidth, fit.TargetHeight)
            : null,
        insert.ContentOverscan,
        canvasWidth,
        canvasHeight);

    /// <summary>Validates every number the engine will put into a filter graph. Throws on the first bad field.</summary>
    public void Validate()
    {
        if (CanvasWidth is < 16 or > MaxCanvasSide || CanvasHeight is < 16 or > MaxCanvasSide)
        {
            throw new InsertResolutionWireException("canvas", $"the canvas must be between 16 and {MaxCanvasSide} pixels a side");
        }

        if (Keyframes is null || Keyframes.Count == 0)
        {
            throw new InsertResolutionWireException("keyframes", "at least one corner keyframe is required");
        }

        if (Keyframes.Count > MaxKeyframes)
        {
            throw new InsertResolutionWireException("keyframes", $"at most {MaxKeyframes} corner keyframes are allowed");
        }

        long previousFrame = -1;
        for (int i = 0; i < Keyframes.Count; i++)
        {
            InsertQuadFrameWire frame = Keyframes[i] ?? throw new InsertResolutionWireException($"keyframes[{i}]", "the keyframe is null");
            if (frame.FrameIndex < 0 || frame.FrameIndex <= previousFrame)
            {
                throw new InsertResolutionWireException($"keyframes[{i}].frameIndex", "frame indices must be non-negative and strictly increasing");
            }

            previousFrame = frame.FrameIndex;
            CheckX(frame.X0, $"keyframes[{i}].x0");
            CheckY(frame.Y0, $"keyframes[{i}].y0");
            CheckX(frame.X1, $"keyframes[{i}].x1");
            CheckY(frame.Y1, $"keyframes[{i}].y1");
            CheckX(frame.X2, $"keyframes[{i}].x2");
            CheckY(frame.Y2, $"keyframes[{i}].y2");
            CheckX(frame.X3, $"keyframes[{i}].x3");
            CheckY(frame.Y3, $"keyframes[{i}].y3");
        }

        ValidateMesh(Mesh);
        ValidateMatte(Matte);
        ValidateFit(ContentFit);
        if (!double.IsFinite(ContentOverscan) || ContentOverscan is < 0 or > 1)
        {
            throw new InsertResolutionWireException("contentOverscan", "contentOverscan must be between 0 and 1");
        }
    }

    /// <summary>The geometry the renderer consumes, with this payload's own canvas and no path or filter text.</summary>
    public ResolvedScreenInsert ToResolved() => new(
        RegionId: string.Empty,
        LocalAssetPath: string.Empty,
        OutputStartSec: 0,
        OutputEndSec: 0,
        Keyframes: Keyframes
            .Select(k => new InsertQuadFrame(k.FrameIndex, k.X0, k.Y0, k.X1, k.Y1, k.X2, k.Y2, k.X3, k.Y3))
            .ToList(),
        FpsNum: 1,
        FpsDen: 1,
        Mesh: Mesh is { } mesh
            ? new InsertMeshPlan(
                mesh.Rows,
                mesh.Cols,
                mesh.Keyframes
                    .Select(f => new InsertMeshFrame(f.FrameIndex, ToRows(f.Points, mesh.Cols + 1)))
                    .ToList())
            : null,
        Matte: Matte is { } matte
            ? new VideoInsertChromaKey(matte.R, matte.G, matte.B, matte.Similarity, matte.Blend, 0, matte.PlateDominance)
            : null,
        TransferReflections: TransferReflections,
        ContentFit: ContentFit is { } fit
            ? new InsertContentFitFilter.InsertContentFitPlan(WordOf(fit.Mode) ?? InsertContentFit.Auto, fit.TargetWidth, fit.TargetHeight)
            : null,
        ContentOverscan: ContentOverscan);

    private static (double X, double Y)[][] ToRows(IReadOnlyList<double[]> points, int rowLength)
    {
        var rows = new (double X, double Y)[points.Count / rowLength][];
        for (int r = 0; r < rows.Length; r++)
        {
            var row = new (double X, double Y)[rowLength];
            for (int c = 0; c < rowLength; c++)
            {
                double[] point = points[r * rowLength + c];
                row[c] = (point[0], point[1]);
            }

            rows[r] = row;
        }

        return rows;
    }

    private void ValidateMesh(InsertMeshWire? mesh)
    {
        if (mesh is null)
        {
            return;
        }

        if (mesh.Rows < 1 || mesh.Cols < 1 || (long)mesh.Rows * mesh.Cols > MaxMeshCells)
        {
            throw new InsertResolutionWireException("mesh", $"a mesh must have between 1 and {MaxMeshCells} cells");
        }

        if (mesh.Keyframes is null || mesh.Keyframes.Count == 0 || mesh.Keyframes.Count > MaxKeyframes)
        {
            throw new InsertResolutionWireException("mesh.keyframes", $"a mesh needs 1 to {MaxKeyframes} keyframes");
        }

        int expected = (mesh.Rows + 1) * (mesh.Cols + 1);
        long previousFrame = -1;
        for (int i = 0; i < mesh.Keyframes.Count; i++)
        {
            InsertMeshFrameWire frame = mesh.Keyframes[i] ?? throw new InsertResolutionWireException($"mesh.keyframes[{i}]", "the keyframe is null");
            if (frame.FrameIndex < 0 || frame.FrameIndex <= previousFrame)
            {
                throw new InsertResolutionWireException($"mesh.keyframes[{i}].frameIndex", "frame indices must be non-negative and strictly increasing");
            }

            previousFrame = frame.FrameIndex;
            if (frame.Points is null || frame.Points.Count != expected)
            {
                throw new InsertResolutionWireException($"mesh.keyframes[{i}].points", $"a mesh frame needs exactly {expected} points");
            }

            for (int p = 0; p < frame.Points.Count; p++)
            {
                double[] point = frame.Points[p];
                if (point is not { Length: 2 })
                {
                    throw new InsertResolutionWireException($"mesh.keyframes[{i}].points[{p}]", "a mesh point must be [x, y]");
                }

                CheckX(point[0], $"mesh.keyframes[{i}].points[{p}].x");
                CheckY(point[1], $"mesh.keyframes[{i}].points[{p}].y");
            }
        }
    }

    private static void ValidateMatte(InsertMatteWire? matte)
    {
        if (matte is null)
        {
            return;
        }

        if (matte.R is < 0 or > 255 || matte.G is < 0 or > 255 || matte.B is < 0 or > 255)
        {
            throw new InsertResolutionWireException("matte", "the matte colour channels must be between 0 and 255");
        }

        if (!double.IsFinite(matte.Similarity) || matte.Similarity is < 0 or > 1
            || !double.IsFinite(matte.Blend) || matte.Blend is < 0 or > 1)
        {
            throw new InsertResolutionWireException("matte", "matte similarity and blend must be between 0 and 1");
        }

        if (matte.PlateDominance is { } dominance && dominance is < 0 or > 255)
        {
            throw new InsertResolutionWireException("matte.plateDominance", "plateDominance must be between 0 and 255");
        }
    }

    private static void ValidateFit(InsertContentFitWire? fit)
    {
        if (fit is null)
        {
            return;
        }

        if (WordOf(fit.Mode) is null)
        {
            throw new InsertResolutionWireException("contentFit.mode", "contentFit.mode must be contain, cover, stretch or auto");
        }

        if (fit.TargetWidth is < 0 or > MaxFitTargetPx || fit.TargetHeight is < 0 or > MaxFitTargetPx)
        {
            throw new InsertResolutionWireException("contentFit", $"the target box must be between 0 and {MaxFitTargetPx} pixels a side");
        }
    }

    private void CheckX(double value, string field)
    {
        if (!double.IsFinite(value) || value < -CanvasWidth || value > 2d * CanvasWidth)
        {
            throw new InsertResolutionWireException(field, "the coordinate is not a finite value inside the canvas's generous bounds");
        }
    }

    private void CheckY(double value, string field)
    {
        if (!double.IsFinite(value) || value < -CanvasHeight || value > 2d * CanvasHeight)
        {
            throw new InsertResolutionWireException(field, "the coordinate is not a finite value inside the canvas's generous bounds");
        }
    }

    private static string WordOf(InsertContentFit fit) => fit switch
    {
        InsertContentFit.Contain => "contain",
        InsertContentFit.Cover => "cover",
        InsertContentFit.Stretch => "stretch",
        _ => "auto"
    };

    private static InsertContentFit? WordOf(string? word) => word switch
    {
        "contain" => InsertContentFit.Contain,
        "cover" => InsertContentFit.Cover,
        "stretch" => InsertContentFit.Stretch,
        "auto" => InsertContentFit.Auto,
        _ => null
    };
}

/// <summary>One corner keyframe in PIXEL space on the canonical canvas, frame 0 = the insert's on-screen start.</summary>
public sealed record InsertQuadFrameWire(
    long FrameIndex,
    double X0, double Y0, double X1, double Y1, double X2, double Y2, double X3, double Y3);

/// <summary>A non-planar insert's mesh: <see cref="Rows"/> × <see cref="Cols"/> cells of control points.</summary>
public sealed record InsertMeshWire(int Rows, int Cols, IReadOnlyList<InsertMeshFrameWire> Keyframes);

/// <summary>One mesh keyframe's (Rows+1) × (Cols+1) control points, row-major, each <c>[x, y]</c> in canvas pixels.</summary>
public sealed record InsertMeshFrameWire(long FrameIndex, IReadOnlyList<double[]> Points);

/// <summary>The silhouette matte's colour and keying parameters.</summary>
public sealed record InsertMatteWire(int R, int G, int B, double Similarity, double Blend, int? PlateDominance = null);

/// <summary>The content's aspect fit: the word plus the target box in the content's own pixel scale.</summary>
public sealed record InsertContentFitWire(string Mode, int TargetWidth, int TargetHeight);

/// <summary>The named refusals a resolved insert can produce. Public so the engine host can answer them.</summary>
public static class InsertWireCodes
{
    public const string Unresolved = "INSERT_UNRESOLVED";
    public const string Invalid = "INSERT_INVALID";
    public const string UnresolvedMessage =
        "The host did not resolve a screen insert this film asks for, so the film was not made. " +
        "Resolve every screen insert before rendering.";
    public const string InvalidMessage =
        "The host's screen-insert resolution is not valid, so the film was not made.";
}

/// <summary>
/// A stable key for one <see cref="InsertIntent"/>, computed from the intent's own fields. The engine
/// and the host both derive it, so a resolution survives flattening (compound and multicam clips get
/// derived item ids) and two identical intents share the same answer.
/// </summary>
public static class InsertIntentKey
{
    public static string For(InsertIntent intent)
    {
        ArgumentNullException.ThrowIfNull(intent);
        var builder = new StringBuilder();
        void Add(string? text) => builder.Append(text?.Length ?? -1).Append(':').Append(text ?? string.Empty).Append('|');
        void AddNumber(double value) => Add(value.ToString("R", System.Globalization.CultureInfo.InvariantCulture));

        Add(intent.MediaRef);
        Add(intent.RegionId);
        Add(intent.Content.Kind);
        Add(intent.Content.ProjectFileId?.ToString("D"));
        Add(intent.Content.StepOrder?.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Add(intent.Content.StepResultId?.ToString("D"));
        Add(intent.Surface);
        Add(intent.Matte);
        Add(intent.Reflections);
        Add(intent.Fit);
        AddNumber(intent.Overscan);
        Add(intent.SourceIndex?.ToString(System.Globalization.CultureInfo.InvariantCulture));
        AddNumber(intent.MinConfidence);
        Add(intent.MaxMeshCells.ToString(System.Globalization.CultureInfo.InvariantCulture));
        AddNumber(intent.MeshTolerancePx);
        AddNumber(intent.MinCurvature);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())));
    }
}

/// <summary>
/// The host's insert answers, as the render environment carries them: eager by <see cref="InsertIntentKey"/>,
/// a lazy callback for an eager miss, and the request's staged assets (the content of each intent comes from
/// the intent's own content ref, checked against these).
/// </summary>
public sealed record InsertWireRenderContext(
    IReadOnlyDictionary<string, InsertResolutionWire>? Resolutions,
    Func<InsertIntent, CancellationToken, Task<InsertResolutionWire?>>? ResolveInsert,
    IReadOnlyDictionary<AssetRef, LocalAsset> Assets);

/// <summary>A resolved insert payload that fails the engine's bounds. <see cref="Field"/> names the offending number.</summary>
public sealed class InsertResolutionWireException(string field, string message) : Exception(message)
{
    public string Field { get; } = field;
}
