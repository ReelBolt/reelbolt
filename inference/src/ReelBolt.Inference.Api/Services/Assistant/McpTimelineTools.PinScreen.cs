using ReelBolt.Engine.Agentic;
using static ReelBolt.Engine.Agentic.TimelineAnswers;
using static ReelBolt.Engine.Agentic.TimelineJson;
using static ReelBolt.Engine.Agentic.TimelineCompileKit;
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
    public const string PinScreenDescription = TimelineToolShapes.PinScreenDescription;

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

        if (TimelinePinScreen.PinMediaOf(clip.AssetRef) is not { } media)
            return TrackFailure("not_analysed_media", $"PinScreen: {anchorAlias} does not play a project file or a step result, so it has no screen analysis.");

        string contentToken = (ReadString(arguments, "content") ?? string.Empty).Trim();
        if (contentToken.Length == 0)
            return Fail("id_required");
        (InsertContentRef? content, string? contentCode, string? contentMessage) = TimelinePinScreen.ResolvePinContent(contentToken, view, document);
        if (content is null)
            return TrackFailure(contentCode!, contentMessage!);

        if (!TimelinePinScreen.TryIntentWords(key => ReadString(arguments, key), key => ReadPinNumber(arguments, key), out Dictionary<string, string> words, out string? badWord))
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
}
