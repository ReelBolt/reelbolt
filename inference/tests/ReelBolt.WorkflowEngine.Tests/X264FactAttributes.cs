using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

internal static class X264Host
{
    private static readonly Lazy<string?> MissingReason = new(Probe);

    internal static string? Missing => MissingReason.Value;

    private static string? Probe()
    {
        if (!OnPath("ffmpeg")) return "Requires an ffmpeg binary on PATH.";
        if (!OnPath("ffprobe")) return "Requires an ffprobe binary on PATH.";
        return EncodersContainX264() ? null : "Requires an ffmpeg build with libx264.";
    }

    private static bool OnPath(string name) =>
        (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Any(dir => File.Exists(Path.Combine(dir, name)) || File.Exists(Path.Combine(dir, name + ".exe")));

    private static bool EncodersContainX264()
    {
        try
        {
            ProcessStartInfo psi = new("ffmpeg") { RedirectStandardOutput = true };
            psi.ArgumentList.Add("-hide_banner");
            psi.ArgumentList.Add("-encoders");
            using Process p = Process.Start(psi)!;
            string output = p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            return output.Contains("libx264", StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return false;
        }
    }
}

/// <summary>Skips visibly at discovery time unless ffmpeg with libx264 and ffprobe are available.</summary>
public sealed class X264FactAttribute : FactAttribute
{
    public X264FactAttribute()
    {
        if (X264Host.Missing is { } missing) Skip = missing;
    }
}

/// <summary>Skips visibly at discovery time unless ffmpeg with libx264 and ffprobe are available.</summary>
public sealed class X264TheoryAttribute : TheoryAttribute
{
    public X264TheoryAttribute()
    {
        if (X264Host.Missing is { } missing) Skip = missing;
    }
}

/// <summary>Skips visibly at discovery time unless ffmpeg with libx264, ffprobe and a system font (and any named bundled caption fonts) are available.</summary>
public sealed class X264FontFactAttribute : FactAttribute
{
    public X264FontFactAttribute(params string[] bundledFonts) => Skip = FontHost.MissingFor(bundledFonts);
}

/// <summary>Theory counterpart of <see cref="X264FontFactAttribute"/>.</summary>
public sealed class X264FontTheoryAttribute : TheoryAttribute
{
    public X264FontTheoryAttribute(params string[] bundledFonts) => Skip = FontHost.MissingFor(bundledFonts);
}

internal static class FontHost
{
    private static readonly string[] SystemFonts =
    [
        "/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf",
        "/usr/share/fonts/TTF/DejaVuSans.ttf",
        "/usr/share/fonts/dejavu/DejaVuSans.ttf"
    ];

    internal static string? MissingFor(string[] bundledFonts)
    {
        if (X264Host.Missing is { } missing) return missing;
        if (!SystemFonts.Any(File.Exists)) return "Requires the DejaVu Sans system font.";
        string? absent = bundledFonts.FirstOrDefault(f => !File.Exists(Path.Combine(AssSubtitleBuilderTests.RepoFontsDir(), f)));
        return absent is null ? null : $"Requires the bundled caption font {absent}.";
    }
}
