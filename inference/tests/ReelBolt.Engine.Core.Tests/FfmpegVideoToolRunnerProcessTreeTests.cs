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

    [Fact]
    public void A_job_is_not_made_off_windows()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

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
        var (tool, childName) = FakeTool(child => $"start \"\" /B \"{child}\" -n 120 127.0.0.1 >nul 2>&1");

        var result = await RunnerFor(tool).RunFfmpegAsync(["-version"], TimeSpan.FromSeconds(20), CancellationToken.None);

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
