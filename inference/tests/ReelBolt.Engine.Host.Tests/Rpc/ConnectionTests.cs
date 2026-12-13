using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using Xunit;

namespace ReelBolt.Engine.Host.Tests.Rpc;

public sealed class ConnectionTests
{
    private static readonly Guid TrackId = Guid.Parse("11111111-1111-1111-1111-111111111111");

    private static JsonNode Document(string trackName = "V1")
    {
        var settings = new EditTimelineSettings(1920, 1080, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0);
        var track = new Track(TrackId, TrackKind.Video, trackName, null, 60, false, true, false, false, null, []);
        var timeline = new EditTimeline(2, Guid.NewGuid(), Guid.NewGuid(), "t", settings, [track], []);
        return JsonSerializer.SerializeToNode(timeline, EditTimelineJson.Options)!;
    }

    private static string ErrorCode(JsonObject response) => response["error"]!["data"]!["code"]!.GetValue<string>();

    [Fact]
    public async Task Initialize_reports_versions_and_only_implemented_capabilities()
    {
        await using var harness = new RpcHarness();

        var response = await harness.CallAsync(1, "initialize", RpcHarness.InitializeParams());

        var result = response["result"]!;
        result["protocolVersion"]!.GetValue<int>().Should().Be(1);
        result["rendererVersion"]!.GetValue<string>().Should().Be("timeline-render-region-v20");
        result["engineVersion"]!.GetValue<string>().Should().NotBeNullOrEmpty();
        result["capabilities"]!.AsArray().Select(c => c!.GetValue<string>()).Should().BeEquivalentTo(
            "timeline.validate", "timeline.applyOps", "job.cancel", "media.probe", "analysis.run", "render.timeline",
            "callback.cache.fetch", "callback.cache.store", "callback.text.screen", "callback.insert.resolve", "notification.progress",
            "analysis.pass.silence", "analysis.pass.shots", "analysis.pass.frameGrid", "analysis.pass.beats", "analysis.pass.events",
            "analysis.pass.chroma", "analysis.pass.feature");
    }

    [Fact]
    public async Task An_unknown_protocol_version_is_refused_by_name()
    {
        await using var harness = new RpcHarness();
        var parameters = RpcHarness.InitializeParams();
        parameters["protocolVersion"] = 2;

        var response = await harness.CallAsync(1, "initialize", parameters);

        ErrorCode(response).Should().Be("ENGINE_PROTOCOL_MISMATCH");
    }

    [Fact]
    public async Task An_unknown_method_answers_method_not_found()
    {
        await using var harness = new RpcHarness();

        var response = await harness.CallAsync("abc", "nope.nothing");

        response["id"]!.GetValue<string>().Should().Be("abc");
        response["error"]!["code"]!.GetValue<int>().Should().Be(-32601);
        ErrorCode(response).Should().Be("ENGINE_METHOD_NOT_FOUND");
    }

    [Fact]
    public async Task Malformed_json_answers_a_parse_error_with_a_null_id()
    {
        await using var harness = new RpcHarness();
        var body = "{not json"u8.ToArray();
        await harness.SendRawAsync([.. System.Text.Encoding.ASCII.GetBytes($"Content-Length: {body.Length}\r\n\r\n"), .. body]);

        var response = await harness.ReadAsync();

        response["error"]!["code"]!.GetValue<int>().Should().Be(-32700);
        response["id"].Should().BeNull();
    }

    [Fact]
    public async Task Concurrent_requests_are_multiplexed_and_answered_out_of_order()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var harness = new RpcHarness((connection, _) =>
            connection.Register("test.slow", async (_, _) =>
            {
                await release.Task;
                return JsonValue.Create("slow");
            }));

        await harness.SendRequestAsync(1, "test.slow");
        var fast = await harness.CallAsync(2, "timeline.validate", new JsonObject { ["document"] = Document() });

        fast["id"]!.GetValue<int>().Should().Be(2);
        release.SetResult();
        var slow = await harness.ReadAsync();
        slow["id"]!.GetValue<int>().Should().Be(1);
        slow["result"]!.GetValue<string>().Should().Be("slow");
    }

    [Fact]
    public async Task Job_cancel_stops_the_named_request()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var harness = new RpcHarness((connection, _) =>
            connection.Register("test.wait", async (_, token) =>
            {
                started.SetResult();
                await Task.Delay(Timeout.Infinite, token);
                return null;
            }));

        await harness.SendRequestAsync(7, "test.wait");
        await started.Task;
        var cancel = await harness.CallAsync(8, "job.cancel", new JsonObject { ["id"] = 7 });
        var cancelled = await harness.ReadAsync();

        cancel["result"].Should().BeNull();
        cancelled["id"]!.GetValue<int>().Should().Be(7);
        ErrorCode(cancelled).Should().Be("ENGINE_CANCELLED");
    }

    [Fact]
    public async Task The_engine_can_call_the_host_and_get_the_correlated_answer()
    {
        await using var harness = new RpcHarness((connection, _) =>
            connection.Register("test.callback", async (_, token) => await connection.CallAsync("cache.fetch", new JsonObject { ["key"] = "k" }, token)));

        await harness.SendRequestAsync(1, "test.callback");
        var callback = await harness.ReadAsync();
        callback["method"]!.GetValue<string>().Should().Be("cache.fetch");
        await harness.SendAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = callback["id"]!.DeepClone(), ["result"] = new JsonObject { ["hit"] = true } });
        var final = await harness.ReadAsync();

        final["id"]!.GetValue<int>().Should().Be(1);
        final["result"]!["hit"]!.GetValue<bool>().Should().BeTrue();
    }

    [Fact]
    public async Task An_error_answer_from_the_host_surfaces_its_data_code()
    {
        await using var harness = new RpcHarness((connection, _) =>
            connection.Register("test.callback", async (_, token) =>
            {
                try
                {
                    return await connection.CallAsync("text.screen", new JsonObject(), token);
                }
                catch (ReelBolt.Engine.Host.Rpc.RpcRemoteException e)
                {
                    return JsonValue.Create(e.DataCode);
                }
            }));

        await harness.SendRequestAsync(1, "test.callback");
        var callback = await harness.ReadAsync();
        await harness.SendAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = callback["id"]!.DeepClone(),
            ["error"] = new JsonObject { ["code"] = -32000, ["message"] = "no", ["data"] = new JsonObject { ["code"] = "not_available" } },
        });
        var final = await harness.ReadAsync();

        final["result"]!.GetValue<string>().Should().Be("not_available");
    }

    [Fact]
    public async Task An_oversize_message_gets_the_named_error_and_ends_the_session()
    {
        await using var harness = new RpcHarness(maxMessageBytes: 64);
        await harness.SendRequestAsync(1, "initialize", new JsonObject { ["padding"] = new string('x', 500) });

        var response = await harness.ReadAsync();

        ErrorCode(response).Should().Be("ENGINE_MESSAGE_TOO_LARGE");
        await harness.Completion;
    }

    [Fact]
    public async Task Validate_accepts_a_good_document()
    {
        await using var harness = new RpcHarness();

        var response = await harness.CallAsync(1, "timeline.validate", new JsonObject { ["document"] = Document() });

        response["result"]!["ok"]!.GetValue<bool>().Should().BeTrue();
        response["result"]!["errors"]!.AsArray().Should().BeEmpty();
    }

    [Fact]
    public async Task Validate_lists_every_violation_with_a_path()
    {
        await using var harness = new RpcHarness();
        var document = Document();
        document["tracks"]!.AsArray().Add(document["tracks"]![0]!.DeepClone());

        var response = await harness.CallAsync(1, "timeline.validate", new JsonObject { ["document"] = document });

        response["result"]!["ok"]!.GetValue<bool>().Should().BeFalse();
        var first = response["result"]!["errors"]![0]!;
        first["path"]!.GetValue<string>().Should().NotBeNullOrEmpty();
        first["message"]!.GetValue<string>().Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task Validate_reports_a_document_that_does_not_parse_as_not_ok()
    {
        await using var harness = new RpcHarness();

        var response = await harness.CallAsync(1, "timeline.validate", new JsonObject { ["document"] = new JsonObject { ["tracks"] = "x" } });

        response["result"]!["ok"]!.GetValue<bool>().Should().BeFalse();
        response["result"]!["errors"]!.AsArray().Should().NotBeEmpty();
    }

    [Fact]
    public async Task ApplyOps_returns_the_new_document_and_an_inverse_that_restores_it()
    {
        await using var harness = new RpcHarness();
        var op = new JsonObject { ["type"] = "setTrackProperty", ["trackId"] = TrackId.ToString(), ["key"] = "name", ["value"] = "Renamed" };
        var original = Document();

        var applied = await harness.CallAsync(1, "timeline.applyOps", new JsonObject { ["document"] = original, ["ops"] = new JsonArray(op) });

        var renamed = applied["result"]!["document"]!;
        renamed["tracks"]![0]!["name"]!.GetValue<string>().Should().Be("Renamed");
        var inverse = applied["result"]!["inverse"]!.AsArray();
        inverse.Should().NotBeEmpty();
        var undone = await harness.CallAsync(2, "timeline.applyOps", new JsonObject { ["document"] = renamed.DeepClone(), ["ops"] = inverse.DeepClone() });
        undone["result"]!["document"]!["tracks"]![0]!["name"]!.GetValue<string>().Should().Be("V1");
    }

    [Fact]
    public async Task ApplyOps_refusal_is_an_error_with_the_reason()
    {
        await using var harness = new RpcHarness();
        var op = new JsonObject { ["type"] = "setTrackProperty", ["trackId"] = Guid.NewGuid().ToString(), ["key"] = "name", ["value"] = "x" };

        var response = await harness.CallAsync(1, "timeline.applyOps", new JsonObject { ["document"] = Document(), ["ops"] = new JsonArray(op) });

        ErrorCode(response).Should().Be("ENGINE_OPS_REFUSED");
        response["error"]!["data"]!["reason"]!.GetValue<string>().Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task Shutdown_answers_then_ends_the_session()
    {
        await using var harness = new RpcHarness();

        var response = await harness.CallAsync(1, "shutdown");

        response["id"]!.GetValue<int>().Should().Be(1);
        response["error"].Should().BeNull();
        await harness.Completion;
    }
}
