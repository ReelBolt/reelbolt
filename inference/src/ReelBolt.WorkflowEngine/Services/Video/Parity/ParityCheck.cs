using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using ReelBolt.Shared.Editing;
using ReelBolt.WorkflowEngine.Services.Video.Quality;

namespace ReelBolt.WorkflowEngine.Services.Video.Parity;

/// <summary>Picture measurements of one edition: VideoCompile film (A) against TimelineRender film (B), SSIM and PSNR on sampled frames.</summary>
public sealed record CheckPicture(int SampledFrames, double? MeanSsim, double? MeanPsnrDb, int CompileFrameCount, int RenderFrameCount, double CompileDurationSec, double RenderDurationSec, double FrameRate);

/// <summary>One sound cue by identity (the run's SFX or music plan id) and its onset in seconds, measured from a film.</summary>
public sealed record CheckCue(string Id, double OnsetSec);

/// <summary>
/// Sound measurements: loudness of both films and the cue onsets measured in each. <paramref name="ExpectedCueCount"/> is the number
/// of cues in the run's SFX and music plan (null = the plan was not read, which fails); a null cue list is a cue measurement that failed.
/// </summary>
public sealed record CheckSound(LoudnessFacts? Compile, LoudnessFacts? Render, int? ExpectedCueCount, IReadOnlyList<CheckCue>? CompileCues, IReadOnlyList<CheckCue>? RenderCues);

/// <summary>
/// Everything the report reads for one edition. <paramref name="NoParityDrops"/> lists the step families that still drop with
/// <c>no_parity</c>; <paramref name="CutInsideSentence"/> and <paramref name="CutMidWord"/> are the S46 quality fact counts of the
/// render film. <paramref name="ConfigMembersSet"/> are the VideoCompileStepConfig members the
/// edition sets away from their defaults and <paramref name="AcceptedApproximations"/> the declared approximations it accepts by name.
/// </summary>
public sealed record ParityCheckInput(
    string Edition,
    CheckPicture? Picture,
    CheckSound? Sound,
    IReadOnlyList<string>? NoParityDrops,
    int? CutInsideSentence,
    int? CutMidWord,
    IReadOnlyList<string>? ConfigMembersSet = null,
    IReadOnlyList<string>? AcceptedApproximations = null);

/// <summary>One check: measured against its bound. A check that could not be measured fails with Measured "not measured".</summary>
public sealed record CheckResult(string Group, string Name, bool Passed, string Measured, string Bound, bool Calibrated = true, string? Basis = null);

/// <summary>
/// The report of one edition: every check with its measured value against its bound. <paramref name="AllWithinBounds"/> is a summary of the
/// checks, not a decision: nothing reads it to switch anything.
/// </summary>
public sealed record EditionReport(string Edition, bool AllWithinBounds, IReadOnlyList<CheckResult> Checks);

/// <summary>
/// The parity report. Per edition, the VideoCompile film against the TimelineRender film of the same run:
/// picture (SSIM, PSNR, frame count and duration), sound (loudness, true peak, cue onsets), coverage (no_parity drops, open inventory members),
/// quality facts (cut_inside_sentence and cut_mid_word). Each check prints pass or fail with the measured value against the bound; a bound
/// no corpus data supports prints "uncalibrated". Pure; offline fixtures are enough to run it.
/// </summary>
public static class ParityCheck
{
    // UNCALIBRATED: the S06 corpus holds no SSIM or PSNR pair yet (ParityFactMeasurer measures duration, loudness, cuts, frozen runs
    // and contrast only), so there is no data to pick these from. They are the usual "visually the same" marks for two encodes of
    // one picture through different filter graphs (SSIM 0.97 and PSNR 35 dB). The report prints them as uncalibrated until bounds are read from
    // measured corpus pairs.
    public const double MinSsim = 0.97;
    public const double MinPsnrDb = 35.0;
    public const bool PictureThresholdsCalibrated = false;

    // Written down by the spec, not measured: 0.5 LU and 0.5 dB, and one frame for cue onsets.
    public const double LoudnessLuTolerance = 0.5;
    public const double TruePeakDbTolerance = 0.5;
    public const double CueOnsetFrames = 1.0;

    /// <summary>Fewest sampled frames the SSIM and PSNR checks accept (one frame says nothing about a film).</summary>
    public const int MinSampledFrames = 10;

    private static string N(double v) => v.ToString("0.####", CultureInfo.InvariantCulture);

    public static EditionReport Evaluate(ParityCheckInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var checks = new List<CheckResult>();
        AddPicture(checks, input.Picture);
        AddSound(checks, input.Sound, input.Picture?.FrameRate ?? 0);
        checks.Add(OpenMembersCheck(input));
        checks.Add(input.NoParityDrops is null
            ? new CheckResult("coverage", "no_parity_drops", false, "not measured", "0 drops")
            : new CheckResult("coverage", "no_parity_drops", input.NoParityDrops.Count == 0,
                input.NoParityDrops.Count == 0 ? "0 drops" : $"{input.NoParityDrops.Count} drops: {string.Join(", ", input.NoParityDrops.OrderBy(x => x, StringComparer.Ordinal))}", "0 drops"));
        checks.Add(CountCheck("cut_inside_sentence", input.CutInsideSentence));
        checks.Add(CountCheck("cut_mid_word", input.CutMidWord));
        var withBasis = checks.Select(c => c with { Basis = BasisOf(c.Name) }).ToList();
        return new EditionReport(input.Edition, withBasis.All(c => c.Passed), withBasis);
    }

    /// <summary>Where each bound comes from, printed next to its check.</summary>
    private static string BasisOf(string name) => name switch
    {
        "ssim" or "psnr" => "usual visual-match mark; no corpus pair measured yet",
        "cue_onsets" => $"one frame by the spec; the correlation score {N(ParityCheckMeasurer.CueMinCorrelation)} comes from synthetic tones and one speech clip",
        "integrated_loudness" or "true_peak" => "by the spec (0.5 LU, 0.5 dB)",
        "sampled_frames" => "one frame says nothing about a film",
        "frame_count" or "duration" => "the same run's two films must be the same length",
        "no_parity_drops" => "any no_parity drop is a feature the timeline render cannot show",
        "open_members" => "VideoCompileParityInventory: an open member is not carried yet",
        "cut_inside_sentence" or "cut_mid_word" => "a cut inside speech is a defect, not a style note",
        _ => "",
    };

    /// <summary>The report as markdown: one table per edition, with "uncalibrated" printed next to a bound no data supports.</summary>
    public static string ToMarkdown(EditionReport report)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append("## Parity report: ").Append(report.Edition).Append('\n').Append('\n');
        sb.Append("| group | check | result | measured | bound | basis |\n|---|---|---|---|---|---|\n");
        foreach (var c in report.Checks)
        {
            string bound = c.Calibrated ? c.Bound : c.Bound + " (uncalibrated)";
            sb.Append($"| {c.Group} | {c.Name} | {(c.Passed ? "pass" : "fail")} | {c.Measured} | {bound} | {c.Basis} |\n");
        }
        sb.Append('\n').Append(report.AllWithinBounds ? "All checks within their bounds." : "Some checks fail: " + string.Join(", ", report.Checks.Where(c => !c.Passed).Select(c => c.Name))).Append('\n');
        if (report.Checks.Any(c => !c.Calibrated))
        {
            sb.Append("Uncalibrated bounds: ").Append(string.Join(", ", report.Checks.Where(c => !c.Calibrated).Select(c => c.Name))).Append('\n');
        }
        return sb.ToString();
    }

    private static readonly System.Text.Json.JsonSerializerOptions JsonOut = new(System.Text.Json.JsonSerializerDefaults.Web) { WriteIndented = true };

    public static string ToJson(EditionReport report) => System.Text.Json.JsonSerializer.Serialize(report, JsonOut);

    /// <summary>An edition passes when every member it sets is decided (parity or notCarried), or is an open member the edition accepts
    /// by name as a declared approximation; an open member must also carry a customer-facing label. Zero open members is the normal
    /// state and passes.</summary>
    private static CheckResult OpenMembersCheck(ParityCheckInput input)
    {
        const string name = "open_members";
        if (input.ConfigMembersSet is null)
        {
            return new CheckResult("coverage", name, false, "not measured", "no open member set");
        }
        var accepted = new HashSet<string>(input.AcceptedApproximations ?? [], StringComparer.Ordinal);
        var blocking = input.ConfigMembersSet
            .Where(m => !VideoCompileParityInventory.Entries.TryGetValue(m, out var e)
                        ? true
                        : e.Status == ParityStatus.Open && !(e.Approximation is not null && accepted.Contains(m)))
            .OrderBy(m => m, StringComparer.Ordinal).ToList();
        var unlabelled = input.ConfigMembersSet
            .Where(m => VideoCompileParityInventory.Entries.TryGetValue(m, out var e) && e.Status == ParityStatus.Open
                        && string.Equals(VideoCompileParityInventory.LabelOf(m), m, StringComparison.Ordinal))
            .OrderBy(m => m, StringComparer.Ordinal).ToList();
        if (unlabelled.Count > 0)
            return new CheckResult("coverage", name, false, $"{unlabelled.Count} open member(s) without a customer-facing label: {string.Join(", ", unlabelled.Take(8))}",
                "no open member without a customer-facing label");
        return new CheckResult("coverage", name, blocking.Count == 0,
            blocking.Count == 0 ? "none" : $"{blocking.Count}: {string.Join(", ", blocking.Take(8))}", "no open member set, unless an accepted declared approximation");
    }

    private static CheckResult CountCheck(string name, int? count) =>
        count is int c
            ? new CheckResult("quality", name, c == 0, c.ToString(CultureInfo.InvariantCulture), "0")
            : new CheckResult("quality", name, false, "not measured", "0");

    private static void AddPicture(List<CheckResult> checks, CheckPicture? p)
    {
        const string NM = "not measured";
        if (p is null || p.SampledFrames <= 0)
        {
            checks.Add(new CheckResult("picture", "sampled_frames", false, NM, $">= {MinSampledFrames}"));
            checks.Add(new CheckResult("picture", "ssim", false, NM, $">= {N(MinSsim)}", PictureThresholdsCalibrated));
            checks.Add(new CheckResult("picture", "psnr", false, NM, $">= {N(MinPsnrDb)} dB", PictureThresholdsCalibrated));
            checks.Add(new CheckResult("picture", "frame_count", false, NM, "equal"));
            checks.Add(new CheckResult("picture", "duration", false, NM, "within one frame"));
            return;
        }
        checks.Add(new CheckResult("picture", "sampled_frames", p.SampledFrames >= MinSampledFrames, p.SampledFrames.ToString(CultureInfo.InvariantCulture), $">= {MinSampledFrames}"));
        checks.Add(p.MeanSsim is double s
            ? new CheckResult("picture", "ssim", s >= MinSsim, N(s), $">= {N(MinSsim)}", PictureThresholdsCalibrated)
            : new CheckResult("picture", "ssim", false, NM, $">= {N(MinSsim)}", PictureThresholdsCalibrated));
        checks.Add(p.MeanPsnrDb is double d
            ? new CheckResult("picture", "psnr", d >= MinPsnrDb, $"{N(d)} dB", $">= {N(MinPsnrDb)} dB", PictureThresholdsCalibrated)
            : new CheckResult("picture", "psnr", false, NM, $">= {N(MinPsnrDb)} dB", PictureThresholdsCalibrated));
        checks.Add(new CheckResult("picture", "frame_count", p.CompileFrameCount == p.RenderFrameCount,
            $"{p.CompileFrameCount} vs {p.RenderFrameCount}", "equal"));
        if (p.FrameRate <= 0)
        {
            checks.Add(new CheckResult("picture", "duration", false, "frame rate unknown", "within one frame"));
            return;
        }
        double frame = 1.0 / p.FrameRate;
        double delta = Math.Abs(p.CompileDurationSec - p.RenderDurationSec);
        checks.Add(new CheckResult("picture", "duration", delta < frame - 1e-9, $"{N(delta)} s apart", $"< {N(frame)} s (one frame)"));
    }

    private static void AddSound(List<CheckResult> checks, CheckSound? s, double fps)
    {
        const string NM = "not measured";
        double? lc = s?.Compile?.IntegratedLufs, lr = s?.Render?.IntegratedLufs, pc = s?.Compile?.TruePeakDbtp, pr = s?.Render?.TruePeakDbtp;
        checks.Add(lc is double a && lr is double b
            ? new CheckResult("sound", "integrated_loudness", Math.Abs(a - b) <= LoudnessLuTolerance, $"{N(Math.Abs(a - b))} LU apart", $"<= {N(LoudnessLuTolerance)} LU")
            : new CheckResult("sound", "integrated_loudness", false, NM, $"<= {N(LoudnessLuTolerance)} LU"));
        checks.Add(pc is double c && pr is double e
            ? new CheckResult("sound", "true_peak", Math.Abs(c - e) <= TruePeakDbTolerance, $"{N(Math.Abs(c - e))} dB apart", $"<= {N(TruePeakDbTolerance)} dB")
            : new CheckResult("sound", "true_peak", false, NM, $"<= {N(TruePeakDbTolerance)} dB"));
        if (s is null || fps <= 0)
        {
            checks.Add(new CheckResult("sound", "cue_onsets", false, s is null ? NM : "frame rate unknown", "each within one frame", ParityCheckMeasurer.CueCorrelationCalibrated));
            return;
        }
        if (s.ExpectedCueCount is null || s.CompileCues is null || s.RenderCues is null)
        {
            checks.Add(new CheckResult("sound", "cue_onsets", false, s.ExpectedCueCount is null ? "plan not read" : NM, "each within one frame", ParityCheckMeasurer.CueCorrelationCalibrated));
            return;
        }
        int expected = s.ExpectedCueCount.Value;
        if (s.CompileCues.Count != expected || s.RenderCues.Count != expected)
        {
            checks.Add(new CheckResult("sound", "cue_onsets", false, $"plan {expected} cues, found {s.CompileCues.Count} vs {s.RenderCues.Count}", "every planned cue found in both films", ParityCheckMeasurer.CueCorrelationCalibrated));
            return;
        }
        var render = s.RenderCues.GroupBy(c => c.Id, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        double worst = 0;
        foreach (var cue in s.CompileCues)
        {
            if (!render.TryGetValue(cue.Id, out var match) || match.Count != 1 || s.CompileCues.Count(x => x.Id == cue.Id) != 1)
            {
                checks.Add(new CheckResult("sound", "cue_onsets", false, $"cue '{cue.Id}' is not paired one to one", "every cue paired by id", ParityCheckMeasurer.CueCorrelationCalibrated));
                return;
            }
            worst = Math.Max(worst, Math.Abs(cue.OnsetSec - match[0].OnsetSec));
        }
        double bound = CueOnsetFrames / fps;
        checks.Add(new CheckResult("sound", "cue_onsets", worst <= bound + 1e-9, $"worst {N(worst)} s over {expected} cues", $"<= {N(bound)} s (one frame)", ParityCheckMeasurer.CueCorrelationCalibrated));
    }
}
