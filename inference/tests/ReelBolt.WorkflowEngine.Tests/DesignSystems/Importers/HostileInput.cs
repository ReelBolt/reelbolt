using System;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Threading;
using Xunit.Sdk;

namespace ReelBolt.WorkflowEngine.Tests.DesignSystems.Importers;

/// <summary>
/// Runs hostile-input work on a background thread with a hard deadline so a hang or a quadratic blow-up
/// fails the test instead of wedging the runner (a runaway background thread cannot keep the host alive).
/// The deadline is the caller's at-rest bound scaled by a fixed micro-workload measured once per process and
/// again at each call, plus the available core count, so a loaded or small runner gets proportionally more
/// time while a super-linear implementation still blows through the bound immediately.
/// </summary>
internal static class HostileInput
{
    private const int ReferenceCores = 4;
    private const int CalibrationHashes = 2000;
    private const double MaximumScale = 4;
    private const double MaximumDeadlineMilliseconds = 60_000;

    private static readonly Lazy<double> CalibratedMilliseconds = new(
        MeasureAtRest, LazyThreadSafetyMode.ExecutionAndPublication);

    public static T RunWithin<T>(TimeSpan limit, Func<T> work)
    {
        T result = default!;
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                result = work();
            }
            catch (Exception ex)
            {
                error = ex;
            }
        })
        {
            IsBackground = true,
        };

        TimeSpan effective = EffectiveDeadline(limit);
        long started = Environment.TickCount64;
        thread.Start();
        if (!thread.Join(effective))
            throw new XunitException($"Hostile input did not complete within {effective.TotalSeconds:0.#} s (hang or super-linear work).");

        if (error is not null)
            throw new XunitException("Hostile input work threw: " + error);

        long elapsed = Environment.TickCount64 - started;
        if (elapsed > effective.TotalMilliseconds)
            throw new XunitException($"Hostile input took {elapsed} ms (limit {effective.TotalMilliseconds:0} ms).");

        return result;
    }

    private static TimeSpan EffectiveDeadline(TimeSpan limit)
    {
        double scale = Math.Clamp(Math.Max(CoreScale(), LoadScale()), 1, MaximumScale);
        double milliseconds = Math.Min(limit.TotalMilliseconds * scale, MaximumDeadlineMilliseconds);
        return TimeSpan.FromMilliseconds(milliseconds);
    }

    private static double CoreScale()
    {
        double scale = (double)ReferenceCores / Math.Max(1, Environment.ProcessorCount);
        return Math.Clamp(scale, 1, MaximumScale);
    }

    private static double LoadScale()
    {
        double baseline = CalibratedMilliseconds.Value;
        if (baseline <= 0)
            return 1;

        double current = Math.Min(MeasureOnce(), Math.Min(MeasureOnce(), MeasureOnce()));
        return Math.Clamp(current / baseline, 1, MaximumScale);
    }

    private static double MeasureAtRest()
    {
        MeasureOnce();
        double best = double.MaxValue;
        for (int i = 0; i < 5; i++)
            best = Math.Min(best, MeasureOnce());
        return best;
    }

    private static double MeasureOnce()
    {
        byte[] input = new byte[4096];
        for (int i = 0; i < input.Length; i++)
            input[i] = (byte)((i * 31) + 7);

        Span<byte> digest = stackalloc byte[32];
        Stopwatch stopwatch = Stopwatch.StartNew();
        for (int i = 0; i < CalibrationHashes; i++)
        {
            SHA256.HashData(input, digest);
            input[0] = digest[0];
        }

        stopwatch.Stop();
        return stopwatch.Elapsed.TotalMilliseconds;
    }
}
