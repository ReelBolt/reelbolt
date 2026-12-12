using System.Text;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using ReelBolt.Engine.Host.Rpc;
using Xunit;

namespace ReelBolt.Engine.Host.Tests.Rpc;

public sealed class MalformedMessageTests
{
    private static Task SendBody(RpcHarness harness, string body)
    {
        var bytes = Encoding.UTF8.GetBytes(body);
        return harness.SendRawAsync([.. Encoding.ASCII.GetBytes($"Content-Length: {bytes.Length}\r\n\r\n"), .. bytes]);
    }

    private static async Task AssertStillServing(RpcHarness harness)
    {
        var response = await harness.CallAsync(900, "initialize", RpcHarness.InitializeParams());
        response["result"]!["protocolVersion"]!.GetValue<int>().Should().Be(1);
        harness.Connection.Faulted.Should().BeFalse();
    }

    private static Action<RpcConnection, EngineMethods> CallbackProbe() => (connection, _) =>
        connection.Register("test.callback", async (_, token) =>
        {
            try
            {
                return await connection.CallAsync("cache.fetch", new JsonObject(), token);
            }
            catch (RpcRemoteException e)
            {
                return new JsonObject { ["code"] = e.Code, ["dataCode"] = e.DataCode };
            }
        });

    [Fact]
    public async Task A_non_integer_error_code_fails_the_pending_call_and_keeps_the_session()
    {
        await using var harness = new RpcHarness(CallbackProbe());
        await harness.SendRequestAsync(1, "test.callback");
        var callback = await harness.ReadAsync();

        await harness.SendAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = callback["id"]!.DeepClone(),
            ["error"] = new JsonObject { ["code"] = "oops", ["message"] = 5, ["data"] = new JsonObject { ["code"] = 7 } },
        });
        var final = await harness.ReadAsync();

        final["result"]!["code"]!.GetValue<int>().Should().Be(-32603);
        await AssertStillServing(harness);
    }

    [Fact]
    public async Task An_error_that_is_not_an_object_fails_the_pending_call_and_keeps_the_session()
    {
        await using var harness = new RpcHarness(CallbackProbe());
        await harness.SendRequestAsync(1, "test.callback");
        var callback = await harness.ReadAsync();

        await harness.SendAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = callback["id"]!.DeepClone(), ["error"] = "boom" });
        var final = await harness.ReadAsync();

        final["result"]!["code"]!.GetValue<int>().Should().Be(-32603);
        await AssertStillServing(harness);
    }

    [Fact]
    public async Task A_response_with_an_object_id_is_ignored_and_the_session_continues()
    {
        await using var harness = new RpcHarness();

        await SendBody(harness, """{"jsonrpc":"2.0","id":{"a":1},"result":1}""");

        await AssertStillServing(harness);
    }

    [Fact]
    public async Task A_response_with_an_array_id_is_ignored_and_the_session_continues()
    {
        await using var harness = new RpcHarness();

        await SendBody(harness, """{"jsonrpc":"2.0","id":[1],"error":{"code":1,"message":"x"}}""");

        await AssertStillServing(harness);
    }

    [Fact]
    public async Task A_request_with_an_object_id_gets_invalid_request_and_the_session_continues()
    {
        await using var harness = new RpcHarness();
        await SendBody(harness, """{"jsonrpc":"2.0","id":{"a":1},"method":"initialize"}""");

        var response = await harness.ReadAsync();

        response["error"]!["code"]!.GetValue<int>().Should().Be(-32600);
        response["id"].Should().BeNull();
        await AssertStillServing(harness);
    }

    [Fact]
    public async Task Duplicate_keys_never_fault_the_read_loop()
    {
        await using var harness = new RpcHarness();
        await SendBody(harness, """{"jsonrpc":"2.0","jsonrpc":"2.0","id":1,"method":"initialize","method":"initialize"}""");
        var first = await harness.ReadAsync();

        first["error"].Should().NotBeNull();
        await AssertStillServing(harness);
    }

    [Fact]
    public async Task A_response_for_an_unknown_id_is_ignored()
    {
        await using var harness = new RpcHarness();

        await SendBody(harness, """{"jsonrpc":"2.0","id":4242,"result":null}""");

        await AssertStillServing(harness);
    }

    [Fact]
    public async Task Requests_over_the_in_flight_cap_are_refused_as_busy()
    {
        await using var harness = new RpcHarness((connection, _) =>
            connection.Register("test.block", async (_, token) =>
            {
                await Task.Delay(Timeout.Infinite, token);
                return null;
            }), maxInFlight: 2);

        await harness.SendRequestAsync(1, "test.block");
        await harness.SendRequestAsync(2, "test.block");
        var busy = await harness.CallAsync(3, "test.block");

        busy["error"]!["data"]!["code"]!.GetValue<string>().Should().Be("ENGINE_BUSY");
    }

    [Fact]
    public async Task Notifications_count_toward_the_in_flight_cap_and_are_dropped_over_it()
    {
        var log = new StringWriter();
        var release = new TaskCompletionSource<JsonNode?>();
        await using var harness = new RpcHarness((connection, _) =>
            connection.Register("test.block", (_, _) => release.Task), maxInFlight: 2, log: log);

        await harness.SendNotificationAsync("test.block");
        await harness.SendNotificationAsync("test.block");
        await harness.SendNotificationAsync("test.block");
        var busy = await harness.CallAsync(3, "test.block");

        busy["error"]!["data"]!["code"]!.GetValue<string>().Should().Be("ENGINE_BUSY");
        log.ToString().Should().Contain("notification 'test.block' dropped");
        release.SetResult(null);
    }

    [Fact]
    public async Task A_notification_handler_that_blocks_forever_is_cancelled_when_the_session_stops()
    {
        var started = new TaskCompletionSource();
        await using var harness = new RpcHarness((connection, _) =>
            connection.Register("test.block", async (_, token) =>
            {
                started.TrySetResult();
                await Task.Delay(Timeout.Infinite, token);
                return null;
            }));

        await harness.SendNotificationAsync("test.block");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var shutdown = await harness.CallAsync(5, "shutdown");

        shutdown["error"].Should().BeNull();
        await harness.Completion.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Theory]
    [InlineData("true")]
    [InlineData("false")]
    public async Task A_boolean_id_is_refused_as_an_invalid_request(string id)
    {
        await using var harness = new RpcHarness();

        await SendBody(harness, "{\"jsonrpc\":\"2.0\",\"id\":" + id + ",\"method\":\"initialize\"}");
        var reply = await harness.ReadAsync();

        reply["error"]!["code"]!.GetValue<int>().Should().Be(-32600);
        await AssertStillServing(harness);
    }

    [Fact]
    public async Task Cancelling_a_request_that_already_finished_answers_null()
    {
        await using var harness = new RpcHarness();
        await harness.CallAsync(1, "timeline.validate", new JsonObject { ["document"] = new JsonObject() });

        var cancel = await harness.CallAsync(2, "job.cancel", new JsonObject { ["id"] = 1 });

        cancel["error"].Should().BeNull();
        cancel["result"].Should().BeNull();
    }

    [Theory]
    [InlineData("null")]
    [InlineData("\"text\"")]
    public async Task Validate_without_an_object_document_is_invalid_params(string document)
    {
        await using var harness = new RpcHarness();
        await SendBody(harness, $$$"""{"jsonrpc":"2.0","id":1,"method":"timeline.validate","params":{"document":{{{document}}}}}""");

        var response = await harness.ReadAsync();

        response["error"]!["data"]!["code"]!.GetValue<string>().Should().Be("ENGINE_INVALID_PARAMS");
    }

    [Fact]
    public async Task A_clean_shutdown_is_not_a_fault_and_an_oversize_message_is()
    {
        await using var clean = new RpcHarness();
        await clean.CallAsync(1, "shutdown");
        await clean.Completion;
        await using var oversize = new RpcHarness(maxMessageBytes: 64);
        await oversize.SendRequestAsync(1, "initialize", new JsonObject { ["padding"] = new string('x', 500) });
        await oversize.ReadAsync();
        await oversize.Completion;

        clean.Connection.Faulted.Should().BeFalse();
        oversize.Connection.Faulted.Should().BeTrue();
    }
}
