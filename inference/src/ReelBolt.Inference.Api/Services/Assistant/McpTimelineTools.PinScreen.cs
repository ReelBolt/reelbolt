using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using ReelBolt.Inference.Api.Controllers.Dto;
using ReelBolt.Inference.Api.Services.Follow;
using ReelBolt.Inference.Api.Services.Storage;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Editing.Proposals;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;

namespace ReelBolt.Inference.Api.Services.Assistant;

/// <summary>
/// The PinScreen half of the MCP timeline host: a write names one tracked screen region of the clip under an anchor and
/// the content that fills it. Nothing geometric is written — the insert is stored as an <see cref="InsertIntent"/> and the
/// engine's render resolves it through the one screen-insert resolver, so a curved plate stays curved.
/// </summary>
public sealed partial class McpTimelineToolFactory
{
    /// <summary>When to use the tool and what it writes (published as the tool's description).</summary>
    public const string PinScreenDescription =
        "Pin a video or picture into one tracked screen of the clip under an anchor. Pass the region's engine track id from " +
        "this clip's video analysis (r{n}) and the content to fill it: a project file (f{n}) or a rendered step result. " +
        "The insert is stored as intent (which screen takes which content, and how) and the engine resolves its corners, " +
        "curved mesh, matte and reflections at render, so a curved screen stays curved. surface is auto, flat or mesh; " +
        "matte and reflections are inherit or none; fit is auto, contain, cover or stretch. Ids and words only, never a " +
        "time. Answers {ok, applied, dropped, revision}.";

    private static string PinScreenShape(
        [Description("The tracked screen region id from this clip's video analysis, like r1.")] string region,
        [Description("The clip the screen appears in (an item id).")] string anchor,
        [Description("The content to pin into the screen: a project file (f{n}) or a rendered step result.")] string content,
        [Description("auto, flat or mesh. Omit for auto.")] string? surface = null,
        [Description("inherit or none. Omit for inherit.")] string? matte = null,
        [Description("inherit or none. Omit for inherit.")] string? reflections = null,
        [Description("auto, contain, cover or stretch. Omit for the compile's own fit.")] string? fit = null,
        [Description("Overscan fraction 0..0.1. Omit for 0.02.")] double? overscan = null,
        [Description("The analysed source index the region belongs to. Omit to accept any.")] int? sourceIndex = null,
        [Description("Confidence floor 0..1. Omit for 0.5.")] double? minConfidence = null,
        [Description("Mesh cells 1..64. Omit for 24.")] int? maxMeshCells = null,
        [Description("Mesh tolerance in pixels 0.05..8. Omit for 0.6.")] double? meshTolerancePx = null,
        [Description("Curvature floor, 0 or more. Omit for 0.01.")] double? minCurvature = null,
        [Description("Why.")] string? reason = null) => string.Empty;

    private async Task<string> RunPinScreenAsync(
        McpTimelineSessions.Session session, EditTimeline document, EditProposalView view,
        AIFunctionArguments arguments, Guid projectId, CancellationToken ct)
    {
        string regionId = (ReadString(arguments, "region") ?? string.Empty).Trim();
        if (regionId.Length == 0)
            return Fail("id_required");
        string anchorAlias = (ReadString(arguments, "anchor") ?? string.Empty).Trim();
        if (anchorAlias.Length == 0)
            return Fail("id_required");
        if (!TryAnchor(anchorAlias, view, document, out Item anchor, out _))
            return Fail("unknown_id");
        if (anchor is not MediaClip clip)
            return TrackFailure("not_a_clip", $"PinScreen: {anchorAlias} is not a video clip.");

        if (PinMediaOf(clip.AssetRef) is not { } media)
            return TrackFailure("not_analysed_media", $"PinScreen: {anchorAlias} does not play a project file or a step result, so it has no screen analysis.");

        string contentToken = (ReadString(arguments, "content") ?? string.Empty).Trim();
        if (contentToken.Length == 0)
            return Fail("id_required");
        (InsertContentRef? content, string? contentCode, string? contentMessage) = ResolvePinContent(contentToken, view, document);
        if (content is null)
            return TrackFailure(contentCode!, contentMessage!);

        if (!TryPinIntentWords(arguments, out Dictionary<string, string> words, out string? badWord))
            return TrackFailure("invalid_argument", badWord!);

        if (storage is null)
            return TrackFailure("analysis_unavailable", "PinScreen: the screen analysis could not be read right now. Try again in a moment.");

        InsertRegionsRead read = await InsertRegionsReader.ReadAsync(db, storage, logger, projectId, media.ReaderRef, ct);
        if (!read.Found || read.Response is null)
            return TrackFailure("unknown_media", $"PinScreen: {anchorAlias}'s media is not in this project.");
        if (!read.Response.Analysed)
            return TrackFailure("no_analysis", read.Response.Reason ?? InsertRegionsReader.NotAnalysedReason);
        InsertRegionResponse? region = read.Response.Regions.FirstOrDefault(r => string.Equals(r.Id, regionId, StringComparison.Ordinal));
        if (region is null)
            return TrackFailure("unknown_region", $"PinScreen: that region is not in this clip's analysis. Regions look like r1.");

        double fps = document.Settings.Rate.Den > 0 ? document.Settings.Rate.Num / (double)document.Settings.Rate.Den : 30;
        (long RecordIn, long RecordOut, string? Code, string? Message) window = PinWindowOf(clip, region, fps);
        if (window.Code is not null)
            return TrackFailure(window.Code, window.Message!);

        words["mediaRef"] = media.IntentRef;
        words["contentFrom"] = content.Kind!;
        if (content.ProjectFileId is Guid projectFileId)
            words["contentProjectFileId"] = projectFileId.ToString("D");
        if (content.StepResultId is Guid stepResultId)
            words["contentStepResultId"] = stepResultId.ToString("D");
        words["recordIn"] = window.RecordIn.ToString(CultureInfo.InvariantCulture);
        words["recordOut"] = window.RecordOut.ToString(CultureInfo.InvariantCulture);

        return await StageTrackActionAsync(
            session.Host, TimelineActionKind.PinScreen, [regionId, anchorAlias], words, ReadString(arguments, "reason"));
    }

    private static (string IntentRef, string ReaderRef)? PinMediaOf(AssetRef asset) => asset.Kind switch
    {
        AssetRefKind.ProjectFile when asset.ProjectFileId is Guid fileId =>
            ($"{InsertContentRef.ProjectFileKind}:{fileId:D}", $"file:{fileId:D}"),
        AssetRefKind.StepResult when asset.StepResultId is Guid resultId =>
            ($"{InsertContentRef.StepResultKind}:{resultId:D}", $"step_result:{resultId:D}"),
        _ => null
    };

    private static (InsertContentRef? Ref, string? Code, string? Message) ResolvePinContent(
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

    private static bool TryPinIntentWords(
        AIFunctionArguments arguments, out Dictionary<string, string> words, out string? problem)
    {
        words = new Dictionary<string, string>(StringComparer.Ordinal);
        problem = null;

        string? surface = (ReadString(arguments, "surface") ?? string.Empty).Trim().ToLowerInvariant();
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
            string? word = (ReadString(arguments, key) ?? string.Empty).Trim().ToLowerInvariant();
            if (word.Length == 0)
                continue;
            if (!allowed.Contains(word))
                return Bad($"PinScreen: {sentence}, not '{word}'.", out words, out problem);
            words[key] = word;
        }

        if (ReadPinNumber(arguments, "overscan") is { } overscan)
        {
            if (overscan is < 0 or > 0.1)
                return Bad("PinScreen: overscan is between 0 and 0.1.", out words, out problem);
            words["overscan"] = overscan.ToString("R", CultureInfo.InvariantCulture);
        }

        if (ReadPinNumber(arguments, "sourceIndex") is { } sourceIndex)
        {
            if (sourceIndex < 0 || sourceIndex != Math.Floor(sourceIndex))
                return Bad("PinScreen: sourceIndex is a whole number, 0 or more.", out words, out problem);
            words["sourceIndex"] = ((int)sourceIndex).ToString(CultureInfo.InvariantCulture);
        }

        if (ReadPinNumber(arguments, "minConfidence") is { } minConfidence)
        {
            if (minConfidence is < 0 or > 1)
                return Bad("PinScreen: minConfidence is between 0 and 1.", out words, out problem);
            words["minConfidence"] = minConfidence.ToString("R", CultureInfo.InvariantCulture);
        }

        if (ReadPinNumber(arguments, "maxMeshCells") is { } maxMeshCells)
        {
            if (maxMeshCells < 1 || maxMeshCells > 64 || maxMeshCells != Math.Floor(maxMeshCells))
                return Bad("PinScreen: maxMeshCells is a whole number from 1 to 64.", out words, out problem);
            words["maxMeshCells"] = ((int)maxMeshCells).ToString(CultureInfo.InvariantCulture);
        }

        if (ReadPinNumber(arguments, "meshTolerancePx") is { } meshTolerance)
        {
            if (meshTolerance is < 0.05 or > 8)
                return Bad("PinScreen: meshTolerancePx is between 0.05 and 8.", out words, out problem);
            words["meshTolerancePx"] = meshTolerance.ToString("R", CultureInfo.InvariantCulture);
        }

        if (ReadPinNumber(arguments, "minCurvature") is { } minCurvature)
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

    private static double? ReadPinNumber(AIFunctionArguments arguments, string key)
    {
        if (!arguments.TryGetValue(key, out object? value) || value is null)
            return null;
        return value switch
        {
            JsonElement { ValueKind: JsonValueKind.Number } element when element.TryGetDouble(out double number) => number,
            JsonElement { ValueKind: JsonValueKind.String } element
                when double.TryParse(element.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) => parsed,
            double number => number,
            int number => number,
            string text when double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) => parsed,
            _ => null
        };
    }

    /// <summary>
    /// The record window a region occupies on the program, from the clip's source window exactly as the reads resolve it
    /// (<see cref="SourceWindowOf"/>: playback rate, reverse, hold). A reversed clip plays its window from the high edge
    /// down, so the region's source range maps mirrored. A hold clip repeats one source frame: the pin covers the clip's
    /// own record window, and the held frame must be one the region tracked.
    /// </summary>
    private static (long RecordIn, long RecordOut, string? Code, string? Message) PinWindowOf(
        MediaClip clip, InsertRegionResponse region, double fps)
    {
        if (SourceWindowOf(clip) is not { } source)
            return (0, 0, "not_a_clip", "PinScreen: this clip has no source window to pin a screen over.");

        string anchorName = clip.Name;
        double lowSec = source.In / fps;
        double highSec = source.Out / fps;
        const double Epsilon = 1e-6;

        if (source.Hold)
        {
            double heldSec = source.In / fps;
            if (heldSec < region.SourceInSec - Epsilon || heldSec > region.SourceOutSec + Epsilon)
                return (0, 0, "region_outside_clip",
                    $"PinScreen: the held frame of '{anchorName}' is outside {region.Id}'s tracked span, so there is no screen to pin.");
            return clip.RecordOut > clip.RecordIn
                ? (clip.RecordIn, clip.RecordOut, null, null)
                : (0, 0, "region_outside_clip", $"PinScreen: '{anchorName}' has no program window.");
        }

        if (region.SourceInSec < lowSec - Epsilon || region.SourceOutSec > highSec + Epsilon)
            return (0, 0, "region_outside_clip",
                $"PinScreen: {region.Id} is not fully inside the part of '{anchorName}' the cut shows, so it has no program window.");

        double rate = source.Rate > 0 ? source.Rate : 1.0;
        double clipInSec = clip.RecordIn / fps;
        double mappedIn = source.Reverse
            ? clipInSec + (highSec - region.SourceOutSec) / rate
            : clipInSec + (region.SourceInSec - lowSec) / rate;
        double mappedOut = source.Reverse
            ? clipInSec + (highSec - region.SourceInSec) / rate
            : clipInSec + (region.SourceOutSec - lowSec) / rate;

        long recordIn = (long)Math.Round(mappedIn * fps, MidpointRounding.AwayFromZero);
        long recordOut = (long)Math.Round(mappedOut * fps, MidpointRounding.AwayFromZero);
        return recordOut > recordIn
            ? (recordIn, recordOut, null, null)
            : (0, 0, "region_outside_clip", $"PinScreen: {region.Id} has no program window in '{anchorName}'.");
    }

    private static (EditProposalGroupResponse? Group, string? Why) CompilePinScreen(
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
