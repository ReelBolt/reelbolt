using System;
using System.Collections.Generic;
using System.Linq;
using ReelBolt.Shared.Analysis;

namespace ReelBolt.WorkflowEngine.Tests;

internal sealed record SceneSpeech(double Start, double End);

internal sealed class CutPointScene
{
    public const double Hop = 0.010;

    public double Duration { get; init; } = 20;

    public double BedDb { get; init; } = -70;

    public double SpeechDb { get; init; } = -15;

    public List<SceneSpeech> Speech { get; } = [];

    public double[] BuildDb()
    {
        int n = (int)Math.Round(Duration / Hop);
        double[] db = new double[n];
        for (int i = 0; i < n; i++)
        {
            double t = (i + 0.5) * Hop;
            bool speaking = Speech.Any(s => t >= s.Start && t < s.End);
            db[i] = speaking ? SpeechDb + (3 * Math.Sin(t * 37)) : BedDb + (0.8 * Math.Sin(t * 11));
        }

        return db;
    }

    public CutPointEnvelope Envelope() => new(Hop, BuildDb().Select(v => (float)v).ToArray());

    public static CutPointInputs Inputs(
        CutPointScene scene,
        IReadOnlyList<CutPointWord>? words = null,
        IReadOnlyList<CutPointSpan>? gaps = null,
        bool envelope = true,
        IReadOnlyList<CutPointSpan>? shots = null,
        IReadOnlyList<CutPointBoundary>? transitions = null,
        CutPointBeats? beats = null,
        IReadOnlyList<CutPointMotion>? motion = null,
        IReadOnlyList<CutPointEvent>? events = null,
        IReadOnlyList<CutPointText>? texts = null,
        IReadOnlyList<CutPointSpan>? silences = null,
        double? fps = 25) =>
        new("0123456789abcdef", scene.Duration, fps, envelope ? scene.Envelope() : null, words, gaps, silences, shots, transitions, beats, motion, events, texts);

    public static CutPointWord Word(int n, string text, double start, double end, bool estimated = false) => new("w" + n, text, start, end, estimated);

    public static CutPointInputs With(CutPointInputs i, string without) => without switch
    {
        CutPointInputNames.Acoustics => i with { Envelope = null },
        CutPointInputNames.Transcript => i with { Words = null, Gaps = null },
        CutPointInputNames.Silence => i with { Silences = null },
        CutPointInputNames.Shots => i with { Shots = null },
        CutPointInputNames.Transitions => i with { Transitions = null },
        CutPointInputNames.Beats => i with { Beats = null },
        CutPointInputNames.Motion => i with { Motion = null },
        CutPointInputNames.Events => i with { Events = null },
        CutPointInputNames.Text => i with { Texts = null },
        _ => i,
    };
}
