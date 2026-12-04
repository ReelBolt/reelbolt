using System;
using System.Globalization;
using System.IO;

namespace ReelBolt.WorkflowEngine.Tests;

public static class LoadBudget
{
    public static TimeSpan For(double secondsAtRest = 20, double? ceiling = null)
    {
        double load;
        try
        {
            string[] parts = File.ReadAllText("/proc/loadavg").Split(' ', StringSplitOptions.RemoveEmptyEntries);
            load = double.Parse(parts[0], CultureInfo.InvariantCulture);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or FormatException or IndexOutOfRangeException)
        {
            load = Environment.ProcessorCount;
        }

        double budget = Math.Max(secondsAtRest, load);
        return TimeSpan.FromSeconds(ceiling is { } cap ? Math.Min(budget, cap) : budget);
    }

    public static int TimeoutSeconds(double secondsAtRest = 20) =>
        (int)Math.Ceiling(For(secondsAtRest).TotalSeconds);
}
