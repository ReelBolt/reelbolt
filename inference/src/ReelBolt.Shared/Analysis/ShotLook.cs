using System.Text.Json.Serialization;
using ReelBolt.Shared.Editing.Proposals;
using ReelBolt.Shared.Workflows;

namespace ReelBolt.Shared.Analysis;

/// <summary>One shot's look in plain words: what the colourist and reviewer are grounded on. Never a number.</summary>
public sealed record AnalysisShotLook(double StartSec, double EndSec, string? Brightness, string? Colour);

/// <summary>The stored <c>shot_look</c> result.</summary>
public sealed record AnalysisShotLookResult(IReadOnlyList<AnalysisShotLook> Shots, bool Truncated);

/// <summary>One caption line: the file's own subtitle text with its times.</summary>
public sealed record AnalysisCaptionLine(double StartSec, double EndSec, string Text);

/// <summary>The stored <c>subtitle_track</c> result.</summary>
public sealed record AnalysisSubtitleTrackResult(IReadOnlyList<AnalysisCaptionLine> Lines, bool Truncated);

/// <summary>
/// The one place that turns a shot's measured visual into the brightness and colour words of the editor's facts. The
/// stored on-demand kind and the workflow artifact read through it, so the same shot gets the same words in both.
/// </summary>
public static class ShotLookWords
{
    public static (string? Brightness, string? Colour) From(VideoAnalysisShotVisual? v)
    {
        if (v is null) return (null, null);
        string? brightness = null;
        List<string> colour = [];
        bool graded = v.ColorTemperatureClass is not null || v.ToneClass is not null || v.SaturationClass is not null;
        if (v.BrightnessMean > 0 || graded) brightness = ProposalFactText.BrightnessWord(v.BrightnessMean);
        if (v.ColorTemperatureClass is { Length: > 0 } temp) colour.Add(temp.ToLowerInvariant() + " tones");
        if (v.ToneClass is { Length: > 0 } tone) colour.Add(ToneWord(tone));
        if (v.SaturationClass is { Length: > 0 } sat) colour.Add(sat.ToLowerInvariant() + " colour");
        return (brightness, colour.Count > 0 ? string.Join(", ", colour) : null);
    }

    public static string ToneWord(string tone) => tone switch
    {
        "Blown" => "blown highlights",
        "Crushed" => "crushed shadows",
        "Flat" => "flat contrast",
        "Contrasty" => "strong contrast",
        _ => "normal contrast"
    };
}

/// <summary>Reads SRT text (what ffmpeg prints for a subtitle track) into caption lines. Pure; tolerant of stray blank lines and markup.</summary>
public static class SrtLines
{
    public const int MaxLineChars = 400;

    public static IReadOnlyList<AnalysisCaptionLine> Parse(string? srt)
    {
        List<AnalysisCaptionLine> lines = [];
        if (string.IsNullOrWhiteSpace(srt)) return lines;
        foreach (string block in srt.Replace("\r\n", "\n").Split("\n\n", StringSplitOptions.RemoveEmptyEntries))
        {
            string[] rows = block.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            int at = Array.FindIndex(rows, r => r.Contains("-->", StringComparison.Ordinal));
            if (at < 0) continue;
            string[] times = rows[at].Split("-->", 2, StringSplitOptions.TrimEntries);
            if (!TryTime(times[0], out double start) || !TryTime(times[1].Split(' ')[0], out double end) || end < start) continue;
            string text = System.Text.RegularExpressions.Regex.Replace(string.Join(' ', rows.Skip(at + 1)), "<[^>]*>|\\{[^}]*\\}", string.Empty).Trim();
            if (text.Length == 0) continue;
            lines.Add(new AnalysisCaptionLine(start, end, text.Length > MaxLineChars ? text[..MaxLineChars] : text));
        }

        return lines;
    }

    private static bool TryTime(string value, out double seconds)
    {
        seconds = 0;
        string[] p = value.Trim().Replace(',', '.').Split(':');
        if (p.Length != 3
            || !int.TryParse(p[0], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int h)
            || !int.TryParse(p[1], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int m)
            || !double.TryParse(p[2], System.Globalization.NumberStyles.AllowDecimalPoint, System.Globalization.CultureInfo.InvariantCulture, out double s))
            return false;
        seconds = Math.Round(h * 3600.0 + m * 60.0 + s, 3);
        return true;
    }
}

/// <summary>
/// What a vision model said one shot shows, in words. Untrusted text: readers sanitize it before it reaches a prompt. The
/// fields beside <see cref="Summary"/>/<see cref="Subjects"/>/<see cref="Mood"/> are the rest of the captioner's answer,
/// stored only while the screening switch is on; each is null (and left out of the stored JSON) on a row written with the
/// switch off, so an off row is byte-identical to one written before they existed.
/// </summary>
public sealed record AnalysisShotCaption(
    double StartSec, double EndSec, string Summary, IReadOnlyList<string> Subjects, string Mood,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Action = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Setting = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ShotScale = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CameraAngle = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? OnScreenText = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? Tags = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? TimeOfDay = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Lighting = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? VisualStyle = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Framing = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? TechnicalIssues = null);

/// <summary>The stored <c>shot_captions</c> result (metered kind).</summary>
public sealed record AnalysisShotCaptionsResult(IReadOnlyList<AnalysisShotCaption> Shots, bool Truncated);

/// <summary>
/// The limits the shot-caption kind runs under, shared by the engine (which runs it) and the API (which prices it), so the
/// hold is sized on the same call count the run is capped at. They mirror VideoAnalyze's defaults.
/// </summary>
public static class ShotCaptionLimits
{
    public const int MaxCaptionedShots = 50;
    public const double MinCaptionShotSeconds = 1.0;
    public const int KeyframeMaxWidth = 512;
    public const int MaxCaptionChars = 320;

    /// <summary>What one Vision call is priced at: the picture and the prompt in, the structured answer out (an upper estimate).</summary>
    public const int InputTokensPerCall = 1500;
    public const int OutputTokensPerCall = 600;

    /// <summary>
    /// The most calls a file of <paramref name="durationSec"/> can cost: one per eligible shot, never more than the cap, at least one.
    /// A length that is missing, zero, negative or not a number is not trusted: the worst case, <see cref="MaxCaptionedShots"/>, is held.
    /// </summary>
    public static int MaxCalls(double? durationSec) =>
        durationSec is { } d && d > 0 && double.IsFinite(d)
            ? Math.Clamp((int)Math.Ceiling(d / MinCaptionShotSeconds), 1, MaxCaptionedShots)
            : MaxCaptionedShots;

    /// <summary>How many shots a run may caption: the cap, and never more than the calls that were held. No held calls, no calls.</summary>
    public static int CallsAllowed(int? heldCalls) => heldCalls is { } held && held > 0 ? Math.Min(held, MaxCaptionedShots) : 0;
}
