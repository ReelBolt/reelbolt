namespace ReelBolt.Shared.Analysis;

/// <summary>
/// Every weight and threshold of the cut-point scorer. They are fixed from editing practice and documented, one reason each, in
/// <c>docs/analysis-engine.md</c> ("The cutpoints kind"); none was fitted to a film.
/// </summary>
public static class CutPointWeights
{
    public const double PauseWeight = 0.80;
    public const double SilenceWeight = 0.35;
    public const double GapWeight = 0.35;
    public const double SentenceWeight = 0.55;
    public const double PhraseWeight = 0.30;
    public const double BoundaryWeight = 0.50;
    public const double BeatWeight = 0.25;
    public const double MovementWeight = 0.35;
    public const double SpeechEdgeWeight = 0.50;
    public const double LongStretchSec = 2.0;
    public const double SpeechEdgeLeadSec = 0.05;
    public const double CleanCap = 0.59;
    public const double AlignedWeight = 0.50;
    public const double RiskyCap = 0.29;

    public const double UnconfirmedRecogniserFactor = 0.4;

    public const double CleanFrom = 0.60;
    public const double UsableFrom = 0.30;
    public const double MinEmit = 0.20;

    public const double MinDipDb = 6.0;
    public const double FullDipDb = 24.0;
    public const double MaxDipDb = 40.0;
    public const double MinWidthMs = 80.0;
    public const double FullWidthMs = 400.0;
    public const double SurroundPercentile = 0.90;
    public const int SurroundHalfWindowHops = 150;
    public const int SurroundStrideHops = 10;
    public const double SignalFloorDb = -55.0;
    public const double BottomToleranceDb = 1.0;

    public const double MinGapMs = 100.0;
    public const double FullGapMs = 500.0;
    public const double ZoneToleranceSec = 0.30;
    public const double DisagreeMs = 120.0;
    public const double SilenceFullSec = 1.0;
    public const double MaxWidenSec = 0.50;
    public const double WordLevelDb = 10.0;
    public const double RecogniserOnlyWordSure = 0.35;
    public const double EstimatedWordFactor = 0.7;

    public const double BeatToleranceMs = 100.0;
    public const double NonDownbeatFactor = 0.7;
    public const double UntypedBoundary = 0.8;
    public const double GradualEndFactor = 0.9;

    public const double MergeSec = 0.06;
    public const double EdgeSec = 0.05;
    public const double MaxMoveSec = 6.0;
    public const double MotionRelativeFactor = 1.5;
    public const int MotionNeighbourhood = 5;
    public const double TextHoldSec = 1.0;
    public const double EventRangeSure = 0.7;
    public const double MotionRangeSure = 0.5;
    public const double TextRangeSure = 0.8;
    public const double InteriorToleranceSec = 0.001;

    public static double PauseEvidence(double widthMs, double dipDb) =>
        Math.Clamp(widthMs / FullWidthMs, 0, 1) * Math.Clamp(dipDb / FullDipDb, 0, 1);

    public static double GapEvidence(double gapMs) => Math.Clamp((gapMs - MinGapMs) / (FullGapMs - MinGapMs), 0, 1);

    public static double WindowEvidence(double widthMs) => Math.Clamp(widthMs / MinWidthMs, 0, 1);

    public static double SilenceEvidence(double silenceSec) => Math.Clamp(silenceSec / SilenceFullSec, 0, 1);
}
