using ReelBolt.Shared.Analysis;

namespace ReelBolt.Engine.Local.Tests;

internal static class ScreeningTransitionsFixture
{
    public static string Result() => TransitionsResultBuilder.Serialize(TransitionsResultBuilder.Build(
        new TransitionAnalysis(
            360,
            [new TransitionCandidate(TransitionTypes.Cut, 89, 90, 0.9, TransitionEffect.Split, new Dictionary<string, double>())],
            [new TransitionShotFrames(0, 89), new TransitionShotFrames(90, 359)]),
        30, 1, 0, []));
}
