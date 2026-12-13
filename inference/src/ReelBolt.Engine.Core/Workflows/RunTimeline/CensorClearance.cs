using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;

namespace ReelBolt.Shared.Workflows.RunTimeline;

/// <summary>One stretch of program time, in seconds, in which the picture of a run timeline must be blank (a censored stretch, widened outward).</summary>
public sealed record CensorWindow(int SourceIndex, double StartSec, double EndSec);

/// <summary>One picture placement a censoring compile produced: which source (and the file it is, the compile's own source map), which source stretch, where it played in the program, at what rate.</summary>
public sealed record CensorPlacement(int SourceIndex, double SourceStartSec, double SourceEndSec, double StartSec, double EndSec, double Rate, AssetRef? Asset = null);

/// <summary>One tracked censor box in program time and canvas pixels, as the compile drew it.</summary>
public sealed record CensorBox(double TimeSec, double X0, double Y0, double X1, double Y1, double X2, double Y2, double X3, double Y3);

/// <summary>One labelled censor region carried to the run timeline: the style, the margin and hold the compile resolved, and its tracked boxes in program time on the render canvas.</summary>
public sealed record CensorRegion(int SourceIndex, double StartSec, double EndSec, string Style, double Padding, int FpsNum, int FpsDen, IReadOnlyList<CensorBox> Boxes);

/// <summary>
/// The only proof a renderer accepts that censoring was settled for a render, BOUND to the document it cleared (id) and the revision of it. Its
/// constructor is private and the only way to make one is the internal nested <see cref="Issue"/> factory, which exactly two places call:
/// <c>RunTimelineCensorGuard</c> for a run (its regions, its windows, or none after it checked there are none) and <see cref="CensorGrantVerifier"/>
/// for a verified host grant (the engine's run-timeline path). A stored editor timeline needs no clearance at all. A guard test fails when any other type calls the factory. The renderer
/// refuses a document the clearance was not made for.
/// </summary>
public sealed class CensorClearance
{
    private CensorClearance(
        Guid documentId, long revision, IReadOnlyList<CensorWindow> windows,
        IReadOnlyList<CensorRegion>? regions = null, int canvasWidth = 0, int canvasHeight = 0)
    {
        DocumentId = documentId;
        Revision = revision;
        Windows = windows;
        Regions = regions ?? [];
        CanvasWidth = canvasWidth;
        CanvasHeight = canvasHeight;
    }

    internal static class Issue
    {
        internal static CensorClearance For(
            Guid documentId, long revision, IReadOnlyList<CensorWindow> windows,
            IReadOnlyList<CensorRegion>? regions = null, int canvasWidth = 0, int canvasHeight = 0) =>
            new(documentId, revision, windows, regions, canvasWidth, canvasHeight);
    }

    /// <summary>The document this clearance was made for.</summary>
    public Guid DocumentId { get; }

    /// <summary>The revision of the run timeline it cleared (0 for a stored editor timeline).</summary>
    public long Revision { get; }

    /// <summary>The stretches of program time to blank as the last picture stage, where the carried regions do not cover the picture; empty when none.</summary>
    public IReadOnlyList<CensorWindow> Windows { get; }

    /// <summary>The carried labelled regions the render obscures through the compile's own censor builder; empty when none was carried.</summary>
    public IReadOnlyList<CensorRegion> Regions { get; }

    /// <summary>The canvas the carried boxes are measured on (0 when nothing was carried).</summary>
    public int CanvasWidth { get; }

    /// <summary>The canvas the carried boxes are measured on (0 when nothing was carried).</summary>
    public int CanvasHeight { get; }

    /// <summary>True when the film hides anything at all (a carried region or a blank window): the render keeps its hard cuts and writes no manifest.</summary>
    public bool Censored => Windows.Count > 0 || Regions.Count > 0;
}

/// <summary>A row that names one stored editor timeline. Kept for the entity's marker; no clearance factory takes it any more.</summary>
public interface IStoredTimelineRow
{
    Guid Id { get; }
}

public static class RunTimelineDocumentNames
{
    public const string Shadow = "Shadow timeline";
}
