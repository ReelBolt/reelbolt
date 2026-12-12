using System;
using System.IO;
using System.Linq;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>Runs only where real <c>ffmpeg</c> and <c>ffprobe</c> binaries are on PATH; skipped (not passed) elsewhere.</summary>
public class RealFfmpegFactAttribute : FactAttribute
{
    public RealFfmpegFactAttribute()
    {
        if (!OnPath("ffmpeg") || !OnPath("ffprobe"))
            Skip = "Requires real ffmpeg and ffprobe binaries on PATH.";
    }

    private static bool OnPath(string tool) =>
        (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Any(dir => File.Exists(Path.Combine(dir, tool)) || File.Exists(Path.Combine(dir, tool + ".exe")));

}

[AttributeUsage(AttributeTargets.Method)]
public class ParityFfmpegFactAttribute : RealFfmpegFactAttribute { }
