using System.Globalization;
using System.Text.Json.Nodes;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Editing.Proposals;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using static ReelBolt.Engine.Agentic.TimelineCompileKit;

namespace ReelBolt.Engine.Agentic;

/// <summary>The pure half of PinScreen: the media and content a pin resolves to, the intent words it accepts, and the compile of the staged action into a screen insert.</summary>
public static class TimelinePinScreen
{
    public static (string IntentRef, string ReaderRef)? PinMediaOf(AssetRef asset) => asset.Kind switch
    {
        AssetRefKind.ProjectFile when asset.ProjectFileId is Guid fileId =>
            ($"{InsertContentRef.ProjectFileKind}:{fileId:D}", $"file:{fileId:D}"),
        AssetRefKind.StepResult when asset.StepResultId is Guid resultId =>
            ($"{InsertContentRef.StepResultKind}:{resultId:D}", $"step_result:{resultId:D}"),
        _ => null
    };

    public static (InsertContentRef? Ref, string? Code, string? Message) ResolvePinContent(
        string token, EditProposalView view, EditTimeline document)
    {
        if (view.FileAliases.TryGetValue(token, out Guid fileId))
            return (new InsertContentRef(InsertContentRef.ProjectFileKind, ProjectFileId: fileId), null, null);

        if (view.ItemAliases.TryGetValue(token, out Guid itemId) && TryLocate(document, itemId, out Item item) && item is MediaClip assetClip)
        {
            return assetClip.AssetRef.Kind switch
            {
                AssetRefKind.ProjectFile when assetClip.AssetRef.ProjectFileId is Guid clipFile =>
                    (new InsertContentRef(InsertContentRef.ProjectFileKind, ProjectFileId: clipFile), null, null),
                AssetRefKind.StepResult when assetClip.AssetRef.StepResultId is Guid clipResult =>
                    (new InsertContentRef(InsertContentRef.StepResultKind, StepResultId: clipResult), null, null),
                _ => (null, "unknown_id", $"PinScreen: '{token}' does not name content that can fill a screen.")
            };
        }

        string[] parts = token.Split(':', 2);
        if (parts.Length == 2)
        {
            string kind = parts[0].Trim();
            string value = parts[1].Trim();
            if (string.Equals(kind, InsertContentRef.StepKind, StringComparison.OrdinalIgnoreCase))
                return (null, "step_content",
                    $"PinScreen: '{token}' names a run step. A timeline has no run step history, so it cannot use a Step content reference; pass a project file (f1) or a step result instead.");
            if (string.Equals(kind, InsertContentRef.ProjectFileKind, StringComparison.OrdinalIgnoreCase) && Guid.TryParse(value, out Guid projectFile))
                return (new InsertContentRef(InsertContentRef.ProjectFileKind, ProjectFileId: projectFile), null, null);
            if (string.Equals(kind, InsertContentRef.StepResultKind, StringComparison.OrdinalIgnoreCase) && Guid.TryParse(value, out Guid stepResult))
                return (new InsertContentRef(InsertContentRef.StepResultKind, StepResultId: stepResult), null, null);
        }

        if (Guid.TryParse(token, out Guid bare))
            return (new InsertContentRef(InsertContentRef.ProjectFileKind, ProjectFileId: bare), null, null);

        return (null, "unknown_id", $"PinScreen: '{token}' is not an offered content file.");
    }

    public static bool TryIntentWords(
        Func<string, string?> readText, Func<string, double?> readNumber, out Dictionary<string, string> words, out string? problem)
    {
        words = new Dictionary<string, string>(StringComparer.Ordinal);
        problem = null;

        string? surface = (readText("surface") ?? string.Empty).Trim().ToLowerInvariant();
        if (surface.Length > 0)
        {
            if (!EditTimelineValidator.InsertIntentSurfaceWords.Contains(surface))
                return Bad($"PinScreen: surface is 'auto', 'flat' or 'mesh', not '{surface}'.", out words, out problem);
            words["surface"] = surface;
        }

        foreach ((string key, IReadOnlySet<string> allowed, string sentence) in new (string, IReadOnlySet<string>, string)[]
                 {
                     ("matte", EditTimelineValidator.InsertIntentMatteWords, "matte is 'inherit' or 'none'"),
                     ("reflections", EditTimelineValidator.InsertIntentReflectionWords, "reflections is 'inherit' or 'none'"),
                     ("fit", EditTimelineValidator.InsertIntentFitWords, "fit is 'auto', 'contain', 'cover' or 'stretch'")
                 })
        {
            string? word = (readText(key) ?? string.Empty).Trim().ToLowerInvariant();
            if (word.Length == 0)
                continue;
            if (!allowed.Contains(word))
                return Bad($"PinScreen: {sentence}, not '{word}'.", out words, out problem);
            words[key] = word;
        }

        if (readNumber("overscan") is { } overscan)
        {
            if (overscan is < 0 or > 0.1)
                return Bad("PinScreen: overscan is between 0 and 0.1.", out words, out problem);
            words["overscan"] = overscan.ToString("R", CultureInfo.InvariantCulture);
        }

        if (readNumber("sourceIndex") is { } sourceIndex)
        {
            if (sourceIndex < 0 || sourceIndex != Math.Floor(sourceIndex))
                return Bad("PinScreen: sourceIndex is a whole number, 0 or more.", out words, out problem);
            words["sourceIndex"] = ((int)sourceIndex).ToString(CultureInfo.InvariantCulture);
        }

        if (readNumber("minConfidence") is { } minConfidence)
        {
            if (minConfidence is < 0 or > 1)
                return Bad("PinScreen: minConfidence is between 0 and 1.", out words, out problem);
            words["minConfidence"] = minConfidence.ToString("R", CultureInfo.InvariantCulture);
        }

        if (readNumber("maxMeshCells") is { } maxMeshCells)
        {
            if (maxMeshCells < 1 || maxMeshCells > 64 || maxMeshCells != Math.Floor(maxMeshCells))
                return Bad("PinScreen: maxMeshCells is a whole number from 1 to 64.", out words, out problem);
            words["maxMeshCells"] = ((int)maxMeshCells).ToString(CultureInfo.InvariantCulture);
        }

        if (readNumber("meshTolerancePx") is { } meshTolerance)
        {
            if (meshTolerance is < 0.05 or > 8)
                return Bad("PinScreen: meshTolerancePx is between 0.05 and 8.", out words, out problem);
            words["meshTolerancePx"] = meshTolerance.ToString("R", CultureInfo.InvariantCulture);
        }

        if (readNumber("minCurvature") is { } minCurvature)
        {
            if (minCurvature < 0)
                return Bad("PinScreen: minCurvature is 0 or more.", out words, out problem);
            words["minCurvature"] = minCurvature.ToString("R", CultureInfo.InvariantCulture);
        }

        return true;

        static bool Bad(string why, out Dictionary<string, string> badWords, out string? bad)
        {
            badWords = new Dictionary<string, string>(StringComparer.Ordinal);
            bad = why;
            return false;
        }
    }

    public static (EditProposalGroup? Group, string? Why) CompilePinScreen(
        TimelineAction action, EditTimeline document, EditProposalView view, double fps)
    {
        if (action.Ids.Count < 2)
            return (null, "PinScreen: no region was resolved for this insert");
        string regionId = action.Ids[0];
        string anchorAlias = action.Ids[1];
        if (!TryAnchor(anchorAlias, view, document, out Item anchor, out _))
            return (null, $"PinScreen: '{anchorAlias}' is not an offered item");
        if (anchor is not MediaClip clip)
            return (null, $"PinScreen: {anchorAlias} is not a video clip");

        string mediaRef = WordOf(action, "mediaRef") ?? string.Empty;
        if (mediaRef.Length == 0)
            return (null, "PinScreen: no analysed media was resolved for this region");
        if (!long.TryParse(WordOf(action, "recordIn"), NumberStyles.Integer, CultureInfo.InvariantCulture, out long recordIn)
            || !long.TryParse(WordOf(action, "recordOut"), NumberStyles.Integer, CultureInfo.InvariantCulture, out long recordOut)
            || recordOut <= recordIn)
            return (null, "PinScreen: the screen has no program window");

        (InsertContentRef? content, string? contentWhy) = PinContentOf(action);
        if (content is null)
            return (null, contentWhy);

        InsertIntent intent = PinIntentOf(action, mediaRef, regionId, content);
        InsertClip insert = new(Guid.NewGuid(), "Insert", recordIn, recordOut, InsertIntent: intent);
        List<JsonObject> ops = [TrackOp(document, TrackKind.Video, "Inserts", out Guid trackId), PlaceOp(trackId, insert)];
        return (StagedGroup($"Screen insert {regionId} over {anchorAlias}", ops, [anchor.Id, insert.Id], false, action.Reason), null);
    }

    private static (InsertContentRef? Ref, string? Why) PinContentOf(TimelineAction action)
    {
        string from = WordOf(action, "contentFrom") ?? string.Empty;
        if (string.Equals(from, InsertContentRef.StepKind, StringComparison.OrdinalIgnoreCase))
            return (null, "PinScreen: a timeline has no run step history, so it cannot carry a Step content reference");
        if (string.Equals(from, InsertContentRef.StepResultKind, StringComparison.OrdinalIgnoreCase))
            return (Guid.TryParse(WordOf(action, "contentStepResultId"), out Guid resultId)
                ? (new InsertContentRef(InsertContentRef.StepResultKind, StepResultId: resultId), null)
                : (null, "PinScreen: no step result was resolved for this insert"));
        if (Guid.TryParse(WordOf(action, "contentProjectFileId"), out Guid fileId))
            return (new InsertContentRef(InsertContentRef.ProjectFileKind, ProjectFileId: fileId), null);
        return (null, "PinScreen: no content was resolved for this insert");
    }

    private static InsertIntent PinIntentOf(TimelineAction action, string mediaRef, string regionId, InsertContentRef content) =>
        new(
            mediaRef,
            regionId,
            content,
            Surface: WordOf(action, "surface") ?? "auto",
            Matte: WordOf(action, "matte") ?? "inherit",
            Reflections: WordOf(action, "reflections") ?? "inherit",
            Fit: WordOf(action, "fit"),
            Overscan: PinWordNumber(action, "overscan") ?? 0.02,
            SourceIndex: PinWordNumber(action, "sourceIndex") is { } source ? (int)source : null,
            MinConfidence: PinWordNumber(action, "minConfidence") ?? 0.5,
            MaxMeshCells: PinWordNumber(action, "maxMeshCells") is { } cells ? (int)cells : 24,
            MeshTolerancePx: PinWordNumber(action, "meshTolerancePx") ?? 0.6,
            MinCurvature: PinWordNumber(action, "minCurvature") ?? 0.01);

    private static double? PinWordNumber(TimelineAction action, string key) =>
        double.TryParse(WordOf(action, key), NumberStyles.Float, CultureInfo.InvariantCulture, out double value)
            ? value
            : null;
}
