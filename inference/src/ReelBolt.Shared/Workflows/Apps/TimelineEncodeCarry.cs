using System.IO;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;

namespace ReelBolt.Shared.Workflows.Apps;

/// <summary>
/// Carries a compile's encoder and delivery settings onto the run-timeline render that replaces it (N18): the render's Encode contract already holds
/// RateControl, VideoBitrateKbps, Crf, the codec and the speed, and its OutputFileName/RegisterProjectFile are its delivery seam. A value the contract
/// cannot express is returned as refused and the start check names it, so nothing is ignored in silence.
/// </summary>
public static class TimelineEncodeCarry
{
    /// <summary>The compile's encoder members the render's Encode contract carries.</summary>
    public static readonly IReadOnlyList<string> MappedMembers =
        ["RateControl", "VideoBitrateKbps", "Crf", "VideoCodec", "Preset", "AudioCodec", "EncodeStage", "OutputFileName", "RegisterProjectFile"];

    /// <summary>The compile's OutputFileName default: the author named nothing.</summary>
    public const string DefaultOutputFileName = "edited.mp4";

    public static bool IsDefaultOutputFileName(string? configured) =>
        string.IsNullOrWhiteSpace(configured) || string.Equals(configured.Trim(), DefaultOutputFileName, StringComparison.OrdinalIgnoreCase);

    /// <summary>The set members whose value this contract cannot express or carry, in inventory name order.</summary>
    public static IReadOnlyList<string> RefusedMembers(VideoCompileStepConfig compile)
    {
        HashSet<string> set = [.. VideoCompileParityInventory.MembersSet(compile)];
        List<string> refused = [];
        if (set.Contains("VideoCodec") && CodecWord(compile.VideoCodec) is null) refused.Add("VideoCodec");
        if (set.Contains("AudioCodec") && AudioCodecWord(compile.AudioCodec) is null) refused.Add("AudioCodec");
        return refused;
    }

    /// <summary>
    /// The render config with the compile's set, mappable members laid into it; the render's own values stand for members the compile leaves at their
    /// defaults. <paramref name="runFileName"/> is the name a default-named film takes on this run (null when no run is known yet).
    /// <paramref name="stage"/> is the stage the render is to take when the run's compiles commit to one (null when none names it: the render's own
    /// Final stage stands, exactly as an absent setting does).
    /// </summary>
    public static JsonObject Carry(VideoCompileStepConfig compile, JsonObject renderConfig, string? runFileName, TimelineRenderEncodeStage? stage = null)
    {
        HashSet<string> set = [.. VideoCompileParityInventory.MembersSet(compile)];
        JsonObject encode = renderConfig["encode"] as JsonObject ?? new JsonObject();
        if (set.Contains("RateControl") && compile.RateControl is { } rate) encode["rateControl"] = rate.ToString();
        if (set.Contains("VideoBitrateKbps") && compile.VideoBitrateKbps is { } kbps) encode["videoBitrateKbps"] = kbps;
        encode["crf"] = Math.Clamp(compile.Crf, 0, 51);
        if (CodecWord(compile.VideoCodec) is { } codec) encode["codec"] = codec;
        if (SpeedWord(compile.Preset) is { } speed) encode["speed"] = speed;
        if (set.Contains("AudioCodec") && AudioCodecWord(compile.AudioCodec) is { } audioCodec) encode["audioCodec"] = audioCodec;
        if (stage is { } value) encode["stage"] = value.ToString();
        if (encode.Count > 0) renderConfig["encode"] = encode;
        if (!IsDefaultOutputFileName(compile.OutputFileName))
            renderConfig["outputFileName"] = SafeFileName(compile.OutputFileName);
        else if (runFileName is not null)
            renderConfig["outputFileName"] = runFileName;
        renderConfig["registerProjectFile"] = compile.RegisterProjectFile;
        return renderConfig;
    }

    internal static string? CodecWord(string? codec) => codec?.Trim().ToLowerInvariant() switch
    {
        "libx264" or "h264" => "H264",
        "libx265" or "h265" or "hevc" => "H265",
        _ => null
    };

    internal static string? SpeedWord(string? preset) => preset?.Trim().ToLowerInvariant() switch
    {
        "ultrafast" or "superfast" or "veryfast" or "faster" or "fast" => "Fast",
        "medium" => "Medium",
        "slow" or "slower" or "veryslow" => "Slow",
        _ => null
    };

    /// <summary>The compile's audio codec word as the render's contract names it; null for a word the compile's own allowlist does not hold.</summary>
    internal static string? AudioCodecWord(string? codec) => codec?.Trim().ToLowerInvariant() switch
    {
        "aac" => "Aac",
        "libmp3lame" => "Mp3",
        "copy" => "Copy",
        _ => null
    };

    /// <summary>The compile's own output-name rule, mirrored: ASCII letters, digits, <c>.</c>, <c>_</c> and <c>-</c>, ending in <c>.mp4</c>.</summary>
    internal static string SafeFileName(string? configured)
    {
        string candidate = string.IsNullOrWhiteSpace(configured) ? "edited" : configured;
        string cleaned = Regex.Replace(candidate, "[^A-Za-z0-9._-]", "_").Trim('.', '_', '-');
        if (string.IsNullOrWhiteSpace(cleaned)) cleaned = "edited";
        if (cleaned.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase)) return cleaned;
        string withoutExt = Path.GetFileNameWithoutExtension(cleaned);
        if (string.IsNullOrWhiteSpace(withoutExt)) withoutExt = "edited";
        return withoutExt + ".mp4";
    }
}
