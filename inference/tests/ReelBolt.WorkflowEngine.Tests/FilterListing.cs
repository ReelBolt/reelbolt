using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Video;

namespace ReelBolt.WorkflowEngine.Tests;

internal static class FilterListing
{
    internal const string Full = "drawtext subtitles ass perspective alphamerge xfade acrossfade colorbalance colorlevels hue eq";

    internal const string WithoutLibass = "drawtext perspective alphamerge xfade acrossfade colorbalance colorlevels hue eq";

    internal static void ResetAvailabilityCaches()
    {
        RunTimelinePlanner.ResetDrawtextAvailabilityCacheForTests();
        RunTimelinePlanner.ResetAmixNormalizeCacheForTests();
        RunTimelinePlanner.ResetColorGradeFiltersCacheForTests();
        RunTimelinePlanner.ResetXfadeAvailabilityCacheForTests();
        ScreenInsertResolver.ResetPerspectiveAvailabilityCacheForTests();
    }
}
