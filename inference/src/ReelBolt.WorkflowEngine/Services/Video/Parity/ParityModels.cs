using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using ReelBolt.WorkflowEngine.Services.Video.Quality;

namespace ReelBolt.WorkflowEngine.Services.Video.Parity;

/// <summary>How closely the shadow render matches the compile output for one fact or one feature.</summary>
public enum ParityVerdict
{
    Faithful = 0,
    Approximate = 1,
    Missing = 2,

    /// <summary>The feature never shows in the seeded document (an irrelevant coverage row); not counted as parity either way.</summary>
    NotApplicable = 3,
}

/// <summary>
/// The deterministic render-quality facts of one film: duration, loudness, frozen runs, the median frame-wide contrast spread (not text contrast)
/// and the cut positions. Null means the fact was not measured for this film, and a fact that was not measured never
/// grades as parity. <paramref name="Unmeasured"/> carries the reason a fact (by fact name) could not be measured.
/// </summary>
public sealed record ParityFacts(
    double DurationSec,
    double FrameRate,
    LoudnessFacts? Loudness,
    IReadOnlyList<FrozenRun>? FrozenRuns,
    double? FrameContrastSpread,
    IReadOnlyList<double>? CutTimesSec,
    IReadOnlyDictionary<string, string>? Unmeasured = null);

/// <summary>One fact compared between the compile output and the shadow render.</summary>
public sealed record ParityFactResult(string Fact, ParityVerdict Verdict, string Detail);

/// <summary>One <c>LineageConfigCoverage</c> row with its parity verdict.</summary>
public sealed record ParityFeatureRow(string Feature, string Coverage, string Family, ParityVerdict Verdict, string Detail);

/// <summary>The parity result for one corpus run: per-fact results and the per-feature list.</summary>
public sealed record ParityReport(
    string RunId,
    IReadOnlyList<ParityFactResult> Facts,
    IReadOnlyList<ParityFeatureRow> Features);

/// <summary>
/// Evidence about one feature (a <c>LineageConfigCoverage</c> name): what the shadow render showed for that feature
/// itself. Only explicit evidence can grade a feature Faithful.
/// </summary>
public sealed record ParityFeatureEvidence(string Feature, ParityVerdict Verdict, string Detail);

/// <summary>
/// Tolerances for the comparison. Duration and cut positions are one frame (the spec) and approximate within
/// <see cref="FrameFactor"/> frames. Loudness: integrated loudness within 1 LU is the usual loudness-match tolerance (EBU R128
/// allows +/-1 LU on a programme), approximate within 2 LU; true peak 0.5 dB, approximate within 1 dB. Contrast: a drop of
/// 0.1 in the frame contrast spread ratio is below what a viewer sees, approximate within 0.3. Frozen: 0.5 s more frozen picture than the
/// compile is faithful, up to 1.5 s approximate. A fact past its approximate band is Missing.
/// </summary>
public sealed record ParityTolerances(
    double LoudnessLu = 1.0,
    double LoudnessApproxLu = 2.0,
    double TruePeakDb = 0.5,
    double TruePeakApproxDb = 1.0,
    double ContrastRatio = 0.1,
    double ContrastApproxRatio = 0.3,
    double FrameFactor = 3.0,
    double FrozenSec = 0.5,
    double FrozenApproxSec = 1.5);
