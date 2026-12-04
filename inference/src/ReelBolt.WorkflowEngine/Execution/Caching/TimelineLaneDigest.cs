using System.Security.Cryptography;
using System.Text;
using ReelBolt.Shared.Workflows.RunTimeline;

namespace ReelBolt.WorkflowEngine.Execution.Caching;

/// <summary>
/// The cache-key part of a timeline step (docs/design/shared-project-engine.md "Key"): a digest of the lanes the
/// step READS at its base revision, the analysis digest and the compiler revision. A grade step hits when only
/// captions changed; nothing clip-anchored hits after the cut changed (every clip-anchored lane reads <c>cut</c>).
/// </summary>
public static class TimelineLaneDigest
{
    /// <summary>
    /// <paramref name="laneContent"/> is each lane's canonical content at the base revision; a lane with no entry
    /// counts as empty. Only the lanes in <paramref name="reads"/> are hashed, in lane-name order, length-prefixed.
    /// </summary>
    public static string Compute(
        IReadOnlySet<TimelineLane> reads,
        IReadOnlyDictionary<TimelineLane, string> laneContent,
        string? analysisDigest,
        int compilerRevision)
    {
        StringBuilder sb = new();
        foreach (TimelineLane lane in reads.OrderBy(l => l.ToString(), StringComparer.Ordinal))
        {
            string content = laneContent.GetValueOrDefault(lane) ?? string.Empty;
            string name = lane.ToString();
            sb.Append(name.Length).Append(':').Append(name).Append('=').Append(content.Length).Append(':').Append(content).Append('\n');
        }

        string analysis = analysisDigest ?? "\0null";
        sb.Append("analysis=").Append(analysis.Length).Append(':').Append(analysis).Append('\n');
        sb.Append("compiler=").Append(compilerRevision).Append('\n');
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()))).ToLowerInvariant();
    }
}
