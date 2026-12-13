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
        if (OperatingSystem.IsWindows())
        {
            var created = Path.Combine(Root.Value, Guid.NewGuid().ToString("N"));
            ReelBolt.Engine.Local.PrivateDirectory.CreateOwnerOnly(created);
            return created;
        }

        var path = NewDirectory();
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    public static string NewDirectory()
    {
        var path = Path.Combine(Root.Value, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }


    public static IEnumerable<(string Pid, string CommandLine)> CommandLines()
    {
        if (OperatingSystem.IsWindows())
        {
            return WindowsCommandLines(null);
        }

        return Directory.EnumerateDirectories("/proc").Where(d => int.TryParse(Path.GetFileName(d), out _)).Select(d =>
        {
            try
            {
                return (Path.GetFileName(d), File.ReadAllText(Path.Combine(d, "cmdline")).Replace('\0', ' '));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return (Path.GetFileName(d), string.Empty);
            }
        });
    }

    public static int ChildFfmpegCount(string clip)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        var count = int.MaxValue;
        while (DateTime.UtcNow < deadline)
        {
            count = CommandLines().Count(p => p.CommandLine.Contains(Path.GetFileName(clip), StringComparison.Ordinal));
            if (count == 0)
            {
                break;
            }

            Thread.Sleep(100);
        }

        return count;
    }

    public static string DescribeFfmpegProcesses() => string.Join("\n", CommandLines().Select(p => p.CommandLine).Where(c => c.Contains("ffmpeg", StringComparison.Ordinal)).Select(c => c.Length > 300 ? c[..300] : c));

    public static string DescribeProcessesMentioning(string part) => string.Join("\n", CommandLines().Where(p => p.CommandLine.Contains(part, StringComparison.Ordinal)).Select(p => $"{p.Pid}: {(p.CommandLine.Length > 400 ? p.CommandLine[..400] : p.CommandLine)}"));

    public static bool WaitForProcess(string commandLinePart, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            var lines = OperatingSystem.IsWindows() ? WindowsCommandLines("ffmpeg.exe") : CommandLines();
            if (lines.Any(p => p.CommandLine.Contains(commandLinePart, StringComparison.Ordinal)))
            {
                return true;
            }

            Thread.Sleep(50);
        }

        return false;
    }

    private static IEnumerable<(string Pid, string CommandLine)> WindowsCommandLines(string? processName)
    {
        var info = new ProcessStartInfo("powershell.exe") { RedirectStandardOutput = true, RedirectStandardError = true };
        var filter = processName is null ? string.Empty : $" -Filter \"Name = '{processName}'\"";
        info.ArgumentList.Add("-NoProfile");
        info.ArgumentList.Add("-NonInteractive");
        info.ArgumentList.Add("-Command");
        info.ArgumentList.Add("Get-CimInstance Win32_Process" + filter + " | Where-Object { $_.CommandLine } | ForEach-Object { '' + $_.ProcessId + ' ' + ($_.CommandLine -replace '\\r|\\n', ' ') }");
        using var process = Process.Start(info)!;
        var text = process.StandardOutput.ReadToEnd();
        process.StandardError.ReadToEnd();
        process.WaitForExit();
        var lines = new List<(string, string)>();
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = line.TrimEnd('\r');
            var space = trimmed.IndexOf(' ');
            if (space > 0)
            {
                lines.Add((trimmed[..space], trimmed[(space + 1)..]));
            }
        }

        return lines;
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
