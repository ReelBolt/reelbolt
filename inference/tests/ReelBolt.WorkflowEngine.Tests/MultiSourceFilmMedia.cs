#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using ReelBolt.WorkflowEngine.Tests.Video.Parity;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>
/// Real-ffmpeg fixtures and measurements for the multi-source family: films made of colour blocks, each with its own tone, and probes that read a
/// delivered film back (channels, length, picture colour at a time, sound level of a window).
/// </summary>
internal static class MultiSourceFilmMedia
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    internal const int Width = 320;
    internal const int Height = 180;

    internal static readonly string[] Colours = ["0xd02020", "0x20d020", "0x2030d0", "0xd0d020"];
    internal static readonly (int R, int G, int B)[] ColourRgb = [(0xd0, 0x20, 0x20), (0x20, 0xd0, 0x20), (0x20, 0x30, 0xd0), (0xd0, 0xd0, 0x20)];
    internal static readonly int[] Tones = [330, 660, 990, 1320];

    /// <summary>A scratch directory removed when disposed.</summary>
    internal sealed class Work : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("multi-source-film-").FullName;

        public string File(string name) => System.IO.Path.Combine(Path, name);

        public void Dispose()
        {
            try { Directory.Delete(Path, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>The audio source for a channel kind: a 300 Hz tone laid on mono, stereo, dual mono or 5.1.</summary>
    internal static string AudioSource(string kind, double seconds) => kind switch
    {
        "mono" => $"sine=frequency=300:sample_rate=48000:duration={seconds.ToString(Inv)},volume=0.25,aformat=channel_layouts=mono",
        "stereo" => $"sine=frequency=300:sample_rate=48000:duration={seconds.ToString(Inv)},volume=0.25,pan=stereo|c0=c0|c1=0.5*c0",
        "surround" => $"sine=frequency=300:sample_rate=48000:duration={seconds.ToString(Inv)},volume=0.25,pan=5.1|FL=c0|FR=0.5*c0|FC=0.7*c0|LFE=0*c0|BL=0.3*c0|BR=0.3*c0",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    /// <summary>One colour for the whole picture and a tone track of the given channel kind.</summary>
    internal static string SingleColourFilm(string path, string kind, double seconds)
    {
        MediaOverlayParityRealFfmpegTests.Ffmpeg(
        [
            "-f", "lavfi", "-i", $"color=c=0xc03020:s={Width}x{Height}:r=30:d={seconds.ToString(Inv)}",
            "-f", "lavfi", "-i", AudioSource(kind, seconds),
            "-c:v", "libx264", "-pix_fmt", "yuv420p", "-g", "15", "-c:a", "aac", "-b:a", "256k", "-shortest", "-y", path
        ]);
        return path;
    }

    /// <summary>A stereo film of <paramref name="blocks"/> blocks of <paramref name="blockSeconds"/> each: red, green, blue, yellow, each on its own tone.</summary>
    internal static string BlockFilm(string path, int blocks, double blockSeconds, int width = Width, int height = Height, int firstBlock = 0)
    {
        List<string> args = [];
        for (int i = 0; i < blocks; i++) args.AddRange(["-f", "lavfi", "-i", $"color=c={Colours[(firstBlock + i) % 4]}:s={width}x{height}:r=30:d={blockSeconds.ToString(Inv)}"]);
        for (int i = 0; i < blocks; i++) args.AddRange(["-f", "lavfi", "-i", $"sine=frequency={Tones[(firstBlock + i) % 4]}:sample_rate=48000:duration={blockSeconds.ToString(Inv)}"]);
        string video = string.Concat(Enumerable.Range(0, blocks).Select(i => $"[{i}:v]"));
        string audio = string.Concat(Enumerable.Range(0, blocks).Select(i => $"[{blocks + i}:a]"));
        args.AddRange(["-filter_complex", $"{video}concat=n={blocks}:v=1:a=0[v];{audio}concat=n={blocks}:v=0:a=1,aformat=channel_layouts=stereo[a]",
            "-map", "[v]", "-map", "[a]", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-g", "15", "-c:a", "aac", "-b:a", "192k", "-y", path]);
        MediaOverlayParityRealFfmpegTests.Ffmpeg(args.ToArray());
        return path;
    }

    internal static string Run(string exe, IEnumerable<string> args)
    {
        ProcessStartInfo psi = new(exe) { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string a in args) psi.ArgumentList.Add(a);
        using Process p = Process.Start(psi)!;
        string stdout = p.StandardOutput.ReadToEnd();
        string stderr = p.StandardError.ReadToEnd();
        p.WaitForExit();
        return exe == "ffmpeg" ? stderr : stdout;
    }

    /// <summary>What the ffmpeg on PATH answers to <c>-filters</c>, the list the planner probes for drawtext, xfade and the rest.</summary>
    internal static string FilterList()
    {
        ProcessStartInfo psi = new("ffmpeg") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string a in new[] { "-hide_banner", "-filters" }) psi.ArgumentList.Add(a);
        using Process p = Process.Start(psi)!;
        string stdout = p.StandardOutput.ReadToEnd();
        p.StandardError.ReadToEnd();
        p.WaitForExit();
        return stdout;
    }

    /// <summary>The container length in seconds.</summary>
    internal static double Length(string file) =>
        double.Parse(Run("ffprobe", ["-v", "error", "-show_entries", "format=duration", "-of", "default=nw=1:nk=1", file]).Trim(), Inv);

    /// <summary>The picture stream's own length in seconds.</summary>
    internal static double VideoLength(string file) =>
        double.Parse(Run("ffprobe", ["-v", "error", "-select_streams", "v:0", "-show_entries", "stream=duration", "-of", "default=nw=1:nk=1", file]).Trim(), Inv);

    /// <summary>The first audio stream's channel count and layout name.</summary>
    internal static (int Channels, string Layout) AudioLayout(string file)
    {
        string[] parts = Run("ffprobe", ["-v", "error", "-select_streams", "a:0", "-show_entries", "stream=channels,channel_layout", "-of", "csv=p=0", file]).Trim().Split(',');
        return (int.Parse(parts[0], Inv), parts.Length > 1 ? parts[1] : string.Empty);
    }

    /// <summary>The picture's width and height.</summary>
    internal static (int Width, int Height) Size(string file)
    {
        string[] parts = Run("ffprobe", ["-v", "error", "-select_streams", "v:0", "-show_entries", "stream=width,height", "-of", "csv=p=0", file]).Trim().Split(',');
        return (int.Parse(parts[0], Inv), int.Parse(parts[1], Inv));
    }

    /// <summary>The mean volume in dB of one channel over a window (-91 for silence).</summary>
    internal static double ChannelLevel(string file, int channel, double from, double to)
    {
        string err = Run("ffmpeg", ["-hide_banner", "-nostdin", "-loglevel", "info", "-ss", from.ToString(Inv), "-t", (to - from).ToString(Inv),
            "-i", file, "-vn", "-af", $"pan=mono|c0=c{channel},volumedetect", "-f", "null", "-"]);
        return MeanVolume(err);
    }

    /// <summary>The mean volume in dB over a window (-91 for silence).</summary>
    internal static double Level(string file, double from, double to)
    {
        string err = Run("ffmpeg", ["-hide_banner", "-nostdin", "-loglevel", "info", "-ss", from.ToString(Inv), "-t", (to - from).ToString(Inv),
            "-i", file, "-vn", "-af", "volumedetect", "-f", "null", "-"]);
        return MeanVolume(err);
    }

    private static double MeanVolume(string err)
    {
        Match m = Regex.Match(err, @"mean_volume:\s*(-?[\d.]+|-inf)\s*dB");
        return !m.Success || m.Groups[1].Value == "-inf" ? -91 : double.Parse(m.Groups[1].Value, Inv);
    }

    /// <summary>The mean colour of the whole frame at a time.</summary>
    internal static (int R, int G, int B) FrameMean(string file, double t) => PatchMean(file, t, 0, 0, 0, 0);

    /// <summary>The mean colour of a patch of the frame at a time; a zero size takes the whole frame.</summary>
    internal static (int R, int G, int B) PatchMean(string file, double t, int x, int y, int w, int h)
    {
        string crop = w > 0 && h > 0 ? $"crop={w}:{h}:{x}:{y}," : string.Empty;
        ProcessStartInfo psi = new("ffmpeg") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string a in new[] { "-hide_banner", "-nostdin", "-loglevel", "error", "-ss", t.ToString(Inv), "-i", file, "-frames:v", "1",
            "-vf", crop + "scale=1:1:flags=area,format=rgb24", "-f", "rawvideo", "-" }) psi.ArgumentList.Add(a);
        using Process p = Process.Start(psi)!;
        using MemoryStream bytes = new();
        p.StandardOutput.BaseStream.CopyTo(bytes);
        p.StandardError.ReadToEnd();
        p.WaitForExit();
        byte[] b = bytes.ToArray();
        return b.Length == 3 ? (b[0], b[1], b[2]) : (0, 0, 0);
    }

    /// <summary>The index of the block colour nearest to a measured colour, or -1 when none is within the tolerance.</summary>
    internal static int NearestBlock(int blockCount, (int R, int G, int B) mean, int tolerance = 40)
    {
        int best = -1;
        int bestDistance = int.MaxValue;
        for (int i = 0; i < blockCount; i++)
        {
            (int r, int g, int b) = ColourRgb[i];
            int distance = Math.Max(Math.Abs(mean.R - r), Math.Max(Math.Abs(mean.G - g), Math.Abs(mean.B - b)));
            if (distance < bestDistance) { best = i; bestDistance = distance; }
        }

        return bestDistance <= tolerance ? best : -1;
    }
}
