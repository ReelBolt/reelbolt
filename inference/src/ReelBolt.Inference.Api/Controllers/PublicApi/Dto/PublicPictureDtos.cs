using ReelBolt.Inference.Api.Services.Assistant;
using ReelBolt.Shared.Styles;

namespace ReelBolt.Inference.Api.Controllers.PublicApi.Dto;

public sealed record PublicPictureTransform(
    double X = 0, double Y = 0, double Scale = 1, double Rotation = 0, bool FlipX = false, bool FlipY = false);

public sealed record PublicPictureCrop(double X = 0, double Y = 0, double W = 1, double H = 1);

public sealed record PublicPictureStroke(string Color = "#000000", double Width = 0);

public sealed record PublicPictureShadow(
    string Color = "rgba(0,0,0,0.6)", double Blur = 0, double OffsetX = 0, double OffsetY = 0);

public sealed record PublicPictureText(
    string? Text = null,
    string FontFamily = "Chakra Petch",
    int FontWeight = 700,
    double FontSize = 96,
    double LineHeight = 1.05,
    double LetterSpacing = 0,
    string Align = "left",
    string Color = "#ffffff",
    PublicPictureStroke? Stroke = null,
    PublicPictureShadow? Shadow = null,
    double? MaxWidth = null,
    bool Uppercase = false);

public sealed record PublicPictureLayerView(
    string Id,
    int ZOrder,
    string Role,
    string Kind,
    string Label,
    string? SourceFileId,
    string MimeType,
    int? Width,
    int? Height,
    double Opacity,
    PublicPictureTransform Transform,
    bool Visible,
    bool Locked,
    string BlendMode,
    PublicPictureText? Text,
    bool HasMatte,
    PublicPictureCrop? Crop,
    DateTime CreatedAt);

public sealed record PublicPictureDocumentView(
    string Id,
    string ProjectId,
    string? Name,
    string? SourceFileId,
    int Revision,
    int? CanvasWidth,
    int? CanvasHeight,
    string? BackgroundColor,
    IReadOnlyList<PublicPictureLayerView> Layers,
    DateTime CreatedAt,
    DateTime UpdatedAt);

/// <summary>
/// A picture from one of the project's image files (<c>sourceFileId</c>), or a blank one (<c>width</c> and
/// <c>height</c> in pixels, optional <c>backgroundColor</c>).
/// </summary>
public sealed record PublicCreatePictureDocumentRequest(
    string? SourceFileId, string? Name, int? Width, int? Height, string? BackgroundColor);

public sealed record PublicAddTextLayerRequest(
    PublicPictureText? Text, PublicPictureTransform? Transform, string? Role, string? Label);

/// <summary>An absent field is left alone. <c>baseRevision</c> refuses the edit when the picture moved on.</summary>
public sealed record PublicEditPictureLayerRequest(
    string? Role,
    int? ZOrder,
    double? Opacity,
    PublicPictureTransform? Transform,
    bool? Visible,
    bool? Locked,
    string? BlendMode,
    string? Label,
    PublicPictureText? Text,
    PublicPictureCrop? Crop,
    int? BaseRevision);

/// <summary>An absent field is left alone; <c>canvasWidth</c> and <c>canvasHeight</c> of 0 restore the source image's size.</summary>
public sealed record PublicChangePictureCanvasRequest(
    string? Name, int? CanvasWidth, int? CanvasHeight, string? BackgroundColor, int? BaseRevision);

public sealed record PublicDeletedPictureLayerView(string LayerId, bool Deleted);

public sealed record PublicStylesListView(
    IReadOnlyList<PublicStylePresetView> Presets, IReadOnlyList<PublicStyleView> Styles);

public sealed record PublicStylePresetView(
    string Key, string Name, string Description, StyleConfig Config, string SuggestedFormat);

public sealed record PublicStyleView(
    string Id, string Name, string? Description, string? ProjectId, StyleConfig Config,
    DateTime CreatedAt, DateTime UpdatedAt);

/// <summary>Creates a style, or replaces the caller's own style when <c>styleId</c> is given.</summary>
public sealed record PublicSaveStyleRequest(
    string? StyleId, string? Name, string? Description, string? ProjectId, StyleConfig? Config);

public sealed record PublicDesignVersionView(int VersionNumber, string State, string Origin, DateTime CreatedAt, DateTime? ApprovedAt);

public sealed record PublicDesignBrandView(
    int VersionNumber, string? PrimaryColor, string? SecondaryColor, string? BackgroundColor, string? TextColor,
    string? HeadingFont, string? BodyFont, IReadOnlyList<string> Taglines);

public sealed record PublicDesignSystemView(
    string Kind, string Name, int? CurrentVersionNumber, DateTime? CurrentApprovedAt, int? LatestDraftVersionNumber,
    int PendingChanges, IReadOnlyList<PublicDesignVersionView> Versions, PublicDesignBrandView? Brand);

public sealed record PublicDesignSystemsView(IReadOnlyList<PublicDesignSystemView> Systems);

public sealed record PublicDesignChangeView(
    string Id, string Kind, string Trigger, double DriftScore, IReadOnlyList<string> ChangedPaths, string Status, DateTime RaisedAt);

public sealed record PublicDesignChangesView(IReadOnlyList<PublicDesignChangeView> Changes);

/// <summary><c>decision</c> is <c>reject</c>; <c>approve</c> is refused: a brand change is approved by a person on the Design system page.</summary>
public sealed record PublicDecideDesignChangeRequest(string? Decision, string? Note);

public sealed record PublicDesignChangeDecisionView(string Id, string Status, DateTime? DecidedAt);

public sealed record PublicCreditEstimate(
    double? Credits, double? LowCredits, double? HighCredits, double? RequiredCredits, string? Note);

public sealed record PublicPictureToolView(
    string Tool, string What, string Needs, bool Available, string? UnavailableBecause, PublicCreditEstimate? EstimatedCost);

public sealed record PublicPictureToolsView(IReadOnlyList<PublicPictureToolView> Tools, string? Note);

/// <summary>Rectangle as fractions of the layer, 0 to 1.</summary>
public sealed record PublicPictureArea(double Left, double Top, double Right, double Bottom);

/// <summary>
/// One AI picture operation. <c>tool</c> is erase, fill, expand, replaceBackground, relight, upscale, instruct, generate,
/// removeBackground or cutOut. The run needs the <c>estimateToken</c> the same body got from the estimate route.
/// <c>allowMediaEgress</c> is never granted over the API: a call that needs it is refused.
/// </summary>
public sealed record PublicPictureOperationRequest(
    string? Tool,
    string? LayerId,
    string? Prompt,
    PublicPictureArea? Area,
    int? Top,
    int? Right,
    int? Bottom,
    int? Left,
    int? Factor,
    int? Width,
    int? Height,
    IReadOnlyList<string>? ReferenceFileIds,
    IReadOnlyList<string>? Subjects,
    bool? AllowMediaEgress,
    string? EstimateToken);

public sealed record PublicOperationEstimateView(
    string Summary, PublicCreditEstimate EstimatedCost, string EstimateToken, bool Paid, bool? NeedsVerifiedEmail);

public sealed record PublicOperationResultView(string Summary, IReadOnlyList<string> LayerIds, string? Notice);

public sealed record PublicGraphicRequest(
    string? Description, string? Placement, int? Width, int? Height, string? RevisesLayerId, string? EstimateToken);

public sealed record PublicGraphicQueuedView(string GraphicId, string Status, string Summary);

public sealed record PublicGraphicJobView(
    string Id, string DocumentId, string Status, string Description, int FrameWidth, int FrameHeight, string Placement,
    string? RevisesLayerId, string? LayerId, string? Summary);

public sealed record PublicLookRequest(string? LayerId, string? Question, bool? AllowMediaEgress);

public sealed record PublicLookView(string? LayerId, string Layer, string Model, string Answer, bool Truncated);

public sealed record PublicDeletePictureLayersRequest(IReadOnlyList<string>? LayerIds);

public sealed record PublicDeletePictureLayersView(IReadOnlyList<string> Deleted);

/// <summary>Each field is optional; a supplied one changes the current approved value in a new unapproved draft.</summary>
public sealed record PublicSaveDesignSystemRequest(
    string? PrimaryColor, string? SecondaryColor, string? BackgroundColor, string? TextColor, string? HeadingFont,
    string? BodyFont, string? Tagline, string? GuidanceSummary, string[]? Tone, string[]? Dos, string[]? Donts,
    string[]? Vocabulary, string[]? LogoFileIds, string[]? IconFileIds, string[]? PreviewFileIds);

public sealed record PublicSaveDesignSystemView(bool Saved, string Summary, int? VersionNumber, string? State, bool AlreadyCurrent);

/// <summary>An ordered batch of picture edits against a required base revision; layers are addressed by name.</summary>
public sealed record PublicApplyPictureOpsRequest(int? BaseRevision, IReadOnlyList<PictureOp>? Ops);

public sealed record PublicPictureOpStep(int Step, string Op, string? Layer, string Did);

/// <summary>The receipt of one batch: the new revision, what each step did and the batch that undoes it.</summary>
public sealed record PublicApplyPictureOpsView(
    int Revision,
    int PreviousRevision,
    string Summary,
    IReadOnlyList<PublicPictureOpStep> Steps,
    IReadOnlyList<PictureOp> Inverse,
    IReadOnlyList<string> Irreversible);

public sealed record PublicPictureCheckCanvas(int Width, int Height, string Background);

public sealed record PublicPictureFinding(string Layer, string Issue, string Detail);

public sealed record PublicPictureCheckView(
    int Revision,
    PublicPictureCheckCanvas Canvas,
    int LayerCount,
    int VisibleLayerCount,
    bool Clean,
    IReadOnlyList<PublicPictureFinding> Findings,
    int FindingsNotShown);

public sealed record PublicPictureSummaryView(string Id, string? Name, string? SourceFileId, int Revision, int LayerCount, DateTime CreatedAt, DateTime UpdatedAt);


public sealed record PublicDeletedPictureView(string DocumentId, bool Deleted);

/// <summary>Places one of the project's images as the top layer of a picture.</summary>
public sealed record PublicLayerFromFileRequest(string? FileId, string? Role, string? Label);

/// <summary>Gives a bitmap layer a mask from a PNG project file of exactly the layer's pixel size.</summary>
public sealed record PublicSetMatteRequest(string? FileId);

public sealed record PublicMatteView(string LayerId, bool HasMatte, string Summary);

/// <summary>Records a rendered image the project holds as an export of the picture; the server does not render layers.</summary>
public sealed record PublicCreateExportRequest(string? FileId, string? FileName);

public sealed record PublicPictureExportView(string Id, string? FileId, int Width, int Height, int Revision, DateTime CreatedAt);


public sealed record PublicCreatedExportView(string? FileId, string? File, int Width, int Height, string Summary);

public sealed record PublicPictureUsageView(string FileId, int Pictures);

public sealed record PublicCutOutPoint(int X, int Y, int Label);

public sealed record PublicCutOutBox(int XMin, int YMin, int XMax, int YMax);

/// <summary>Cuts subjects out of a layer, guided by words, points and boxes in the layer's pixels (at most 16 of each).</summary>
public sealed record PublicCutOutRequest(
    string? Prompt,
    string? LayerId,
    IReadOnlyList<PublicCutOutPoint>? Points,
    IReadOnlyList<PublicCutOutBox>? Boxes,
    bool? ReturnMultipleMasks,
    int? MaxMasks,
    string? EstimateToken);
