using System.Diagnostics;
using Xunit;

namespace ReelBolt.Engine.Host.Tests.Rpc;

internal static class RpcFixtures
{
    private static readonly Lazy<string> Root = new(() =>
    {
        var root = Directory.CreateTempSubdirectory("engine-rpc-").FullName;
        Directory.CreateDirectory(Path.Combine(root, "scratch"));
        Directory.CreateDirectory(Path.Combine(root, "fonts"));
        File.WriteAllText(Path.Combine(root, "fonts", "a.ttf"), "font");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            File.SetUnixFileMode(Path.Combine(root, "scratch"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            File.SetUnixFileMode(Path.Combine(root, "fonts"), (UnixFileMode)0x1ED);
            File.SetUnixFileMode(Path.Combine(root, "fonts", "a.ttf"), (UnixFileMode)0x1A4);
        }

        return root;
    });

    public static string ScratchRoot => Path.Combine(Root.Value, "scratch");

    public static string FontsDir => Path.Combine(Root.Value, "fonts");

    public static string FontFile => Path.Combine(Root.Value, "fonts", "a.ttf");

    public static string NewScratchRoot()
    {
        var path = NewDirectory();
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        return path;
    }

    public static string NewDirectory()
    {
        var path = Path.Combine(Root.Value, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }


    public static int ChildFfmpegCount(string clip)
    {
        if (OperatingSystem.IsWindows())
        {
            return 0;
        }

        var deadline = DateTime.UtcNow.AddSeconds(5);
        var count = int.MaxValue;
        while (DateTime.UtcNow < deadline)
        {
            count = Directory.EnumerateDirectories("/proc")
                .Where(d => int.TryParse(Path.GetFileName(d), out _))
                .Count(d =>
                {
                    try
                    {
                        return File.ReadAllText(Path.Combine(d, "cmdline")).Contains(Path.GetFileName(clip), StringComparison.Ordinal);
                    }
                    catch (IOException)
                    {
                        return false;
                    }
                    catch (UnauthorizedAccessException)
                    {
                        return false;
                    }
                });
            if (count == 0)
            {
                break;
            }

            Thread.Sleep(100);
        }

        return count;
    }

    public static string DescribeFfmpegProcesses() => string.Join("\n", Directory.EnumerateDirectories("/proc").Where(d => int.TryParse(Path.GetFileName(d), out _)).Select(d =>
    {
        try
        {
            return File.ReadAllText(Path.Combine(d, "cmdline")).Replace('\0', ' ');
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return string.Empty;
        }
    }).Where(c => c.Contains("ffmpeg", StringComparison.Ordinal)).Select(c => c.Length > 300 ? c[..300] : c));

    public static string DescribeProcessesMentioning(string part) => string.Join("\n", Directory.EnumerateDirectories("/proc").Where(d => int.TryParse(Path.GetFileName(d), out _)).Select(d =>
    {
        try
        {
            var line = File.ReadAllText(Path.Combine(d, "cmdline")).Replace('\0', ' ');
            return line.Contains(part, StringComparison.Ordinal) ? $"{Path.GetFileName(d)}: {(line.Length > 400 ? line[..400] : line)}" : string.Empty;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return string.Empty;
        }
    }).Where(c => c.Length > 0));

    public static bool WaitForProcess(string commandLinePart, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (Directory.EnumerateDirectories("/proc").Where(d => int.TryParse(Path.GetFileName(d), out _)).Any(d =>
            {
                try
                {
                    return File.ReadAllText(Path.Combine(d, "cmdline")).Contains(commandLinePart, StringComparison.Ordinal);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    return false;
                }
            }))
            {
                return true;
            }

            Thread.Sleep(50);
        }

        return false;
    }

    public static string? ToolOnPath(string name)
    {
        var separator = OperatingSystem.IsWindows() ? ';' : ':';
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(separator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(directory, OperatingSystem.IsWindows() ? name + ".exe" : name);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    public static string MakeClip(string name, string size, double seconds, bool withAudio)
    {
        var path = Path.Combine(NewDirectory(), name);
        var info = new ProcessStartInfo(ToolOnPath("ffmpeg")!) { RedirectStandardError = true, RedirectStandardOutput = true };
        string[] args =
        [
            "-y", "-v", "error",
            "-f", "lavfi", "-i", $"testsrc2=s={size}:r=25:d={seconds.ToString(System.Globalization.CultureInfo.InvariantCulture)}",
            .. withAudio
                ? new[] { "-f", "lavfi", "-i", $"sine=frequency=440:duration={seconds.ToString(System.Globalization.CultureInfo.InvariantCulture)}:sample_rate=44100", "-c:a", "aac", "-ac", "1" }
                : [],
            "-c:v", "libx264", "-pix_fmt", "yuv420p", "-preset", "ultrafast", path,
        ];
        foreach (var arg in args)
        {
            info.ArgumentList.Add(arg);
        }

        using var process = Process.Start(info)!;
        process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
        return path;
    }

    /// <summary>A black clip with a static bright-green rectangle — the chroma tracker's plate.</summary>
    public static string MakePlateClip(string name, double seconds)
    {
        var path = Path.Combine(NewDirectory(), name);
        string duration = seconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        RunFfmpeg(
            "-y", "-v", "error",
            "-f", "lavfi", "-i", $"color=c=black:s=320x180:r=25:d={duration}",
            "-vf", "drawbox=x=80:y=45:w=160:h=90:color=0x00FF00@1:t=fill",
            "-c:v", "libx264", "-pix_fmt", "yuv420p", "-preset", "ultrafast", path);
        return path;
    }

    /// <summary>A still, textured picture held for the whole clip — a trivial planar-tracking target.</summary>
    public static string MakeStaticClip(string name, double seconds)
    {
        string directory = NewDirectory();
        string still = Path.Combine(directory, "still.png");
        RunFfmpeg("-y", "-v", "error", "-f", "lavfi", "-i", "testsrc2=s=320x180:r=25", "-frames:v", "1", still);
        string path = Path.Combine(directory, name);
        string duration = seconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        RunFfmpeg(
            "-y", "-v", "error",
            "-loop", "1", "-i", still, "-t", duration,
            "-c:v", "libx264", "-pix_fmt", "yuv420p", "-preset", "ultrafast", path);
        return path;
    }

    /// <summary>A still, textured picture with a green plate drawn on it — chroma and feature both have a target.</summary>
    public static string MakeMixedClip(string name, double seconds)
    {
        string directory = NewDirectory();
        string still = Path.Combine(directory, "still.png");
        RunFfmpeg("-y", "-v", "error", "-f", "lavfi", "-i", "testsrc2=s=320x180:r=25", "-frames:v", "1", still);
        string path = Path.Combine(directory, name);
        string duration = seconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        RunFfmpeg(
            "-y", "-v", "error",
            "-loop", "1", "-i", still, "-t", duration,
            "-vf", "drawbox=x=200:y=20:w=100:h=80:color=0x00FF00@1:t=fill",
            "-c:v", "libx264", "-pix_fmt", "yuv420p", "-preset", "ultrafast", path);
        return path;
    }

    private static void RunFfmpeg(params string[] args)
    {
        var info = new ProcessStartInfo(ToolOnPath("ffmpeg")!) { RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (var arg in args)
        {
            info.ArgumentList.Add(arg);
        }

        using var process = Process.Start(info)!;
        process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
    }
}

public sealed class FfmpegFactAttribute : FactAttribute
{
    public FfmpegFactAttribute()
    {
        if (RpcFixtures.ToolOnPath("ffmpeg") is null || RpcFixtures.ToolOnPath("ffprobe") is null)
        {
            Skip = "ffmpeg and ffprobe are not on PATH; this test runs the real binaries.";
        }
    }
}

public sealed class FfmpegUnixFactAttribute : FactAttribute
{
    public FfmpegUnixFactAttribute()
    {
        if (OperatingSystem.IsWindows())
        {
            Skip = "Runs only on Linux and macOS.";
        }
        else if (RpcFixtures.ToolOnPath("ffmpeg") is null || RpcFixtures.ToolOnPath("ffprobe") is null)
        {
            Skip = "ffmpeg and ffprobe are not on PATH; this test runs the real binaries.";
        }
    }
}
