using System.Text.RegularExpressions;
using AwesomeAssertions;
using ReelBolt.WorkflowEngine.Services.Video.TimelineRender;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>The renderer version is <c>timeline-render-region-v&lt;n&gt;</c>; a slice pins only that n is at least the number it introduced, so a later slice's bump does not break an earlier slice's test.</summary>
internal static class RendererVersionPin
{
    public static void AssertAtLeast(int minimum)
    {
        Match m = Regex.Match(RegionRecipeHasher.RendererVersion, @"^timeline-render-region-v(\d+)$");
        m.Success.Should().BeTrue("the version has the shape timeline-render-region-v<n>");
        int.Parse(m.Groups[1].Value).Should().BeGreaterThanOrEqualTo(minimum, "bump the version when the region argv changes for the same inputs");
    }
}
