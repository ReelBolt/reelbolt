using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using ReelBolt.Inference.Api.Controllers;
using ReelBolt.Inference.Api.Controllers.Dto;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Graphics;
using ReelBolt.Inference.Api.Services.Storage;
using ReelBolt.Shared.Data.Models;

namespace ReelBolt.Inference.Api.Services.Assistant;

/// <summary>
/// Applies one ordered batch of picture edits (canvas, text, layer edits, deletes, reorders) as ONE all-or-nothing change
/// against a required base revision, and returns a receipt with the inverse batch that undoes it.
/// </summary>
/// <remarks>
/// Every step runs through <see cref="IImageDocumentCommands"/>, the same controller actions the editor calls, so each
/// field is validated by the editor's own rules and there is no privileged path. The steps share one database
/// transaction: the first refused step rolls everything back and the picture is left exactly as it was. The caller has
/// already resolved the project through the access service; each controller action checks access again for itself.
/// The batch bumps the document revision once. A preview (<c>dryRun</c>) runs the same steps and always rolls back.
/// </remarks>
public sealed class PictureOpsApplier
{
    public const int MaxOps = 100;
    public const string RevisionConflictCode = "REVISION_CONFLICT";

    private const int MaxReportedResults = 50;
    private const int MaxListedLayerNames = 12;

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static readonly HashSet<string> Kinds = new(StringComparer.Ordinal)
    {
        "setCanvas", "addText", "editLayer", "deleteLayer", "reorder"
    };

    private readonly InferenceApiDbContext _db;
    private readonly IImageDocumentCommands _commands;
    private readonly IFileStorageService _storage;

    public PictureOpsApplier(InferenceApiDbContext db, IImageDocumentCommands commands, IFileStorageService storage)
    {
        _db = db;
        _commands = commands;
        _storage = storage;
    }

    public async Task<PictureOpsOutcome> ApplyAsync(
        Guid projectId, Guid documentId, int? baseRevision, IReadOnlyList<PictureOp>? ops, CancellationToken ct, bool dryRun = false)
    {
        if (baseRevision is not { } expected)
            return PictureOpsOutcome.Refused("baseRevision is required: read the picture and pass its revision.");
        if (ops is not { Count: > 0 })
            return PictureOpsOutcome.Refused("ops must hold at least one step.");
        if (ops.Count > MaxOps)
            return PictureOpsOutcome.Refused($"at most {MaxOps} steps in one call; split the batch.");
        for (int i = 0; i < ops.Count; i++)
        {
            if (ops[i] is null || !Kinds.Contains(ops[i].Op ?? string.Empty))
                return PictureOpsOutcome.Refused($"Step {i + 1}: op must be one of {string.Join(", ", Kinds.Order(StringComparer.Ordinal))}.");
        }

        IExecutionStrategy strategy = _db.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(() => RunInTransactionAsync(projectId, documentId, expected, ops, dryRun, ct));
    }

    private async Task<PictureOpsOutcome> RunInTransactionAsync(
        Guid projectId, Guid documentId, int baseRevision, IReadOnlyList<PictureOp> ops, bool dryRun, CancellationToken ct)
    {
        _db.ChangeTracker.Clear();
        await using IDbContextTransaction? transaction = _db.Database.IsRelational() && _db.Database.CurrentTransaction is null
            ? await _db.Database.BeginTransactionAsync(ct)
            : null;
        if (dryRun && transaction is null)
            return PictureOpsOutcome.Refused("a preview needs a transactional database; nothing was changed.");
        try
        {
            PictureOpsOutcome outcome = await RunStepsAsync(projectId, documentId, baseRevision, ops, ct);
            if (!outcome.Ok || dryRun)
            {
                await RollBackAsync(transaction);
                return outcome;
            }

            if (transaction is not null)
                await transaction.CommitAsync(ct);
            return outcome;
        }
        catch
        {
            await RollBackAsync(transaction);
            throw;
        }
    }

    private async Task RollBackAsync(IDbContextTransaction? transaction)
    {
        if (transaction is not null)
            await transaction.RollbackAsync(CancellationToken.None);
        _db.ChangeTracker.Clear();
    }

    private async Task<PictureOpsOutcome> RunStepsAsync(
        Guid projectId, Guid documentId, int baseRevision, IReadOnlyList<PictureOp> ops, CancellationToken ct)
    {
        EditImageDocument? document = await EditImageDocumentSupport.LoadDocumentAsync(_db, projectId, documentId, ct);
        if (document is null)
            return PictureOpsOutcome.Refused("picture not found");
        if (document.Revision != baseRevision)
        {
            return PictureOpsOutcome.Refused(
                $"This picture is at revision {document.Revision}, not {baseRevision}. Read it again and rebuild the batch.",
                RevisionConflictCode,
                document.Revision);
        }

        List<PictureOpResult> results = [];
        List<List<PictureOp>> inverses = [];
        List<string> irreversible = [];
        for (int i = 0; i < ops.Count; i++)
        {
            document = await EditImageDocumentSupport.LoadDocumentAsync(_db, projectId, documentId, ct)
                ?? throw new InvalidOperationException("picture vanished during the batch");
            StepOutcome step = await RunStepAsync(projectId, document, ops[i], ct);
            if (step.Problem is not null)
            {
                return PictureOpsOutcome.Refused(
                    $"Step {i + 1} ({ops[i].Op}): {step.Problem} Nothing was changed.", step.Code);
            }

            results.Add(new PictureOpResult(i + 1, ops[i].Op, step.LayerName, step.Summary!));
            inverses.Add(step.Inverse);
            if (step.IrreversibleLayer is { } lost)
                irreversible.Add(lost);
        }

        document = await EditImageDocumentSupport.LoadDocumentAsync(_db, projectId, documentId, ct)
            ?? throw new InvalidOperationException("picture vanished during the batch");
        document.Revision = baseRevision + 1;
        document.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);

        IReadOnlyList<PictureOp> inverse = [.. Enumerable.Reverse(inverses).SelectMany(group => group)];
        return new PictureOpsOutcome(
            null, null, document.Revision, baseRevision, ops.Count, [.. results.Take(MaxReportedResults)], inverse, irreversible);
    }

    private sealed record StepOutcome(
        string? Problem, string? Summary, string? LayerName, List<PictureOp> Inverse, string? IrreversibleLayer = null, string? Code = null)
    {
        public static StepOutcome Fail(string problem, string? code = null) => new(problem, null, null, [], null, code);

        public static StepOutcome Done(string summary, string? layer, params PictureOp[] inverse) => new(null, summary, layer, [.. inverse]);
    }

    private async Task<StepOutcome> RunStepAsync(Guid projectId, EditImageDocument document, PictureOp op, CancellationToken ct) =>
        op.Op switch
        {
            "setCanvas" => await SetCanvasAsync(projectId, document, op, ct),
            "addText" => await AddTextAsync(projectId, document, op, ct),
            "editLayer" => await EditLayerAsync(projectId, document, op, ct),
            "deleteLayer" => await DeleteLayerAsync(projectId, document, op, ct),
            _ => await ReorderAsync(projectId, document, op, ct)
        };

    private static List<EditImageLayer> Ordered(EditImageDocument document) =>
        [.. document.Layers.Where(l => l.DeletedAt is null).OrderBy(l => l.ZOrder).ThenBy(l => l.Id)];

    private static (EditImageLayer? Layer, string? Problem) Find(IReadOnlyList<EditImageLayer> layers, string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return (null, "layer is required: name the layer as DescribePictureDocument shows it.");

        string wanted = name.Trim();
        List<EditImageLayer> exact = [.. layers.Where(l => string.Equals(l.Label.Trim(), wanted, StringComparison.Ordinal))];
        if (exact.Count == 1)
            return (exact[0], null);
        List<EditImageLayer> matches = exact.Count > 1
            ? exact
            : [.. layers.Where(l => string.Equals(l.Label.Trim(), wanted, StringComparison.OrdinalIgnoreCase))];
        if (matches.Count == 1)
            return (matches[0], null);
        if (matches.Count > 1)
            return (null, $"{matches.Count} layers are named \"{wanted}\"; rename one of them first so the name is unique.");

        string known = string.Join(", ", layers.Take(MaxListedLayerNames).Select(l => $"\"{l.Label}\""));
        return (null, $"no layer is named \"{wanted}\" (layers: {known}{(layers.Count > MaxListedLayerNames ? ", ..." : string.Empty)}).");
    }

    private static int PositionOf(IReadOnlyList<EditImageLayer> ordered, EditImageLayer layer) => ordered.ToList().IndexOf(layer) + 1;

    private async Task<StepOutcome> SetCanvasAsync(Guid projectId, EditImageDocument document, PictureOp op, CancellationToken ct)
    {
        if ((op.Width is null) != (op.Height is null))
            return StepOutcome.Fail("width and height must be given together.");
        if (op.Width is null && op.BackgroundColor is null && op.Name is null)
            return StepOutcome.Fail("give a width and height, a backgroundColor or a name.");

        int? width = null, height = null;
        if (op.Width is { } w && op.Height is { } h)
        {
            if (w != Math.Floor(w) || h != Math.Floor(h) || Math.Abs(w) > int.MaxValue || Math.Abs(h) > int.MaxValue)
                return StepOutcome.Fail("width and height must be whole pixels.");
            (width, height) = ((int)w, (int)h);
        }

        PictureOp inverse = new(
            "setCanvas",
            Width: width is null ? null : document.CanvasWidth ?? 0,
            Height: height is null ? null : document.CanvasHeight ?? 0,
            BackgroundColor: op.BackgroundColor is null ? null : document.BackgroundColor ?? string.Empty,
            Name: op.Name is null ? null : document.Name ?? string.Empty);

        ImageCommandOutcome outcome = await _commands.UpdateDocumentAsync(
            projectId, document.Id, new UpdateEditImageDocumentRequest(op.Name, width, height, op.BackgroundColor), ct);
        if (!outcome.Ok)
            return Refused(outcome);

        List<string> parts = [];
        if (width is not null) parts.Add($"canvas {width}x{height}");
        if (op.BackgroundColor is not null) parts.Add(op.BackgroundColor.Length == 0 ? "background cleared" : $"background {op.BackgroundColor}");
        if (op.Name is not null) parts.Add("renamed the picture");
        return StepOutcome.Done(string.Join(", ", parts), null, inverse);
    }

    private async Task<StepOutcome> AddTextAsync(Guid projectId, EditImageDocument document, PictureOp op, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(op.Text))
            return StepOutcome.Fail("text is required.");

        List<EditImageLayer> layers = Ordered(document);
        string name = (op.Layer ?? ShortName(op.Text)).Trim();
        if (name.Length is 0 or > 300)
            return StepOutcome.Fail("a layer name must be 1 to 300 characters.");
        if (layers.Any(l => string.Equals(l.Label.Trim(), name, StringComparison.OrdinalIgnoreCase)))
            return StepOutcome.Fail($"a layer named \"{name}\" already exists; give the new text layer another name.");

        EditorDefaultsResponse? brand = await EditImageDocumentSupport.LoadEditorDefaultsAsync(_db, projectId, ct);
        TextContentDto defaults = new();
        TextContentDto content = defaults with
        {
            Text = op.Text,
            FontFamily = string.IsNullOrWhiteSpace(op.FontFamily) ? brand?.FontFamily ?? defaults.FontFamily : op.FontFamily.Trim(),
            FontSize = op.FontSize ?? defaults.FontSize,
            FontWeight = op.FontWeight ?? defaults.FontWeight,
            Color = string.IsNullOrWhiteSpace(op.Color) ? brand?.Color ?? defaults.Color : op.Color.Trim(),
            Align = string.IsNullOrWhiteSpace(op.Align) ? defaults.Align : op.Align.Trim(),
            LineHeight = op.LineHeight ?? defaults.LineHeight,
            LetterSpacing = op.LetterSpacing ?? defaults.LetterSpacing,
            Uppercase = op.Uppercase ?? defaults.Uppercase,
            MaxWidth = op.MaxWidth,
            Shadow = op.Shadow is { } shadow ? new TextShadowDto(shadow.Color, shadow.Blur, shadow.OffsetX, shadow.OffsetY) : null,
            Stroke = op.StrokeWidth is > 0
                ? new TextStrokeDto(
                    string.IsNullOrWhiteSpace(op.StrokeColor) ? brand?.StrokeColor ?? EditImageDocumentSupport.LegacyStrokeColor : op.StrokeColor.Trim(),
                    op.StrokeWidth.Value)
                : null
        };

        (int canvasWidth, int canvasHeight) = await PictureSizes.CanvasAsync(_storage, projectId, document, null, null, ct);
        EditImageLayerTransformDto transform = new(
            op.X ?? Math.Round(canvasWidth * 0.06),
            op.Y ?? Math.Round(canvasHeight * 0.38),
            op.Scale ?? 1,
            op.Rotation ?? 0,
            op.FlipX ?? false,
            op.FlipY ?? false);

        ImageCommandOutcome created = await _commands.CreateTextLayerAsync(
            projectId, document.Id, new CreateTextLayerRequest(content, transform, op.Role ?? EditImageLayerRoles.Overlay, name), ct);
        if (!created.Ok)
            return Refused(created);

        EditImageLayerDto? layer = created.Read<EditImageLayerDto>();
        if (layer is null)
            return StepOutcome.Fail("the editor did not return the new layer.");

        if (op.Position is { } position)
        {
            if (position < 1)
                return StepOutcome.Fail("position must be 1 (the back) or more.");
            ImageCommandOutcome moved = await _commands.UpdateLayerAsync(
                projectId, document.Id, layer.Id, new UpdateEditImageLayerRequest(ZOrder: position), ct);
            if (!moved.Ok)
                return Refused(moved);
        }

        return StepOutcome.Done($"added the text \"{ShortName(op.Text)}\"", layer.Label, new PictureOp("deleteLayer", Layer: layer.Label));
    }

    private async Task<StepOutcome> EditLayerAsync(Guid projectId, EditImageDocument document, PictureOp op, CancellationToken ct)
    {
        List<EditImageLayer> layers = Ordered(document);
        (EditImageLayer? layer, string? problem) = Find(layers, op.Layer);
        if (layer is null)
            return StepOutcome.Fail(problem!);

        (UpdateEditImageLayerRequest? request, PictureOp? inverse, List<string>? touched, string? buildProblem) = BuildEdit(layers, layer, op);
        if (request is null)
            return StepOutcome.Fail(buildProblem!);

        string before = layer.Label;
        ImageCommandOutcome outcome = await _commands.UpdateLayerAsync(projectId, document.Id, layer.Id, request, ct);
        if (!outcome.Ok)
            return Refused(outcome);

        string after = request.Label ?? before;
        return StepOutcome.Done($"changed {string.Join(", ", touched!)}", after, inverse!);
    }

    private static (UpdateEditImageLayerRequest? Request, PictureOp? Inverse, List<string>? Touched, string? Problem) BuildEdit(
        IReadOnlyList<EditImageLayer> layers, EditImageLayer layer, PictureOp op)
    {
        EditImageLayerTransformDto current = EditImageDocumentSupport.ReadTransform(layer.TransformJson);
        if (op.Scale is not null && op.Width is not null)
            return (null, null, null, "give scale or width, not both.");

        double? scale = op.Scale;
        if (op.Width is { } wanted)
        {
            if (layer.Kind == EditImageLayerKind.Text || layer.Width is not { } natural || natural <= 0)
                return (null, null, null, $"\"{layer.Label}\" has no known pixel width; resize it with scale instead.");
            scale = wanted / natural;
        }

        List<string> touched = [];
        bool touchesTransform = op.X is not null || op.Y is not null || scale is not null || op.Rotation is not null
                                || op.FlipX is not null || op.FlipY is not null;
        EditImageLayerTransformDto? transform = touchesTransform
            ? current with
            {
                X = op.X ?? current.X,
                Y = op.Y ?? current.Y,
                Scale = scale ?? current.Scale,
                Rotation = op.Rotation ?? current.Rotation,
                FlipX = op.FlipX ?? current.FlipX,
                FlipY = op.FlipY ?? current.FlipY
            }
            : null;
        if (touchesTransform) touched.Add("placement");

        bool touchesText = op.Text is not null || op.FontFamily is not null || op.FontSize is not null || op.FontWeight is not null
                           || op.Color is not null || op.Align is not null || op.StrokeColor is not null || op.StrokeWidth is not null
                           || op.LineHeight is not null || op.LetterSpacing is not null || op.Uppercase is not null;
        TextContentDto? existingText = null;
        TextContentDto? newText = null;
        if (touchesText)
        {
            if (layer.Kind != EditImageLayerKind.Text)
                return (null, null, null, $"\"{layer.Label}\" is not a text layer, so its words and font cannot be changed.");
            existingText = (layer.ContentJson is { } json ? TryReadText(json) : null) ?? new TextContentDto();
            TextStrokeDto? stroke = existingText.Stroke;
            if (op.StrokeWidth is { } strokeWidth)
                stroke = strokeWidth <= 0 ? null : new TextStrokeDto(op.StrokeColor ?? stroke?.Color ?? "#000000", strokeWidth);
            else if (op.StrokeColor is { } strokeColor && stroke is not null)
                stroke = stroke with { Color = strokeColor };
            newText = existingText with
            {
                Text = op.Text ?? existingText.Text,
                FontFamily = op.FontFamily ?? existingText.FontFamily,
                FontSize = op.FontSize ?? existingText.FontSize,
                FontWeight = op.FontWeight ?? existingText.FontWeight,
                Color = op.Color ?? existingText.Color,
                Align = op.Align ?? existingText.Align,
                LineHeight = op.LineHeight ?? existingText.LineHeight,
                LetterSpacing = op.LetterSpacing ?? existingText.LetterSpacing,
                Uppercase = op.Uppercase ?? existingText.Uppercase,
                Stroke = stroke
            };
            touched.Add("text");
        }

        if (op.Position is { } position && position < 1)
            return (null, null, null, "position must be 1 (the back) or more.");

        if (op.Rename?.Trim() is { Length: > 0 } wantedName
            && layers.Any(l => l.Id != layer.Id && string.Equals(l.Label.Trim(), wantedName, StringComparison.OrdinalIgnoreCase)))
            return (null, null, null, $"a layer named \"{wantedName}\" already exists; give \"{layer.Label}\" another name.");

        EditImageLayerCropDto? crop = op.Crop is { } c ? new EditImageLayerCropDto(c.X, c.Y, c.W, c.H) : null;
        UpdateEditImageLayerRequest request = new(
            Role: op.Role,
            ZOrder: op.Position,
            Opacity: op.Opacity,
            Transform: transform,
            Visible: op.Visible,
            Locked: op.Locked,
            BlendMode: op.BlendMode,
            Label: op.Rename,
            Content: newText,
            Crop: crop);
        if (request == new UpdateEditImageLayerRequest())
            return (null, null, null, $"no change was given for \"{layer.Label}\".");

        if (op.Role is not null) touched.Add("role");
        if (op.Position is not null) touched.Add("position");
        if (op.Opacity is not null) touched.Add("opacity");
        if (op.Visible is not null) touched.Add("visibility");
        if (op.Locked is not null) touched.Add("lock");
        if (op.BlendMode is not null) touched.Add("blend mode");
        if (op.Rename is not null) touched.Add("name");
        if (op.Crop is not null) touched.Add("crop");

        PictureOp inverse = new(
            "editLayer",
            Layer: op.Rename?.Trim() ?? layer.Label,
            Rename: op.Rename is null ? null : layer.Label,
            Text: op.Text is null ? null : existingText!.Text,
            FontFamily: op.FontFamily is null ? null : existingText!.FontFamily,
            FontSize: op.FontSize is null ? null : existingText!.FontSize,
            FontWeight: op.FontWeight is null ? null : existingText!.FontWeight,
            Color: op.Color is null ? null : existingText!.Color,
            Align: op.Align is null ? null : existingText!.Align,
            LineHeight: op.LineHeight is null ? null : existingText!.LineHeight,
            LetterSpacing: op.LetterSpacing is null ? null : existingText!.LetterSpacing,
            Uppercase: op.Uppercase is null ? null : existingText!.Uppercase,
            StrokeColor: op.StrokeColor is null && op.StrokeWidth is null ? null : existingText!.Stroke?.Color,
            StrokeWidth: op.StrokeColor is null && op.StrokeWidth is null ? null : existingText!.Stroke?.Width ?? 0,
            X: touchesTransform ? current.X : null,
            Y: touchesTransform ? current.Y : null,
            Scale: touchesTransform ? current.Scale : null,
            Rotation: touchesTransform ? current.Rotation : null,
            FlipX: touchesTransform ? current.FlipX : null,
            FlipY: touchesTransform ? current.FlipY : null,
            Visible: op.Visible is null ? null : layer.Visible,
            Locked: op.Locked is null ? null : layer.Locked,
            Opacity: op.Opacity is null ? null : layer.Opacity,
            BlendMode: op.BlendMode is null ? null : layer.BlendMode,
            Role: op.Role is null ? null : layer.Role,
            Position: op.Position is null ? null : PositionOf(layers, layer),
            Crop: op.Crop is null ? null : PreviousCrop(layer));
        return (request, inverse, touched, null);
    }

    private async Task<StepOutcome> DeleteLayerAsync(Guid projectId, EditImageDocument document, PictureOp op, CancellationToken ct)
    {
        List<EditImageLayer> layers = Ordered(document);
        (EditImageLayer? layer, string? problem) = Find(layers, op.Layer);
        if (layer is null)
            return StepOutcome.Fail(problem!);

        List<PictureOp> inverse = RecreateText(layer, PositionOf(layers, layer));
        ImageCommandOutcome outcome = await _commands.DeleteLayerAsync(projectId, document.Id, layer.Id, ct);
        if (!outcome.Ok)
            return Refused(outcome);

        return new StepOutcome(null, $"deleted \"{layer.Label}\"", layer.Label, inverse, inverse.Count == 0 ? layer.Label : null);
    }

    private static List<PictureOp> RecreateText(EditImageLayer layer, int position)
    {
        if (layer.Kind != EditImageLayerKind.Text || layer.ContentJson is not { } json || TryReadText(json) is not { } text)
            return [];

        EditImageLayerTransformDto t = EditImageDocumentSupport.ReadTransform(layer.TransformJson);
        List<PictureOp> steps =
        [
            new PictureOp(
                "addText", Layer: layer.Label, Text: text.Text, FontFamily: text.FontFamily, FontSize: text.FontSize,
                FontWeight: text.FontWeight, Color: text.Color, Align: text.Align,
                LineHeight: text.LineHeight, LetterSpacing: text.LetterSpacing, Uppercase: text.Uppercase, MaxWidth: text.MaxWidth,
                Shadow: text.Shadow is { } shadow ? new PictureOpShadow(shadow.Color, shadow.Blur, shadow.OffsetX, shadow.OffsetY) : null,
                StrokeColor: text.Stroke?.Color, StrokeWidth: text.Stroke?.Width,
                X: t.X, Y: t.Y, Scale: t.Scale, Rotation: t.Rotation, FlipX: t.FlipX, FlipY: t.FlipY,
                Role: layer.Role, Position: position)
        ];
        bool restoresState = !layer.Visible || layer.Locked || layer.Opacity < 1
                             || !string.Equals(layer.BlendMode, EditImageBlendModes.Normal, StringComparison.Ordinal);
        if (restoresState)
        {
            steps.Add(new PictureOp(
                "editLayer", Layer: layer.Label, Visible: layer.Visible, Locked: layer.Locked, Opacity: layer.Opacity, BlendMode: layer.BlendMode));
        }

        return steps;
    }

    private async Task<StepOutcome> ReorderAsync(Guid projectId, EditImageDocument document, PictureOp op, CancellationToken ct)
    {
        List<EditImageLayer> layers = Ordered(document);
        (EditImageLayer? layer, string? problem) = Find(layers, op.Layer);
        if (layer is null)
            return StepOutcome.Fail(problem!);
        if (op.Position is not { } position || position < 1)
            return StepOutcome.Fail("position is required: 1 is the very back.");

        int before = PositionOf(layers, layer);
        ImageCommandOutcome outcome = await _commands.UpdateLayerAsync(
            projectId, document.Id, layer.Id, new UpdateEditImageLayerRequest(ZOrder: position), ct);
        if (!outcome.Ok)
            return Refused(outcome);

        return StepOutcome.Done(
            $"moved \"{layer.Label}\" to position {Math.Min(position, layers.Count)}", layer.Label,
            new PictureOp("reorder", Layer: layer.Label, Position: before));
    }

    private static PictureOpCrop PreviousCrop(EditImageLayer layer)
    {
        if (layer.CropJson is { } json)
        {
            try
            {
                EditImageLayerCropDto? crop = JsonSerializer.Deserialize<EditImageLayerCropDto>(json, Web);
                if (crop is not null)
                    return new PictureOpCrop(crop.X, crop.Y, crop.W, crop.H);
            }
            catch (JsonException)
            {
                return new PictureOpCrop(0, 0, 1, 1);
            }
        }

        return new PictureOpCrop(0, 0, 1, 1);
    }

    private static TextContentDto? TryReadText(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<TextContentDto>(json, Web);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static StepOutcome Refused(ImageCommandOutcome outcome) =>
        StepOutcome.Fail(
            (outcome.StatusCode == 404 ? "the picture or layer was not found" : outcome.Message ?? $"the editor refused the change (status {outcome.StatusCode})").TrimEnd('.') + ".",
            outcome.Code);

    private static string ShortName(string text)
    {
        string single = text.Replace('\n', ' ').Replace('\r', ' ').Trim();
        return single.Length > 40 ? single[..40] : single;
    }
}
