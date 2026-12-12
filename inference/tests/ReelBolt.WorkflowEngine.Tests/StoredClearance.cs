using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows.RunTimeline;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>What a test that renders a stored editor timeline it built by hand uses: no clearance at all (the renderer treats null as uncensored).</summary>
internal static class StoredClearance
{
    public static CensorClearance? For(EditTimeline document) => null;
}
