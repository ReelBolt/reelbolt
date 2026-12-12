using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using ReelBolt.Engine.Host.Rpc;
using Xunit;

namespace ReelBolt.Engine.Host.Tests.Rpc;

public sealed class BinaryTests
{
    private static Process Start(params string[] arguments)
    {
        var info = new ProcessStartInfo(Environment.ProcessPath!)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        info.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "reelbolt-engine.dll"));
        foreach (var argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        return Process.Start(info)!;
    }

    [Fact]
    public async Task The_built_binary_initializes_and_shuts_down_over_real_stdio()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var process = Start("rpc");
        var stdin = process.StandardInput.BaseStream;
        var stdout = process.StandardOutput.BaseStream;

        await Send(stdin, new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "initialize", ["params"] = RpcHarness.InitializeParams() }, timeout.Token);
        var initialized = JsonNode.Parse((await RpcFraming.ReadMessageAsync(stdout, RpcFraming.DefaultMaxMessageBytes, timeout.Token))!)!;
        await Send(stdin, new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 2, ["method"] = "shutdown" }, timeout.Token);
        var shutdown = JsonNode.Parse((await RpcFraming.ReadMessageAsync(stdout, RpcFraming.DefaultMaxMessageBytes, timeout.Token))!)!;
        await process.WaitForExitAsync(timeout.Token);

        initialized["result"]!["protocolVersion"]!.GetValue<int>().Should().Be(1);
        shutdown["id"]!.GetValue<int>().Should().Be(2);
        process.ExitCode.Should().Be(0);
    }

    [FfmpegFact]
    public async Task The_built_binary_probes_and_analyses_a_clip_over_real_stdio()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var clip = RpcFixtures.MakeClip("clip.mp4", "320x180", 2, withAudio: true);
        using var process = Start("rpc");
        var stdin = process.StandardInput.BaseStream;
        var stdout = process.StandardOutput.BaseStream;

        async Task<JsonNode> Call(int id, string method, JsonNode? parameters)
        {
            await Send(stdin, new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = parameters }, timeout.Token);
            return JsonNode.Parse((await RpcFraming.ReadMessageAsync(stdout, RpcFraming.DefaultMaxMessageBytes, timeout.Token))!)!;
        }

        var initialized = await Call(1, "initialize", RpcHarness.InitializeParams());
        var probed = await Call(2, "media.probe", new JsonObject { ["path"] = clip });
        var analysed = await Call(3, "analysis.run", new JsonObject { ["path"] = clip, ["passes"] = new JsonArray("silence", "shots") });
        var refused = await Call(4, "media.probe", new JsonObject { ["path"] = "relative.mp4" });
        await Call(5, "shutdown", null);
        await process.WaitForExitAsync(timeout.Token);

        initialized["result"]!["capabilities"]!.AsArray().Select(c => c!.GetValue<string>()).Should().Contain(["media.probe", "analysis.run"]);
        probed["result"]!["width"]!.GetValue<int>().Should().Be(320);
        analysed["result"]!["passes"]!["shots"]!["ok"]!.GetValue<bool>().Should().BeTrue();
        refused["error"]!["data"]!["code"]!.GetValue<string>().Should().Be("ENGINE_INVALID_PARAMS");
        process.ExitCode.Should().Be(0);
    }

    [Fact]
    public async Task Doctor_prints_a_json_report_and_reports_missing_ffmpeg_without_throwing()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var process = Start("doctor", "--ffmpeg", "/nonexistent/ffmpeg", "--ffprobe", "/nonexistent/ffprobe");

        var output = await process.StandardOutput.ReadToEndAsync(timeout.Token);
        await process.WaitForExitAsync(timeout.Token);

        var report = JsonNode.Parse(output)!;
        report["protocolVersion"]!.GetValue<int>().Should().Be(1);
        report["ffmpeg"]!["found"]!.GetValue<bool>().Should().BeFalse();
        report["ffprobe"]!["found"]!.GetValue<bool>().Should().BeFalse();
        report["filters"]!["zscale"]!.GetValue<bool>().Should().BeFalse();
        process.ExitCode.Should().NotBe(0);
    }

    private static Task Send(Stream stream, JsonObject message, CancellationToken token) =>
        RpcFraming.WriteMessageAsync(stream, Encoding.UTF8.GetBytes(message.ToJsonString()), token);

    [Fact]
    public async Task A_framing_error_ends_the_binary_with_a_non_zero_exit_code()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var process = Start("rpc");

        await process.StandardInput.BaseStream.WriteAsync("no header here\r\n\r\n"u8.ToArray(), timeout.Token);
        await process.StandardInput.BaseStream.FlushAsync(timeout.Token);
        await process.WaitForExitAsync(timeout.Token);

        process.ExitCode.Should().NotBe(0);
    }
}
