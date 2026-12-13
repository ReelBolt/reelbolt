using System.Text.Json.Nodes;
using AwesomeAssertions;
using Xunit;

namespace ReelBolt.Engine.Host.Tests.Rpc;

public sealed class MediaMethodTests
{
    private static async Task<RpcHarness> Initialized()
    {
        var harness = new RpcHarness();
        var response = await harness.CallAsync(0, "initialize", RpcHarness.InitializeParams());
        response["result"].Should().NotBeNull();
        return harness;
    }

    private static string ErrorCode(JsonObject response) => response["error"]!["data"]!["code"]!.GetValue<string>();

    [Theory]
    [InlineData("media.probe")]
    [InlineData("analysis.run")]
    public async Task A_media_method_before_initialize_is_refused_by_name(string method)
    {
        await using var harness = new RpcHarness();

        var response = await harness.CallAsync(1, method, new JsonObject { ["path"] = "/x", ["passes"] = new JsonArray("silence") });

        ErrorCode(response).Should().Be("ENGINE_NOT_INITIALIZED");
    }

    [Fact]
    public async Task A_path_that_is_not_a_plain_absolute_file_is_refused()
    {
        await using var harness = await Initialized();
        var directory = RpcFixtures.NewDirectory();
        var target = Path.Combine(directory, "real.bin");
        File.WriteAllText(target, "x");
        var link = Path.Combine(directory, "link.mp4");
        PlatformFiles.CreateFileLink(link, target);
        var loopA = Path.Combine(directory, "loop-a");
        var loopB = Path.Combine(directory, "loop-b");
        if (!OperatingSystem.IsWindows())
        {
            File.CreateSymbolicLink(loopA, loopB);
            File.CreateSymbolicLink(loopB, loopA);
        }

        var refused = new List<string> { "relative/clip.mp4", directory, link, "/dev/null", Path.Combine(directory, "missing.mp4") };
        if (!OperatingSystem.IsWindows())
        {
            refused.Add(loopA);
        }

        foreach (var path in refused)
        {
            foreach (var method in new[] { "media.probe", "analysis.run" })
            {
                var response = await harness.CallAsync(1, method, new JsonObject { ["path"] = path, ["passes"] = new JsonArray("silence") });

                ErrorCode(response).Should().Be("ENGINE_INVALID_PARAMS", $"{method} {path}");
                response["error"]!["data"]!["field"]!.GetValue<string>().Should().Be("path");
            }
        }
    }

    [Fact]
    public async Task A_missing_or_wrong_typed_path_is_invalid_params()
    {
        await using var harness = await Initialized();

        ErrorCode(await harness.CallAsync(1, "media.probe", new JsonObject())).Should().Be("ENGINE_INVALID_PARAMS");
        ErrorCode(await harness.CallAsync(2, "media.probe", new JsonObject { ["path"] = 5 })).Should().Be("ENGINE_INVALID_PARAMS");
    }

    [FfmpegFact]
    public async Task Probe_describes_a_clip()
    {
        await using var harness = await Initialized();
        var clip = RpcFixtures.MakeClip("clip.mp4", "320x180", 2, withAudio: true);

        var response = await harness.CallAsync(1, "media.probe", new JsonObject { ["path"] = clip });

        var result = response["result"]!;
        result["durationSec"]!.GetValue<double>().Should().BeApproximately(2.0, 0.2);
        result["width"]!.GetValue<int>().Should().Be(320);
        result["height"]!.GetValue<int>().Should().Be(180);
        result["fpsNum"]!.GetValue<int>().Should().Be(25);
        result["videoCodec"]!.GetValue<string>().Should().Be("h264");
        result["audioCodec"]!.GetValue<string>().Should().Be("aac");
    }

    [FfmpegFact]
    public async Task A_playlist_named_like_media_is_not_probed_as_a_playlist()
    {
        await using var harness = await Initialized();
        var directory = RpcFixtures.NewDirectory();
        var playlist = Path.Combine(directory, "list.m3u8");
        File.WriteAllText(playlist, "#EXTM3U\n#EXTINF:1,\nfile:///etc/hostname\n");

        var response = await harness.CallAsync(1, "media.probe", new JsonObject { ["path"] = playlist });

        ErrorCode(response).Should().Be("ENGINE_MEDIA_FAILED");
    }

    [FfmpegFact]
    public async Task Analysis_returns_each_requested_pass_in_the_artifact_shapes()
    {
        await using var harness = await Initialized();
        var clip = RpcFixtures.MakeClip("clip.mp4", "320x180", 3, withAudio: true);

        var response = await harness.CallAsync(1, "analysis.run", new JsonObject
        {
            ["path"] = clip,
            ["passes"] = new JsonArray("silence", "shots", "frameGrid", "events", "chroma", "feature"),
        });

        var passes = response["result"]!["passes"]!.AsObject();
        foreach (var pass in new[] { "silence", "shots", "frameGrid", "events" })
        {
            passes[pass]!["ok"]!.GetValue<bool>().Should().BeTrue($"{pass}: {passes[pass]!.ToJsonString()}");
            passes[pass]!["version"]!.GetValue<string>().Should().NotBeNullOrEmpty();
            passes[pass]!["result"].Should().NotBeNull();
        }

        passes["shots"]!["result"]!["shots"]!.AsArray().Should().NotBeEmpty();
        foreach (var pass in new[] { "chroma", "feature" })
        {
            passes[pass]!["ok"]!.GetValue<bool>().Should().BeFalse();
            passes[pass]!["code"]!.GetValue<string>().Should().Be("PASS_NOT_AVAILABLE");
        }
    }

    [FfmpegFact]
    public async Task A_pass_that_does_not_apply_reports_its_code_and_does_not_fail_the_call()
    {
        await using var harness = await Initialized();
        var clip = RpcFixtures.MakeClip("silent.mp4", "320x180", 2, withAudio: false);

        var response = await harness.CallAsync(1, "analysis.run", new JsonObject { ["path"] = clip, ["passes"] = new JsonArray("silence", "shots") });

        var passes = response["result"]!["passes"]!.AsObject();
        passes["silence"]!["ok"]!.GetValue<bool>().Should().BeFalse();
        passes["silence"]!["code"]!.GetValue<string>().Should().Be("NOT_APPLICABLE");
        passes["shots"]!["ok"]!.GetValue<bool>().Should().BeTrue();
    }

    [FfmpegFact]
    public async Task Analysis_refuses_bad_pass_lists_and_options()
    {
        await using var harness = await Initialized();
        var clip = RpcFixtures.MakeClip("clip.mp4", "160x90", 1, withAudio: false);

        ErrorCode(await harness.CallAsync(1, "analysis.run", new JsonObject { ["path"] = clip })).Should().Be("ENGINE_INVALID_PARAMS");
        ErrorCode(await harness.CallAsync(2, "analysis.run", new JsonObject { ["path"] = clip, ["passes"] = new JsonArray() })).Should().Be("ENGINE_INVALID_PARAMS");
        ErrorCode(await harness.CallAsync(3, "analysis.run", new JsonObject { ["path"] = clip, ["passes"] = new JsonArray("transcript") })).Should().Be("ENGINE_INVALID_PARAMS");
        ErrorCode(await harness.CallAsync(4, "analysis.run", new JsonObject { ["path"] = clip, ["passes"] = new JsonArray("shots"), ["options"] = new JsonObject { ["x"] = 1 } })).Should().Be("ENGINE_INVALID_PARAMS");
    }

    [FfmpegFact]
    public async Task Cancelling_a_running_analysis_answers_cancelled_and_stops_the_work()
    {
        await using var harness = await Initialized();
        var clip = RpcFixtures.MakeClip($"victim-{Guid.NewGuid():N}.mp4", "1280x720", 240, withAudio: true);
        var started = DateTime.UtcNow;

        await harness.SendRequestAsync(7, "analysis.run", new JsonObject { ["path"] = clip, ["passes"] = new JsonArray("events", "frameGrid", "shots") });
        await Task.Delay(750);
        await harness.SendRequestAsync(8, "job.cancel", new JsonObject { ["id"] = 7 });

        var first = await harness.ReadAsync();
        var second = await harness.ReadAsync();
        var byId = new[] { first, second }.ToDictionary(r => r["id"]!.GetValue<int>());
        ErrorCode(byId[7]).Should().Be("ENGINE_CANCELLED");
        byId[7]["error"]!["code"]!.GetValue<int>().Should().Be(-32800);
        (DateTime.UtcNow - started).Should().BeLessThan(TimeSpan.FromSeconds(20));
        RpcFixtures.ChildFfmpegCount(clip).Should().Be(0);
    }
}
