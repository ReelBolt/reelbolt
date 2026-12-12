using Xunit;

namespace ReelBolt.Engine.Local.Tests;

public sealed class SymlinkFactAttribute : FactAttribute
{
    public SymlinkFactAttribute()
    {
        var directory = Path.Combine(Path.GetTempPath(), "reelbolt-symlink-probe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var target = Path.Combine(directory, "target");
            File.WriteAllText(target, "x");
            File.CreateSymbolicLink(Path.Combine(directory, "link"), target);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            Skip = "Symbolic links cannot be created on this host.";
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}

public sealed class ToolFactAttribute : FactAttribute
{
    public ToolFactAttribute(params string[] tools)
    {
        var missing = tools.Where(tool => !OnPath(tool)).ToList();
        if (missing.Count > 0)
        {
            Skip = $"Not on PATH: {string.Join(", ", missing)}.";
        }
    }

    private static bool OnPath(string tool) =>
        (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Any(dir => File.Exists(Path.Combine(dir, tool)) || File.Exists(Path.Combine(dir, tool + ".exe")));
}

public sealed class FifoFactAttribute : FactAttribute
{
    public FifoFactAttribute()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            Skip = "FIFOs are only checked on Linux and macOS.";
            return;
        }

        var directory = Path.Combine(Path.GetTempPath(), "reelbolt-fifo-probe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using var process = System.Diagnostics.Process.Start("mkfifo", Path.Combine(directory, "pipe"));
            process.WaitForExit();
            if (process.ExitCode != 0)
            {
                Skip = "mkfifo failed on this host.";
            }
        }
        catch (System.ComponentModel.Win32Exception)
        {
            Skip = "mkfifo is not available on this host.";
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}

public sealed class SymlinkTheoryAttribute : TheoryAttribute
{
    public SymlinkTheoryAttribute()
    {
        var skip = new SymlinkFactAttribute().Skip;
        if (skip is not null)
        {
            Skip = skip;
        }
    }
}

public sealed class LinuxOnlyFactAttribute : FactAttribute
{
    public LinuxOnlyFactAttribute()
    {
        if (!OperatingSystem.IsLinux())
        {
            Skip = "Runs on Linux only, where names can differ by case and hold any character but slash.";
        }
    }
}

public sealed class NonWindowsSymlinkTheoryAttribute : TheoryAttribute
{
    public NonWindowsSymlinkTheoryAttribute()
    {
        if (OperatingSystem.IsWindows())
        {
            Skip = "Windows enforces its own reparse limit; see WindowsLinkChainTests.";
            return;
        }

        var skip = new SymlinkFactAttribute().Skip;
        if (skip is not null)
        {
            Skip = skip;
        }
    }
}

public sealed class WindowsSymlinkTheoryAttribute : TheoryAttribute
{
    public WindowsSymlinkTheoryAttribute()
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip = "Runs on Windows only.";
            return;
        }

        var skip = new SymlinkFactAttribute().Skip;
        if (skip is not null)
        {
            Skip = skip;
        }
    }
}

public sealed class WindowsSymlinkFactAttribute : FactAttribute
{
    public WindowsSymlinkFactAttribute()
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip = "Runs on Windows only.";
            return;
        }

        var skip = new SymlinkFactAttribute().Skip;
        if (skip is not null)
        {
            Skip = skip;
        }
    }
}

public sealed class WindowsOnlyFactAttribute : FactAttribute
{
    public WindowsOnlyFactAttribute()
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip = "Runs on Windows only.";
        }
    }
}
