namespace ReelBolt.Shared.Editing;

/// <summary>
/// The channel layout a program's sound is delivered in, one rule for the compile and the timeline render. A program with nothing mixed
/// in keeps the layout of its source (mono stays mono, 5.1 stays 5.1); a program with a music bed, sound effects, spoken lines or sound
/// from a picture or video placed over the film is delivered as stereo, as the compile's own mix stages deliver it. A source with any
/// other channel count is delivered as stereo.
/// </summary>
public static class ProgramAudioLayout
{
    public const string Stereo = "stereo";
    public const string Mono = "mono";
    public const string Surround = "5.1";

    /// <summary>The words a document's program settings may hold.</summary>
    public static readonly IReadOnlySet<string> Words = new HashSet<string>(StringComparer.Ordinal) { Stereo, Mono, Surround };

    /// <summary>The layout word for a program whose film sound has <paramref name="filmChannels"/> channels.</summary>
    public static string Delivered(int? filmChannels, bool anythingMixedIn) =>
        anythingMixedIn ? Stereo : filmChannels switch { 1 => Mono, 6 => Surround, _ => Stereo };

    /// <summary>The same rule over every source of a program: sources that disagree are delivered as stereo.</summary>
    public static string Delivered(IEnumerable<int?> sourceChannels, bool anythingMixedIn)
    {
        int?[] all = [.. sourceChannels];
        return Delivered(all.Length > 0 && all.Distinct().Count() == 1 ? all[0] : null, anythingMixedIn);
    }

    /// <summary>The number of channels a layout word stands for; stereo for an unknown or missing word.</summary>
    public static int Channels(string? word) => word switch { Mono => 1, Surround => 6, _ => 2 };

    /// <summary>The ffmpeg channel layout name for a layout word; stereo for an unknown or missing word.</summary>
    public static string FfmpegName(string? word) => word switch { Mono => "mono", Surround => "5.1", _ => "stereo" };
}
