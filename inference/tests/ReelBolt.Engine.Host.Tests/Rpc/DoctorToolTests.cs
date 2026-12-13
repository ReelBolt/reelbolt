using System.Diagnostics;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using ReelBolt.Engine.Host.Rpc;
using Xunit;

namespace ReelBolt.Engine.Host.Tests.Rpc;

public sealed class DoctorToolTests
{
    private static string Script(string body)
    {
        var path = Path.Combine(Path.GetTempPath(), $"fake-tool-{Guid.NewGuid():N}.sh");
        File.WriteAllText(path, "#!/bin/sh\n" + body + "\n");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        return path;
    }

    [Fact]
    public async Task A_hung_tool_is_killed_with_its_children_and_reported_as_not_found()
    {
        if (OperatingSystem.IsWindows())
        {
            await A_hung_tool_is_killed_with_its_children_and_reported_as_not_found_on_windows();
            return;
        }

        var pidFile = Path.Combine(Path.GetTempPath(), $"fake-tool-{Guid.NewGuid():N}.pid");
        var tool = Script($"sleep 120 &\necho $! > {pidFile}\nwait");
        var output = new StringWriter();

        var exit = await DoctorCommand.RunAsync(["--ffmpeg", tool, "--ffprobe", tool], output, CancellationToken.None, TimeSpan.FromSeconds(1));

        exit.Should().Be(1);
        JsonNode.Parse(output.ToString())!["ffmpeg"]!["found"]!.GetValue<bool>().Should().BeFalse();
        var childPid = int.Parse((await File.ReadAllTextAsync(pidFile)).Trim());
        try
        {
            using var child = Process.GetProcessById(childPid);
            child.WaitForExit(5000).Should().BeTrue();
        }
        catch (ArgumentException)
        {
        }
    }

    [Fact]
    public async Task Tool_output_over_the_cap_is_refused()
    {
        if (OperatingSystem.IsWindows())
        {
            await Tool_output_over_the_cap_is_refused_on_windows();
            return;
        }

        var tool = Script("exec yes");
        var output = new StringWriter();

        var exit = await DoctorCommand.RunAsync(["--ffmpeg", tool, "--ffprobe", tool], output, CancellationToken.None, TimeSpan.FromSeconds(30));

        exit.Should().Be(1);
        JsonNode.Parse(output.ToString())!["ffmpeg"]!["found"]!.GetValue<bool>().Should().BeFalse();
    }

    [WindowsOnlyFact]
    public async Task A_silent_hung_tool_is_killed_on_windows()
    {
        var tool = Path.Combine(Path.GetTempPath(), $"fake-tool-{Guid.NewGuid():N}.cmd");
        File.WriteAllText(tool, "@echo off\r\nping -n 60 127.0.0.1 >nul\r\n");
        var output = new StringWriter();
        var started = Stopwatch.StartNew();

        var exit = await DoctorCommand.RunAsync(["--ffmpeg", tool, "--ffprobe", tool], output, CancellationToken.None, TimeSpan.FromSeconds(1));

        exit.Should().Be(1);
        started.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(30));
        JsonNode.Parse(output.ToString())!["ffmpeg"]!["found"]!.GetValue<bool>().Should().BeFalse();
    }

    private static async Task A_hung_tool_is_killed_with_its_children_and_reported_as_not_found_on_windows()
    {
        var childName = $"hung-{Guid.NewGuid():N}";
        var childExe = Path.Combine(Path.GetTempPath(), childName + ".exe");
        File.Copy(Path.Combine(Environment.SystemDirectory, "PING.EXE"), childExe);
        var tool = Path.Combine(Path.GetTempPath(), $"fake-tool-{Guid.NewGuid():N}.cmd");
        File.WriteAllText(tool, $"@echo off\r\n\"{childExe}\" -n 120 127.0.0.1 >nul\r\n");
        var output = new StringWriter();

        var exit = await DoctorCommand.RunAsync(["--ffmpeg", tool, "--ffprobe", tool], output, CancellationToken.None, TimeSpan.FromSeconds(2));

        exit.Should().Be(1);
        JsonNode.Parse(output.ToString())!["ffmpeg"]!["found"]!.GetValue<bool>().Should().BeFalse();
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (Process.GetProcessesByName(childName).Length > 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(100);
        }

        Process.GetProcessesByName(childName).Should().BeEmpty();
    }

    [WindowsOnlyFact]
    public async Task A_grandchild_whose_parent_already_exited_is_killed_with_the_hung_tool_on_windows()
    {
        var childName = $"orphan-{Guid.NewGuid():N}";
        var childExe = Path.Combine(Path.GetTempPath(), childName + ".exe");
        File.Copy(Path.Combine(Environment.SystemDirectory, "PING.EXE"), childExe);
        var tool = Path.Combine(Path.GetTempPath(), $"fake-tool-{Guid.NewGuid():N}.cmd");
        File.WriteAllText(tool, $"@echo off\r\nstart \"\" /B \"{childExe}\" -n 120 127.0.0.1\r\n");
        var output = new StringWriter();

        var run = DoctorCommand.RunAsync(["--ffmpeg", tool, "--ffprobe", tool], output, CancellationToken.None, TimeSpan.FromSeconds(2));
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

        var exit = await run;

        seen.Should().BeTrue("the grandchild must have started before it is checked for being killed");
        exit.Should().Be(1);
        JsonNode.Parse(output.ToString())!["ffmpeg"]!["found"]!.GetValue<bool>().Should().BeFalse();
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (Process.GetProcessesByName(childName).Length > 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(100);
        }

        Process.GetProcessesByName(childName).Should().BeEmpty();
    }

    private static async Task Tool_output_over_the_cap_is_refused_on_windows()
    {
        var tool = Path.Combine(Path.GetTempPath(), $"fake-tool-{Guid.NewGuid():N}.cmd");
        File.WriteAllText(tool, "@echo off\r\n:loop\r\necho yyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyy\r\ngoto loop\r\n");
        var output = new StringWriter();

        var exit = await DoctorCommand.RunAsync(["--ffmpeg", tool, "--ffprobe", tool], output, CancellationToken.None, TimeSpan.FromSeconds(30));

        exit.Should().Be(1);
        JsonNode.Parse(output.ToString())!["ffmpeg"]!["found"]!.GetValue<bool>().Should().BeFalse();
    }
}
