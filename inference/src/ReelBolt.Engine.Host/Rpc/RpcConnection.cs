using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ReelBolt.Engine.Host.Rpc;

internal sealed class RpcConnection
{
    private readonly Stream input;
    private readonly Stream output;
    private readonly TextWriter log;
    private readonly int maxMessageBytes;
    private readonly Dictionary<string, Func<JsonNode?, CancellationToken, Task<JsonNode?>>> handlers = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> inFlight = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonNode?>> pending = new();
    private readonly ConcurrentDictionary<long, Task> running = new();
    private readonly SemaphoreSlim writeLock = new(1, 1);
    private readonly TaskCompletionSource shutdownRequested = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly int maxInFlight;
    private long nextOutgoingId;
    private long nextTaskId;
    private readonly ConcurrentDictionary<long, CancellationTokenSource> notifications = new();
    private long nextNotificationId;

    public const int DefaultMaxInFlight = 64;

    public RpcConnection(Stream input, Stream output, TextWriter log, int maxMessageBytes = RpcFraming.DefaultMaxMessageBytes, int maxInFlight = DefaultMaxInFlight)
    {
        this.maxInFlight = maxInFlight;
        this.input = new BufferedStream(input, 64 * 1024);
        this.output = output;
        this.log = log;
        this.maxMessageBytes = maxMessageBytes;
        Register("job.cancel", CancelJobAsync);
    }

    public bool Faulted { get; private set; }

    public void Register(string method, Func<JsonNode?, CancellationToken, Task<JsonNode?>> handler) => handlers[method] = handler;

    public async Task RunAsync(CancellationToken stop)
    {
        using var readStop = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var read = ReadLoopAsync(readStop.Token);
        var cancelled = Task.Delay(Timeout.Infinite, stop);
        await Task.WhenAny(read, shutdownRequested.Task, cancelled).ConfigureAwait(false);
        await readStop.CancelAsync().ConfigureAwait(false);
        foreach (var source in inFlight.Values.Concat(notifications.Values))
        {
            TryCancel(source);
        }

        await Task.WhenAll(running.Values).ConfigureAwait(false);
        foreach (var call in pending.Values)
        {
            call.TrySetCanceled();
        }
    }

    public async Task<JsonNode?> CallAsync(string method, JsonNode? parameters, CancellationToken cancellationToken)
    {
        var id = Interlocked.Increment(ref nextOutgoingId);
        var completion = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        pending[id] = completion;
        using var registration = cancellationToken.Register(() => completion.TrySetCanceled(cancellationToken));
        try
        {
            await SendAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = parameters }, cancellationToken).ConfigureAwait(false);
            return await completion.Task.ConfigureAwait(false);
        }
        finally
        {
            pending.TryRemove(id, out _);
        }
    }

    public Task NotifyAsync(string method, JsonNode? parameters, CancellationToken cancellationToken) =>
        SendAsync(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method, ["params"] = parameters }, cancellationToken);

    public void RequestShutdown() => shutdownRequested.TrySetResult();

    private async Task ReadLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var body = await RpcFraming.ReadMessageAsync(input, maxMessageBytes, cancellationToken).ConfigureAwait(false);
                if (body is null)
                {
                    return;
                }

                Dispatch(body);
            }
        }
        catch (MessageTooLargeException e)
        {
            Faulted = true;
            log.WriteLine($"reelbolt-engine: {e.Message}");
            await TrySendErrorAsync(null, new RpcException(RpcErrorCodes.InvalidRequest, e.Message, MessageTooLargeException.Code)).ConfigureAwait(false);
        }
        catch (FramingException e)
        {
            Faulted = true;
            log.WriteLine($"reelbolt-engine: bad framing: {e.Message}");
            await TrySendErrorAsync(null, new RpcException(RpcErrorCodes.ParseError, e.Message, FramingException.Code)).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception e)
        {
            Faulted = true;
            log.WriteLine($"reelbolt-engine: read loop failed: {e}");
        }
    }

    private void Dispatch(byte[] body)
    {
        try
        {
            DispatchMessage(body);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            log.WriteLine($"reelbolt-engine: malformed message ignored: {e.GetType().Name}: {e.Message}");
            Track(TrySendErrorAsync(null, new RpcException(RpcErrorCodes.InvalidRequest, "message is malformed", EngineErrorNames.InvalidRequest)));
        }
    }

    private void DispatchMessage(byte[] body)
    {
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(body);
        }
        catch (JsonException)
        {
            Track(TrySendErrorAsync(null, new RpcException(RpcErrorCodes.ParseError, "message is not valid JSON", EngineErrorNames.ParseError)));
            return;
        }

        if (node is not JsonObject message || message["jsonrpc"] is not JsonValue version || !version.TryGetValue<string>(out var versionText) || versionText != "2.0")
        {
            Track(TrySendErrorAsync(null, new RpcException(RpcErrorCodes.InvalidRequest, "message is not a JSON-RPC 2.0 object", EngineErrorNames.InvalidRequest)));
            return;
        }

        var id = message["id"];
        var hasMethod = message["method"] is JsonValue methodValue && methodValue.TryGetValue<string>(out _);
        if (id is not null && (id is not JsonValue idValue || idValue.GetValueKind() is JsonValueKind.True or JsonValueKind.False))
        {
            if (hasMethod)
            {
                Track(TrySendErrorAsync(null, new RpcException(RpcErrorCodes.InvalidRequest, "request id must be a string, a number or null", EngineErrorNames.InvalidRequest)));
            }
            else
            {
                log.WriteLine("reelbolt-engine: response with a non-scalar id ignored");
            }

            return;
        }

        if (hasMethod)
        {
            Track(HandleRequestAsync(id, message["method"]!.GetValue<string>(), message["params"]));
        }
        else if (id is not null && (message.ContainsKey("result") || message.ContainsKey("error")))
        {
            CompleteCall(id, message);
        }
        else
        {
            Track(TrySendErrorAsync(id, new RpcException(RpcErrorCodes.InvalidRequest, "message has neither method nor result", EngineErrorNames.InvalidRequest)));
        }
    }

    private void Track(Task task)
    {
        var key = Interlocked.Increment(ref nextTaskId);
        running[key] = task;
        _ = task.ContinueWith(_ => running.TryRemove(new KeyValuePair<long, Task>(key, task)), TaskScheduler.Default);
    }

    private void CompleteCall(JsonNode id, JsonObject message)
    {
        if (!id.AsValue().TryGetValue<long>(out var key) || !pending.TryRemove(key, out var call))
        {
            log.WriteLine("reelbolt-engine: response for an unknown request id ignored");
            return;
        }

        if (message["error"] is null)
        {
            call.TrySetResult(message["result"]?.DeepClone());
            return;
        }

        var error = message["error"] as JsonObject;
        var code = error?["code"] is JsonValue c && c.TryGetValue<int>(out var number) ? number : RpcErrorCodes.InternalError;
        var text = error?["message"] is JsonValue m && m.TryGetValue<string>(out var t) ? t : "remote error";
        var dataCode = (error?["data"] as JsonObject)?["code"] is JsonValue d && d.TryGetValue<string>(out var named) ? named : null;
        call.TrySetException(new RpcRemoteException(code, text, dataCode));
    }

    private async Task HandleRequestAsync(JsonNode? id, string method, JsonNode? parameters)
    {
        var isRequest = id is not null;
        var key = id?.ToJsonString();
        var source = new CancellationTokenSource();
        if (inFlight.Count + notifications.Count >= maxInFlight)
        {
            source.Dispose();
            if (key is null)
            {
                log.WriteLine($"reelbolt-engine: notification '{method}' dropped, more than {maxInFlight} requests are in flight");
                return;
            }

            await TrySendErrorAsync(id, new RpcException(RpcErrorCodes.EngineError, $"more than {maxInFlight} requests are in flight", EngineErrorNames.Busy)).ConfigureAwait(false);
            return;
        }

        if (key is not null && !inFlight.TryAdd(key, source))
        {
            source.Dispose();
            await TrySendErrorAsync(id, new RpcException(RpcErrorCodes.InvalidRequest, "request id is already in flight", EngineErrorNames.InvalidRequest)).ConfigureAwait(false);
            return;
        }

        var notificationId = 0L;
        if (key is null)
        {
            notificationId = Interlocked.Increment(ref nextNotificationId);
            notifications[notificationId] = source;
        }

        bool released = false;
        void Release()
        {
            if (released)
            {
                return;
            }

            released = true;
            if (key is not null)
            {
                inFlight.TryRemove(key, out _);
            }
            else
            {
                notifications.TryRemove(notificationId, out _);
            }
        }

        try
        {
            var result = await InvokeAsync(method, parameters, source.Token).ConfigureAwait(false);
            Release();
            if (isRequest)
            {
                await TrySendAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id!.DeepClone(), ["result"] = result }).ConfigureAwait(false);
            }

            if (method == "shutdown" && isRequest)
            {
                RequestShutdown();
            }
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested)
        {
            Release();
            if (isRequest)
            {
                await TrySendErrorAsync(id, new RpcException(RpcErrorCodes.Cancelled, "request was cancelled", EngineErrorNames.Cancelled)).ConfigureAwait(false);
            }
        }
        catch (RpcException e)
        {
            Release();
            if (isRequest)
            {
                await TrySendErrorAsync(id, e).ConfigureAwait(false);
            }
        }
        catch (Exception e)
        {
            log.WriteLine($"reelbolt-engine: {method} failed: {e}");
            Release();
            if (isRequest)
            {
                await TrySendErrorAsync(id, new RpcException(RpcErrorCodes.InternalError, $"internal error: {e.GetType().Name}", EngineErrorNames.Internal)).ConfigureAwait(false);
            }
        }
        finally
        {
            Release();
            source.Dispose();
        }
    }

    private Task<JsonNode?> InvokeAsync(string method, JsonNode? parameters, CancellationToken cancellationToken)
    {
        if (method == "shutdown")
        {
            return Task.FromResult<JsonNode?>(null);
        }

        if (!handlers.TryGetValue(method, out var handler))
        {
            throw new RpcException(RpcErrorCodes.MethodNotFound, $"method '{method}' does not exist", EngineErrorNames.MethodNotFound);
        }

        return Task.Run(() => handler(parameters, cancellationToken), cancellationToken);
    }

    private Task<JsonNode?> CancelJobAsync(JsonNode? parameters, CancellationToken cancellationToken)
    {
        var id = (parameters as JsonObject)?["id"] ?? throw RpcException.InvalidParams("job.cancel needs params.id");
        if (inFlight.TryGetValue(id.ToJsonString(), out var source))
        {
            TryCancel(source);
        }

        return Task.FromResult<JsonNode?>(null);
    }

    private static void TryCancel(CancellationTokenSource source)
    {
        try
        {
            source.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private Task TrySendErrorAsync(JsonNode? id, RpcException error) =>
        TrySendAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id?.DeepClone(), ["error"] = error.ToErrorObject() });

    private async Task TrySendAsync(JsonObject message)
    {
        try
        {
            await SendAsync(message, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        {
            log.WriteLine($"reelbolt-engine: write failed: {e.GetType().Name}");
        }
    }

    private async Task SendAsync(JsonObject message, CancellationToken cancellationToken)
    {
        var body = Encoding.UTF8.GetBytes(message.ToJsonString());
        await writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await RpcFraming.WriteMessageAsync(output, body, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            writeLock.Release();
        }
    }
}
