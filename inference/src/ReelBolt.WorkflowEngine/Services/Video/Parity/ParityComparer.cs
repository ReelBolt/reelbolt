using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using ReelBolt.Shared.Editing;

namespace ReelBolt.WorkflowEngine.Services.Video.Parity;

/// <summary>
/// Compares the deterministic render-quality facts of a shadow render (TimelineRenderer on the shadow snapshot) with
/// the compile output, and derives the parity list: one row per <see cref="LineageConfigCoverage"/> feature with
/// faithful / approximate / missing (or not applicable for rows the seeded document never shows).
/// Rule for everything here: missing or failed evidence grades Missing, never Faithful. A film-wide fact is not evidence
/// for one feature, so a feature is graded only on <see cref="ParityFeatureEvidence"/> given for that feature.
/// Pure, deterministic, no I/O.
/// </summary>
public static class ParityComparer
{
    public const string FactDuration = "duration";
    public const string FactCuts = "cuts";
    public const string FactLoudness = "loudness";
    public const string FactFrozen = "frozen_frames";
    public const string FactContrast = "frame_contrast_spread";

    public static ParityReport Compare(
        string runId,
        ParityFacts compile,
        ParityFacts shadow,
        ParityTolerances? tolerances = null,
        IReadOnlyList<ParityFeatureEvidence>? evidence = null)
    {
        ArgumentNullException.ThrowIfNull(compile);
        ArgumentNullException.ThrowIfNull(shadow);
        var tol = tolerances ?? new ParityTolerances();

        var facts = new List<ParityFactResult>
        {
            CompareDuration(compile, shadow, tol),
            CompareCuts(compile, shadow, tol),
            CompareLoudness(compile, shadow, tol),
            CompareFrozen(compile, shadow, tol),
            CompareContrast(compile, shadow, tol),
        };

        var byFeature = new Dictionary<string, ParityFeatureEvidence>(StringComparer.Ordinal);
        foreach (var e in evidence ?? Array.Empty<ParityFeatureEvidence>())
        {
            if (!LineageConfigCoverage.Table.ContainsKey(e.Feature))
            {
                throw new ArgumentException($"evidence names '{e.Feature}', which is not a LineageConfigCoverage row", nameof(evidence));
            }
            if (e.Verdict is not (ParityVerdict.Faithful or ParityVerdict.Approximate or ParityVerdict.Missing))
            {
                throw new ArgumentException($"evidence for '{e.Feature}' has verdict {e.Verdict}; only faithful, approximate or missing is evidence", nameof(evidence));
            }
            // Several pieces of evidence for one feature: the worst verdict stands (missing beats approximate beats faithful),
            // whatever the order they arrive in.
            byFeature[e.Feature] = byFeature.TryGetValue(e.Feature, out var earlier) ? Worst(earlier, e) : e;
        }

        var rows = new List<ParityFeatureRow>();
        foreach (var (feature, coverage) in LineageConfigCoverage.Table.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            var family = FamilyOf(feature);
            rows.Add(RowFor(feature, coverage, family, byFeature, facts.Single(f => f.Fact == family)));
        }
        return new ParityReport(runId, facts, rows);
    }

    /// <summary>
    /// Evidence for features a run exercised, taken from the film-wide fact of each feature's family. A film-wide fact does
    /// not show that one feature rendered, so this never grades better than Approximate; Faithful needs explicit per-feature
    /// evidence from the shadow snapshot.
    /// </summary>
    public static IReadOnlyList<ParityFeatureEvidence> EvidenceFromFacts(IEnumerable<string> exercisedFeatures, IReadOnlyList<ParityFactResult> facts)
    {
        var byFact = facts.ToDictionary(f => f.Fact, StringComparer.Ordinal);
        var list = new List<ParityFeatureEvidence>();
        foreach (var feature in exercisedFeatures.Distinct(StringComparer.Ordinal))
        {
            var fact = byFact[FamilyOf(feature)];
            var verdict = fact.Verdict == ParityVerdict.Faithful ? ParityVerdict.Approximate : fact.Verdict;
            list.Add(new ParityFeatureEvidence(feature, verdict,
                $"film-wide {fact.Fact} fact only, the feature itself was not confirmed: {fact.Detail}"));
        }
        return list;
    }

    /// <summary>
    /// Evidence from what the shadow renderer says it could only approximate: feature (a coverage name) to the reason.
    /// Each such feature grades Approximate with that reason, never Faithful. The shadow render's own approximation list (S12's
    /// <c>RegionArgv.Approximations</c>) is read into this shape by the caller.
    /// </summary>
    public static IReadOnlyList<ParityFeatureEvidence> EvidenceFromApproximations(IReadOnlyDictionary<string, string> approximations) =>
        approximations
            .Select(a => new ParityFeatureEvidence(a.Key, ParityVerdict.Approximate, $"rendered approximately: {a.Value}"))
            .ToList();

    /// <summary>The film-wide fact family a feature is related to. Closed list; unknown names fall to cuts.</summary>
    public static string FamilyOf(string feature)
    {
        if (feature.StartsWith("Music", StringComparison.Ordinal) || feature.StartsWith("Sfx", StringComparison.Ordinal)
            || feature.StartsWith("Voiceover", StringComparison.Ordinal) || feature.StartsWith("ProgramAudio", StringComparison.Ordinal)
            || feature.StartsWith("Pickup", StringComparison.Ordinal) || feature.EndsWith("Audio", StringComparison.Ordinal)
            || feature is "LoudnessTarget" or "MuteSourceAudio" or "MixInsertAudio" or "InsertAudioGainDb"
                or "AudioSeamRampMs" or "EnableVoiceover" or "EnablePickups" or "PickupVoiceoverStepOrder" or "EnableMusic" or "EnableSfx")
        {
            return FactLoudness;
        }
        if (feature.StartsWith("Caption", StringComparison.Ordinal) || feature.StartsWith("Overlay", StringComparison.Ordinal)
            || feature.StartsWith("Graphics", StringComparison.Ordinal) || feature.StartsWith("ColorGrade", StringComparison.Ordinal)
            || feature.StartsWith("Insert", StringComparison.Ordinal) || feature.StartsWith("Censor", StringComparison.Ordinal)
            || feature.StartsWith("DesignSystem", StringComparison.Ordinal) || feature.StartsWith("Motion", StringComparison.Ordinal)
            || feature.StartsWith("ProgramFade", StringComparison.Ordinal)
            || feature is "EnableGraphics" or "EnableCaptions" or "EnableColorGrade" or "EnableInserts" or "EnableMotion"
                or "MaxOverlays" or "MinOverlayCapHeightPct" or "MaxOverlayTextChars" or "MaxOverlaySubtextChars"
                or "CanvasFill" or "FlashCues" or "Reframes" or "EventMoves")
        {
            return FactContrast;
        }
        if (feature is "SpeedRamps" or "GeneratedClips" or "EnableGeneratedClips" or "MaxGeneratedClips" or "FollowSubject")
        {
            return FactFrozen;
        }
        if (feature is "SourceFits" or "OutputFormat" or "OutputFit" or "EnableSpanMotion" or "RegionEffects")
        {
            return FactDuration;
        }
        return FactCuts;
    }

    private static ParityFeatureEvidence Worst(ParityFeatureEvidence a, ParityFeatureEvidence b)
    {
        if (a.Verdict == b.Verdict)
        {
            return a.Detail == b.Detail ? a : a with { Detail = $"{a.Detail}; {b.Detail}" };
        }
        var worse = a.Verdict > b.Verdict ? a : b;
        var other = ReferenceEquals(worse, a) ? b : a;
        return worse with { Detail = $"{worse.Detail} (conflicting evidence: {other.Verdict.ToString().ToLowerInvariant()}: {other.Detail})" };
    }

    private static ParityFeatureRow RowFor(
        string feature, string coverage, string family, Dictionary<string, ParityFeatureEvidence> evidence, ParityFactResult familyFact)
    {
        if (coverage == "irrelevant")
        {
            return new ParityFeatureRow(feature, coverage, family, ParityVerdict.NotApplicable, "not shown by the seeded document");
        }
        // Censoring: a run timeline blanks the WHOLE frame in each censored window (from the compile's stored windows), which is stricter than
        // VideoCompile's per-label blur or box. Approximate, with that reason, whatever evidence there is and never faithful; a film-wide fact
        // that is missing still caps it.
        if (feature.StartsWith("Censor", StringComparison.Ordinal))
        {
            return new ParityFeatureRow(feature, coverage, family,
                familyFact.Verdict == ParityVerdict.Missing ? ParityVerdict.Missing : ParityVerdict.Approximate,
                "the run timeline blanks the whole frame in each censored window; stricter than VideoCompile's per-label blur or box. "
                + "The censor is picture-only: the right piece of a split censored clip loses its link, so the camera audio plays through the window.");
        }
        if (!evidence.TryGetValue(feature, out var e))
        {
            return new ParityFeatureRow(feature, coverage, family, ParityVerdict.Missing, "no per-feature evidence for this feature");
        }

        var verdict = e.Verdict;
        var detail = e.Detail;
        // The film fact the feature depends on can contradict the evidence: a feature is never better than that fact.
        if (familyFact.Verdict > verdict)
        {
            verdict = familyFact.Verdict;
            detail = $"{e.Detail}; capped by the film-wide {familyFact.Fact} fact: {familyFact.Detail}";
        }
        // A feature the shadow only plays as compile output (fallback) or marks (marked) is never better than approximate.
        if (coverage is "fallback" or "marked" && verdict == ParityVerdict.Faithful)
        {
            verdict = ParityVerdict.Approximate;
            detail = coverage == "fallback"
                ? "evidence matches; the shadow plays the compile output for this span"
                : "evidence matches; the shadow only marks the difference";
        }
        return new ParityFeatureRow(feature, coverage, family, verdict, detail);
    }

    private static ParityFactResult? Unmeasured(ParityFacts c, ParityFacts s, string fact)
    {
        if (c.Unmeasured is not null && c.Unmeasured.TryGetValue(fact, out var cr))
        {
            return new ParityFactResult(fact, ParityVerdict.Missing, $"compile {fact} could not be measured: {cr}");
        }
        if (s.Unmeasured is not null && s.Unmeasured.TryGetValue(fact, out var sr))
        {
            return new ParityFactResult(fact, ParityVerdict.Missing, $"shadow {fact} could not be measured: {sr}");
        }
        return null;
    }

    private static ParityFactResult NotMeasured(string fact, string side) =>
        new(fact, ParityVerdict.Missing, $"{side} {fact} not measured");

    private static ParityFactResult CompareDuration(ParityFacts c, ParityFacts s, ParityTolerances tol)
    {
        if (Unmeasured(c, s, FactDuration) is { } u) return u;
        if (c.FrameRate <= 0 || s.FrameRate <= 0) return new ParityFactResult(FactDuration, ParityVerdict.Missing, "frame rate unknown, so one frame cannot be measured");
        if (c.DurationSec <= 0) return NotMeasured(FactDuration, "compile");
        if (s.DurationSec <= 0) return NotMeasured(FactDuration, "shadow");
        var frame = 1.0 / FrameRate(c, s);
        var delta = Math.Abs(c.DurationSec - s.DurationSec);
        return new ParityFactResult(FactDuration, Grade(delta, frame, frame * tol.FrameFactor),
            $"compile {Fmt(c.DurationSec)}s, shadow {Fmt(s.DurationSec)}s, delta {Fmt(delta)}s (frame {Fmt(frame)}s)");
    }

    private static ParityFactResult CompareCuts(ParityFacts c, ParityFacts s, ParityTolerances tol)
    {
        if (Unmeasured(c, s, FactCuts) is { } u) return u;
        if (c.FrameRate <= 0 || s.FrameRate <= 0) return new ParityFactResult(FactCuts, ParityVerdict.Missing, "frame rate unknown, so one frame cannot be measured");
        if (c.CutTimesSec is null) return NotMeasured(FactCuts, "compile");
        if (s.CutTimesSec is null) return NotMeasured(FactCuts, "shadow");
        if (c.CutTimesSec.Count != s.CutTimesSec.Count)
        {
            return new ParityFactResult(FactCuts, ParityVerdict.Missing, $"compile has {c.CutTimesSec.Count} cuts, shadow {s.CutTimesSec.Count}");
        }
        var frame = 1.0 / FrameRate(c, s);
        var worst = 0.0;
        var a = c.CutTimesSec.OrderBy(x => x).ToArray();
        var b = s.CutTimesSec.OrderBy(x => x).ToArray();
        for (var i = 0; i < a.Length; i++)
        {
            worst = Math.Max(worst, Math.Abs(a[i] - b[i]));
        }
        return new ParityFactResult(FactCuts, Grade(worst, frame, frame * tol.FrameFactor),
            $"{a.Length} cuts, worst offset {Fmt(worst)}s (frame {Fmt(frame)}s)");
    }

    private static ParityFactResult CompareLoudness(ParityFacts c, ParityFacts s, ParityTolerances tol)
    {
        if (Unmeasured(c, s, FactLoudness) is { } u) return u;
        if (c.Loudness is null) return NotMeasured(FactLoudness, "compile");
        if (s.Loudness is null) return NotMeasured(FactLoudness, "shadow");
        if (c.Loudness.HasAudioTrack != s.Loudness.HasAudioTrack)
        {
            return new ParityFactResult(FactLoudness, ParityVerdict.Missing,
                $"audio track: compile {c.Loudness.HasAudioTrack}, shadow {s.Loudness.HasAudioTrack}");
        }
        if (!c.Loudness.HasAudioTrack)
        {
            return new ParityFactResult(FactLoudness, ParityVerdict.Faithful, "neither film has sound");
        }
        if (c.Loudness.IntegratedLufs is null) return NotMeasured(FactLoudness, "compile integrated");
        if (s.Loudness.IntegratedLufs is null) return NotMeasured(FactLoudness, "shadow integrated");

        var lu = Math.Abs(c.Loudness.IntegratedLufs.Value - s.Loudness.IntegratedLufs.Value);
        var verdict = Grade(lu, tol.LoudnessLu, tol.LoudnessApproxLu);
        var detail = $"integrated delta {Fmt(lu)} LU";
        if (c.Loudness.TruePeakDbtp is { } cp && s.Loudness.TruePeakDbtp is { } sp)
        {
            var db = Math.Abs(cp - sp);
            var pv = Grade(db, tol.TruePeakDb, tol.TruePeakApproxDb);
            if (pv > verdict)
            {
                verdict = pv;
            }
            detail += $", true peak delta {Fmt(db)} dB";
        }
        else
        {
            verdict = ParityVerdict.Missing;
            detail += ", true peak not measured on both films";
        }
        return new ParityFactResult(FactLoudness, verdict, detail);
    }

    private static ParityFactResult CompareFrozen(ParityFacts c, ParityFacts s, ParityTolerances tol)
    {
        if (Unmeasured(c, s, FactFrozen) is { } u) return u;
        if (c.FrozenRuns is null) return NotMeasured(FactFrozen, "compile");
        if (s.FrozenRuns is null) return NotMeasured(FactFrozen, "shadow");
        // More frozen picture in the shadow than in the compile is a regression; less is an improvement.
        var excess = s.FrozenRuns.Sum(r => r.Duration) - c.FrozenRuns.Sum(r => r.Duration);
        var extra = s.FrozenRuns.Count(r => !c.FrozenRuns.Any(o => r.StartSec < o.EndSec && o.StartSec < r.EndSec));
        var verdict = Grade(Math.Max(0, excess), tol.FrozenSec, tol.FrozenApproxSec);
        if (extra > 0 && verdict == ParityVerdict.Faithful)
        {
            verdict = ParityVerdict.Approximate;
        }
        return new ParityFactResult(FactFrozen, verdict,
            $"compile {c.FrozenRuns.Count} runs, shadow {s.FrozenRuns.Count} runs, {extra} new in the shadow, {Fmt(Math.Max(0, excess))}s more frozen");
    }

    private static ParityFactResult CompareContrast(ParityFacts c, ParityFacts s, ParityTolerances tol)
    {
        if (Unmeasured(c, s, FactContrast) is { } u) return u;
        if (c.FrameContrastSpread is null) return NotMeasured(FactContrast, "compile");
        if (s.FrameContrastSpread is null) return NotMeasured(FactContrast, "shadow");
        // Frame-wide luma spread, not text contrast. Only a shadow that reads worse than the compile counts against it.
        var drop = Math.Max(0, c.FrameContrastSpread.Value - s.FrameContrastSpread.Value);
        var verdict = Grade(drop, tol.ContrastRatio, tol.ContrastApproxRatio);
        var detail = $"compile {Fmt(c.FrameContrastSpread.Value)}:1, shadow {Fmt(s.FrameContrastSpread.Value)}:1";
        if (verdict == ParityVerdict.Faithful && c.FrameContrastSpread.Value < 1.2 && s.FrameContrastSpread.Value < 1.2)
        {
            // Both near 1:1 (a fade or a flat film): the fact cannot tell the films apart.
            verdict = ParityVerdict.Approximate;
            detail += " (both too flat to judge)";
        }
        return new ParityFactResult(FactContrast, verdict, detail);
    }

    private static ParityVerdict Grade(double delta, double tolerance, double approximate) =>
        delta <= tolerance + 1e-9 ? ParityVerdict.Faithful
        : delta <= approximate + 1e-9 ? ParityVerdict.Approximate
        : ParityVerdict.Missing;

    // Callers have already refused an unknown (non-positive) frame rate.
    private static double FrameRate(ParityFacts c, ParityFacts s) => Math.Min(c.FrameRate, s.FrameRate);

    private static string Fmt(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);

    /// <summary>The parity list as a markdown table: facts first, then one line per feature.</summary>
    public static string ToMarkdown(ParityReport report)
    {
        var sb = new StringBuilder();
        sb.Append("# Parity ").AppendLine(report.RunId).AppendLine();
        sb.AppendLine("| Fact | Verdict | Detail |").AppendLine("|---|---|---|");
        foreach (var f in report.Facts)
        {
            sb.Append("| ").Append(f.Fact).Append(" | ").Append(Name(f.Verdict)).Append(" | ").Append(f.Detail).AppendLine(" |");
        }
        sb.AppendLine().AppendLine("| Feature | Coverage | Family | Verdict | Detail |").AppendLine("|---|---|---|---|---|");
        foreach (var r in report.Features)
        {
            sb.Append("| ").Append(r.Feature).Append(" | ").Append(r.Coverage).Append(" | ").Append(r.Family).Append(" | ")
              .Append(Name(r.Verdict)).Append(" | ").Append(r.Detail).AppendLine(" |");
        }
        return sb.ToString();
    }

    private static string Name(ParityVerdict v) => v == ParityVerdict.NotApplicable ? "not_applicable" : v.ToString().ToLowerInvariant();
}
