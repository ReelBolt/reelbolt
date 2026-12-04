using System;
using System.IO;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>
/// Guards against quadratic blow-up without a wall clock. <c>prepare(n)</c> builds the input for size n and returns the
/// work plus a count of the elementary steps it performed. The step count at <c>factor*n</c> must grow by less than
/// <c>factor^maxExponent</c> (linear ~1, quadratic ~2); load cannot move the answer. Set COMPLEXITY_GUARD_LOG to a file
/// path to append measured counts.
/// </summary>
internal static class ComplexityGuard
{
    public static double AssertNearLinear(
        Func<int, (Action Run, Func<long> Steps)> prepare, int n, int factor = 4, double maxExponent = 1.7, string? name = null)
    {
        (Action runSmall, Func<long> stepsSmall) = prepare(n);
        runSmall();
        long small = stepsSmall();
        (Action runLarge, Func<long> stepsLarge) = prepare(n * factor);
        runLarge();
        long large = stepsLarge();

        string? log = Environment.GetEnvironmentVariable("COMPLEXITY_GUARD_LOG");
        if (log is not null)
        {
            File.AppendAllText(log, $"{name} n={n} steps={small}->{large}{Environment.NewLine}");
        }

        Assert.True(small > 0, "the workload recorded no steps");
        double exponent = Math.Log((double)large / small) / Math.Log(factor);
        Assert.True(
            exponent < maxExponent,
            $"not near-linear: steps({n})={small}, steps({n * factor})={large}, exponent {exponent:F2} >= {maxExponent} (linear ~1, quadratic ~2)");
        return exponent;
    }
}
