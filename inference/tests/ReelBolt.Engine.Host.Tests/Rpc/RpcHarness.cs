using System.IO.Pipes;
using System.Text;
using System.Text.Json.Nodes;
using ReelBolt.Engine.Host.Rpc;

namespace ReelBolt.Engine.Host.Tests.Rpc;

internal sealed class RpcHarness : IAsyncDisposable
{
    private readonly AnonymousPipeServerStream toEngine = new(PipeDirection.Out);
    private readonly AnonymousPipeServerStream fromEngine = new(PipeDirection.In);
    private readonly AnonymousPipeClientStream engineInput;
    private readonly AnonymousPipeClientStream engineOutput;
    private readonly CancellationTokenSource stop;
    private readonly Task run;

    public RpcHarness(Action<RpcConnection, EngineMethods>? configure = null, int maxMessageBytes = RpcFraming.DefaultMaxMessageBytes, int maxInFlight = RpcConnection.DefaultMaxInFlight, TextWriter? log = null, int budgetSeconds = 30)
    {
        stop = new CancellationTokenSource(TimeSpan.FromSeconds(budgetSeconds));
        engineInput = new AnonymousPipeClientStream(PipeDirection.In, toEngine.ClientSafePipeHandle);
        engineOutput = new AnonymousPipeClientStream(PipeDirection.Out, fromEngine.ClientSafePipeHandle);
        Connection = new RpcConnection(engineInput, engineOutput, log ?? TextWriter.Null, maxMessageBytes, maxInFlight);
        var methods = new EngineMethods();
        methods.RegisterOn(Connection);
        configure?.Invoke(Connection, methods);
        run = RunAndRelease(methods);
    }

    private async Task RunAndRelease(EngineMethods methods)
    {
        try
        {
            await Connection.RunAsync(stop.Token);
        }
        finally
        {
            methods.Dispose();
        }
    }

    public RpcConnection Connection { get; }

    public Task Completion => run;

    public Task SendRawAsync(byte[] bytes) => Write(bytes);

    public Task SendAsync(JsonObject message) => RpcFraming.WriteMessageAsync(toEngine, Encoding.UTF8.GetBytes(message.ToJsonString()), stop.Token);

    public Task SendRequestAsync(object id, string method, JsonNode? parameters = null) =>
        SendAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = JsonValue.Create(id), ["method"] = method, ["params"] = parameters });

    public Task SendNotificationAsync(string method, JsonNode? parameters = null) =>
        SendAsync(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method, ["params"] = parameters });

    public async Task<JsonObject> ReadAsync()
    {
        var body = await RpcFraming.ReadMessageAsync(fromEngine, RpcFraming.DefaultMaxMessageBytes, stop.Token) ?? throw new EndOfStreamException();
        return JsonNode.Parse(body)!.AsObject();
    }

    public async Task<JsonObject> CallAsync(object id, string method, JsonNode? parameters = null)
    {
        await SendRequestAsync(id, method, parameters);
        return await ReadAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await stop.CancelAsync();
        try
        {
            await run.WaitAsync(TimeSpan.FromSeconds(10));
        }
        catch (OperationCanceledException)
        {
        }

        toEngine.Dispose();
        fromEngine.Dispose();
        engineInput.Dispose();
        engineOutput.Dispose();
        stop.Dispose();
    }

    public static JsonObject InitializeParams() => new()
    {
        ["hostName"] = "tests",
        ["scratchRoot"] = RpcFixtures.NewScratchRoot(),
        ["fontFile"] = RpcFixtures.FontFile,
        ["captionFontsDir"] = RpcFixtures.FontsDir,
        ["threads"] = 2,
    };

    private async Task Write(byte[] bytes)
    {
        await toEngine.WriteAsync(bytes, stop.Token);
        await toEngine.FlushAsync(stop.Token);
    }
}
