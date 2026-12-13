#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using AwesomeAssertions;
using ReelBolt.WorkflowEngine.Tests.Video.Parity;

namespace ReelBolt.WorkflowEngine.Tests;

internal static class VoiceFamilyRealMedia
{
    internal static bool Available() => MediaOverlayParityRealFfmpegTests.FfmpegWithX264();

    internal static void Ffmpeg(params string[] args) => MediaOverlayParityRealFfmpegTests.Ffmpeg(args);

    internal static double Mean(string file, double from, double to)
    {
        ProcessStartInfo psi = new("ffmpeg") { RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (string a in new[]
                 {
                     "-hide_banner", "-nostdin", "-loglevel", "info", "-ss", from.ToString(CultureInfo.InvariantCulture), "-t", (to - from).ToString(CultureInfo.InvariantCulture),
                     "-i", file, "-vn", "-af", "volumedetect", "-f", "null", "-"
                 })
            psi.ArgumentList.Add(a);
        using Process proc = Process.Start(psi)!;
        string err = proc.StandardError.ReadToEnd();
        proc.StandardOutput.ReadToEnd();
        proc.WaitForExit();
        Match m = Regex.Match(err, @"mean_volume:\s*(-?[\d.]+|-inf)\s*dB");
        m.Success.Should().BeTrue(err);
        return m.Groups[1].Value == "-inf" ? -91 : double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
    }

    internal static double PowerSumDb(params double[] levelsDb) => 10 * Math.Log10(levelsDb.Sum(l => Math.Pow(10, l / 10)));

    internal static double Seconds(string file)
    {
        ProcessStartInfo psi = new("ffprobe") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string a in new[] { "-v", "error", "-show_entries", "format=duration", "-of", "default=noprint_wrappers=1:nokey=1", file })
            psi.ArgumentList.Add(a);
        using Process p = Process.Start(psi)!;
        string text = p.StandardOutput.ReadToEnd().Trim();
        p.WaitForExit();
        return double.Parse(text, CultureInfo.InvariantCulture);
    }

    internal static string Sine(string path, int frequency, double seconds, string extra = "volume=12dB")
    {
        Ffmpeg("-f", "lavfi", "-i", $"sine=frequency={frequency}:sample_rate=48000:duration={seconds.ToString(CultureInfo.InvariantCulture)},{extra}", "-c:a", "pcm_s16le", "-y", path);
        return path;
    }

    internal static string Film(string path, int width, int height, double seconds, string audioSource)
    {
        Ffmpeg("-f", "lavfi", "-i", $"color=c=0x404040:s={width}x{height}:r=30:d={seconds.ToString(CultureInfo.InvariantCulture)}", "-f", "lavfi", "-i", audioSource,
            "-c:v", "libx264", "-pix_fmt", "yuv420p", "-c:a", "aac", "-shortest", "-y", path);
        return path;
    }
}

internal sealed record VoiceFamilyDelivered(int Channels, string Layout, double Lufs, double TruePeak)
{
    internal static string AudioSource(string kind, double seconds = 6) => kind switch
    {
        "mono" => $"sine=frequency=300:sample_rate=48000:duration={seconds},volume=0.25,aformat=channel_layouts=mono",
        "stereo" => $"sine=frequency=300:sample_rate=48000:duration={seconds},volume=0.25,pan=stereo|c0=c0|c1=0.5*c0",
        "dualmono" => $"sine=frequency=300:sample_rate=48000:duration={seconds},volume=0.25,pan=stereo|c0=c0|c1=c0",
        "surround" => $"sine=frequency=300:sample_rate=48000:duration={seconds},volume=0.25,pan=5.1|FL=c0|FR=0.5*c0|FC=0.7*c0|LFE=0*c0|BL=0.3*c0|BR=0.3*c0",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    internal static int ChannelsOf(string kind) => kind switch { "mono" => 1, "surround" => 6, _ => 2 };

    internal static string MakeSource(string path, string kind)
    {
        MediaOverlayParityRealFfmpegTests.Ffmpeg(
        [
            "-f", "lavfi", "-i", "color=c=0xc03020:s=320x180:r=30:d=6", "-f", "lavfi", "-i", AudioSource(kind),
            "-c:v", "libx264", "-pix_fmt", "yuv420p", "-g", "15", "-c:a", "aac", "-b:a", "256k", "-shortest", "-y", path
        ]);
        return path;
    }

    internal static VoiceFamilyDelivered Probe(string file)
    {
        string[] parts = Run("ffprobe", ["-v", "error", "-select_streams", "a:0", "-show_entries", "stream=channels,channel_layout", "-of", "csv=p=0", file]).Trim().Split(',');
        string err = Run("ffmpeg", ["-hide_banner", "-nostdin", "-i", file, "-vn", "-af", "loudnorm=print_format=json", "-f", "null", "-"], stderr: true);
        ReelBolt.WorkflowEngine.Services.Video.TimelineRender.LoudnessMeasurement m = ReelBolt.WorkflowEngine.Services.Video.TimelineRender.AudioMixBuilder.ParseLoudnorm(err)!;
        return new VoiceFamilyDelivered(int.Parse(parts[0], CultureInfo.InvariantCulture), parts.Length > 1 ? parts[1] : "", m.InputIntegratedLufs, m.InputTruePeakDbtp);
    }

    private static string Run(string exe, IEnumerable<string> args, bool stderr = false)
    {
        ProcessStartInfo psi = new(exe) { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string a in args) psi.ArgumentList.Add(a);
        using Process p = Process.Start(psi)!;
        string o = p.StandardOutput.ReadToEnd();
        string e = p.StandardError.ReadToEnd();
        p.WaitForExit();
        p.ExitCode.Should().Be(0, e);
        return stderr ? e : o;
    }
}
