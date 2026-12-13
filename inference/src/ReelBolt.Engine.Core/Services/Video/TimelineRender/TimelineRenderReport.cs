using System.Text.Json.Nodes;
using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Services.Video.Quality;

namespace ReelBolt.WorkflowEngine.Services.Video.TimelineRender;

public static class TimelineRenderReport
{
    public static JsonObject Build(
        TimelineRenderStepConfig config, Guid timelineId, int revision, ResolvedRenderTarget target,
        TimelineRenderResult result, string? outputStorageKey, string? timelineStorageKey, string? artifactStorageKey, double fps)
    {
        JsonArray regions = [];
        foreach (RenderedRegion region in result.Regions)
        {
            regions.Add(new JsonObject
            {
                ["startFrame"] = region.StartFrame,
                ["endFrame"] = region.EndFrame,
                ["cached"] = region.FromCache,
                ["hash"] = region.RecipeHash,
                ["layers"] = region.LayerCount
            });
        }

        JsonArray skipped = [];
        foreach (SkippedItem item in result.Plan.SkippedItems)
            skipped.Add(new JsonObject { ["itemId"] = item.ItemId, ["type"] = item.Type, ["reason"] = item.Reason, ["message"] = item.Message });

        // Notes that are NOT about one item. A skipped item is reported once, in skippedItems (with
        // its plain message); copying it here showed every skipped sentence twice in Deliver (C-328-1).
        JsonArray warnings = [];
        // warnings[] stays an array of plain sentences (the Outputs surface reads strings); the stable codes sit beside it.
        JsonArray warningCodes = [];
        foreach (RenderWarning warning in result.Warnings ?? [])
        {
            warnings.Add(warning.Message);
            warningCodes.Add(warning.Code);
        }

        // R10.7: sources converted from HDR to SDR before grading (clip names and kind only).
        JsonArray hdrToneMapped = [];
        foreach (HdrToneMapped mapped in result.HdrToneMapped ?? [])
            hdrToneMapped.Add(new JsonObject { ["name"] = mapped.Name, ["kind"] = mapped.Kind });

        return new JsonObject
        {
            ["status"] = "completed",
            ["outputStorageKey"] = outputStorageKey,
            ["timelineStorageKey"] = timelineStorageKey,
            ["artifactStorageKey"] = artifactStorageKey,
            ["timelineId"] = timelineId,
            ["revision"] = revision,
            ["preset"] = config.Preset.ToString(),
            ["width"] = target.Width,
            ["height"] = target.Height,
            ["fps"] = fps,
            ["videoEnabled"] = target.VideoEnabled,
            ["rangeStartFrame"] = result.Plan.RangeStartFrame,
            ["rangeEndFrame"] = result.Plan.RangeEndFrame,
            ["durationFrames"] = result.Plan.DurationFrames,
            ["durationSec"] = result.Plan.DurationFrames / fps,
            ["regions"] = new JsonObject
            {
                ["total"] = result.Regions.Count,
                ["cached"] = result.CachedRegionCount,
                ["rendered"] = result.Regions.Count - result.CachedRegionCount,
                ["list"] = regions
            },
            ["loudness"] = result.MeasuredLoudness is { } m
                ? new JsonObject
                {
                    ["integratedLufs"] = m.InputIntegratedLufs,
                    ["truePeakDbtp"] = m.InputTruePeakDbtp,
                    ["loudnessRange"] = m.InputLoudnessRange,
                    ["normalised"] = result.LoudnessNormalised,
                    ["checks"] = LoudnessChecksNode(result.LoudnessChecks)
                }
                : null,
            ["skippedItems"] = skipped,
            ["warnings"] = warnings,
            ["warningCodes"] = warningCodes,
            ["hdrToneMapped"] = hdrToneMapped,
            ["invocationCount"] = result.Invocations.Count
        };
    }

    /// <summary>The additive <c>loudness.checks</c> array: one entry per finding, empty when clean.</summary>
    public static JsonArray LoudnessChecksNode(IReadOnlyList<QualityFinding>? findings)
    {
        JsonArray array = [];
        foreach (QualityFinding f in findings ?? [])
        {
            JsonObject o = new() { ["kind"] = f.Kind, ["severity"] = f.Severity };
            if (f.StartSec is { } a) o["startSec"] = a;
            if (f.EndSec is { } b) o["endSec"] = b;
            if (f.Measured is { } m) o["measured"] = m;
            if (f.Limit is { } l) o["limit"] = l;
            o["detail"] = f.Detail;
            array.Add(o);
        }

        return array;
    }
}
