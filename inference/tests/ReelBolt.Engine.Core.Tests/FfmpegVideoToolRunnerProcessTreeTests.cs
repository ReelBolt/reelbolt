using System.Diagnostics;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using ReelBolt.WorkflowEngine.Services.Video;
using Xunit;

namespace ReelBolt.Engine.Core.Tests;

public sealed class FfmpegVideoToolRunnerProcessTreeTests
{
    private sealed class WindowsFactAttribute : FactAttribute
    {
        public WindowsFactAttribute()
        {
            if (!OperatingSystem.IsWindows())
            {
                Skip = "Runs only on Windows.";
            }
        }
    }

    private sealed class NotWindowsFactAttribute : FactAttribute
    {
        public NotWindowsFactAttribute()
        {
            if (OperatingSystem.IsWindows())
            {
                Skip = "A job object exists on Windows only.";
            }
        }
    }

    private static async Task<bool> SeenWhileAsync(Task run, string childName)
    {
        var seen = false;
        while (!run.IsCompleted)
        {
            var running = Process.GetProcessesByName(childName);
            seen |= running.Length > 0;
            foreach (var process in running)
            {
                process.Dispose();
            }

            await Task.Delay(20);
        }

        return seen;
    }

    private static (string Tool, string ChildName) FakeTool(Func<string, string> script)
    {
        var childName = $"hung-{Guid.NewGuid():N}";
        var childExe = Path.Combine(Path.GetTempPath(), childName + ".exe");
        File.Copy(Path.Combine(Environment.SystemDirectory, "PING.EXE"), childExe);
        var tool = Path.Combine(Path.GetTempPath(), $"fake-tool-{Guid.NewGuid():N}.cmd");
        File.WriteAllText(tool, "@echo off\r\n" + script(childExe) + "\r\n");
        return (tool, childName);
    }

    private static FfmpegVideoToolRunner RunnerFor(string tool) =>
        new(new VideoEditingOptions { FfmpegPath = tool }, NullLogger<FfmpegVideoToolRunner>.Instance);

    private static async Task<bool> GoneAsync(string childName)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (Process.GetProcessesByName(childName).Length > 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(100);
        }

        return Process.GetProcessesByName(childName).Length == 0;
    }

    private sealed class CapturingLogger : Microsoft.Extensions.Logging.ILogger<FfmpegVideoToolRunner>
    {
        public List<string> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == Microsoft.Extensions.Logging.LogLevel.Warning)
                Warnings.Add(formatter(state, exception));
        }
    }

    [Fact]
    public async Task A_failed_job_assignment_is_logged_by_name_and_the_tool_is_still_killed_at_the_timeout()
    {
        var logger = new CapturingLogger();
        var runner = new FfmpegVideoToolRunner(
            new VideoEditingOptions { FfmpegPath = OperatingSystem.IsWindows() ? Path.Combine(Environment.SystemDirectory, "PING.EXE") : "/bin/sleep" },
            logger,
            (Process _, out string? reason) =>
            {
                reason = "AssignProcessToJobObject failed (Win32 error 5)";
                return null;
            });

        var result = await runner.RunFfmpegAsync(OperatingSystem.IsWindows() ? ["-n", "30", "127.0.0.1"] : ["30"], TimeSpan.FromSeconds(1), CancellationToken.None);

        logger.Warnings.Should().Contain(w => w.Contains("tree-kill=fallback") && w.Contains("AssignProcessToJobObject failed (Win32 error 5)"));
        result.TimedOut.Should().BeTrue();
    }

    [NotWindowsFact]
    public void A_job_is_not_made_off_windows()
    {
        using var process = Process.Start("sleep", "1")!;

        ProcessTreeJob.Attach(process).Should().BeNull();
        process.Kill();
    }

    [WindowsFact]
    public async Task A_hung_tool_is_killed_at_the_timeout_with_its_child()
    {
        var (tool, childName) = FakeTool(child => $"\"{child}\" -n 120 127.0.0.1 >nul 2>&1");

        var result = await RunnerFor(tool).RunFfmpegAsync(["-version"], TimeSpan.FromSeconds(2), CancellationToken.None);

        result.TimedOut.Should().BeTrue();
        (await GoneAsync(childName)).Should().BeTrue();
    }

    [WindowsFact]
    public async Task A_grandchild_that_outlives_its_exited_parent_dies_with_the_run()
    {
        var (tool, childName) = FakeTool(child => $"start \"\" /B \"{child}\" -n 120 127.0.0.1 >nul 2>&1\r\nping -n 3 127.0.0.1 >nul");

        var run = RunnerFor(tool).RunFfmpegAsync(["-version"], TimeSpan.FromSeconds(20), CancellationToken.None);
        var seen = await SeenWhileAsync(run, childName);
        var result = await run;

        seen.Should().BeTrue("the grandchild must have started before it is checked for being killed");
        result.TimedOut.Should().BeFalse();
        (await GoneAsync(childName)).Should().BeTrue();
    }

    [WindowsFact]
    public async Task A_cancelled_run_kills_the_whole_tree()
    {
        var (tool, childName) = FakeTool(child => $"\"{child}\" -n 120 127.0.0.1 >nul 2>&1");
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(2));

        var run = () => RunnerFor(tool).RunFfmpegAsync(["-version"], TimeSpan.FromSeconds(60), cancel.Token);

        await run.Should().ThrowAsync<OperationCanceledException>();
        (await GoneAsync(childName)).Should().BeTrue();
    }
}
