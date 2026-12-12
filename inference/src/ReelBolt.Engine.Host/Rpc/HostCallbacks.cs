using System.Text.Json.Nodes;
using ReelBolt.Shared.Moderation;
using ReelBolt.WorkflowEngine.Services.Video.TimelineRender;

namespace ReelBolt.Engine.Host.Rpc;

internal static class HostCallbacks
{
    public const string NotAvailableCode = "not_available";
    public static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(30);

    public static async Task<JsonNode?> CallAsync(RpcConnection connection, string method, JsonNode? parameters, CancellationToken ct, TimeSpan? timeout = null)
    {
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timer.CancelAfter(timeout ?? CallTimeout);
        try
        {
            return await connection.CallAsync(method, parameters, timer.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new HostCallbackTimeoutException(method);
        }
    }

    public static async Task NotifyAsync(RpcConnection connection, string method, JsonNode? parameters, CancellationToken ct)
    {
        try
        {
            await connection.NotifyAsync(method, parameters, ct).WaitAsync(CallTimeout, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            Console.Error.WriteLine($"engine: the host did not take the '{method}' notification in time; it was dropped");
        }
    }

    public static bool IsNotAvailable(RpcRemoteException e) =>
        e.DataCode == NotAvailableCode || e.Code == RpcErrorCodes.MethodNotFound;
}

internal sealed class HostCallbackTimeoutException(string method) : Exception($"the host did not answer '{method}' in time");

internal sealed class ContentScreenUnavailableException(string message) : Exception(message);

internal sealed class RpcRegionCache(RpcConnection connection, string scratchDirectory) : IRegionCache
{
    private const long MaxMezzanineBytes = 8L * 1024 * 1024 * 1024;

    public async Task<bool> TryFetchAsync(Guid projectId, string recipeHash, string destinationPath, CancellationToken ct)
    {
        try
        {
            var answer = await HostCallbacks.CallAsync(
                connection,
                "cache.fetch",
                new JsonObject { ["projectId"] = projectId.ToString("D"), ["recipeHash"] = recipeHash, ["destinationPath"] = destinationPath },
                ct).ConfigureAwait(false);
            if (answer is not JsonObject o || o["hit"] is not JsonValue hit || !hit.TryGetValue<bool>(out var found) || !found)
            {
                return false;
            }

            if (VerifiedHit(o, destinationPath, out var problem))
            {
                return true;
            }

            Console.Error.WriteLine($"engine: a cache.fetch hit for {recipeHash} was refused ({problem}); the region is rendered instead");
            TryDelete(destinationPath);
            return false;
        }
        catch (Exception e) when (e is RpcRemoteException or HostCallbackTimeoutException)
        {
            return false;
        }
    }

    public async Task StoreAsync(Guid projectId, string recipeHash, string localPath, CancellationToken ct)
    {
        try
        {
            await HostCallbacks.CallAsync(
                connection,
                "cache.store",
                new JsonObject { ["projectId"] = projectId.ToString("D"), ["recipeHash"] = recipeHash, ["localPath"] = localPath },
                ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is RpcRemoteException or HostCallbackTimeoutException)
        {
        }
    }

    private bool VerifiedHit(JsonObject answer, string destination, out string problem)
    {
        problem = string.Empty;
        var info = new FileInfo(destination);
        if (!info.Exists || info.LinkTarget is not null || !destination.StartsWith(scratchDirectory + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            problem = "the file is not a plain file inside the engine's scratch folder";
            return false;
        }

        if (answer["sizeBytes"] is not JsonValue size || !size.TryGetValue<long>(out var expectedSize)
            || answer["sha256"] is not JsonValue digest || !digest.TryGetValue<string>(out var expectedDigest))
        {
            problem = "the answer carries no sizeBytes and sha256";
            return false;
        }

        if (info.Length != expectedSize || info.Length > MaxMezzanineBytes)
        {
            problem = "the size does not match";
            return false;
        }

        using var stream = File.OpenRead(destination);
        var actual = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(stream));
        if (!string.Equals(actual, expectedDigest, StringComparison.OrdinalIgnoreCase))
        {
            problem = "the digest does not match";
            return false;
        }

        return true;
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }
}

internal sealed class RpcTextScreenGate(RpcConnection connection) : IContentModerationGate
{
    private int reviews;

    public int ReviewCount => Volatile.Read(ref reviews);

    public async Task<ModerationDecision> ModerateAsync(ModerationInput input, ModerationAttribution attribution, CancellationToken ct)
    {
        JsonNode? answer;
        try
        {
            answer = await HostCallbacks.CallAsync(
                connection,
                "text.screen",
                new JsonObject { ["text"] = input.Text, ["kind"] = "text" },
                ct).ConfigureAwait(false);
        }
        catch (HostCallbackTimeoutException)
        {
            throw new ContentScreenUnavailableException("the host did not answer the text screen in time, so the timeline was not rendered");
        }
        catch (RpcRemoteException e)
        {
            throw new ContentScreenUnavailableException(
                HostCallbacks.IsNotAvailable(e)
                    ? "the host cannot screen the text of this timeline, so it was not rendered"
                    : "the host could not screen the text of this timeline, so it was not rendered");
        }

        if (answer is JsonObject o && o["action"] is JsonValue value && value.TryGetValue<string>(out var action))
        {
            var message = o["userMessage"] is JsonValue m && m.TryGetValue<string>(out var text) ? text : "This text was not allowed.";
            var reason = o["reasonCode"] is JsonValue r && r.TryGetValue<string>(out var code) ? code : null;
            switch (action)
            {
                case "allow":
                    return new ModerationDecision(ModerationAction.Allow, true, false, reason, message, string.Empty);
                case "review":
                    Interlocked.Increment(ref reviews);
                    return new ModerationDecision(ModerationAction.Review, true, true, reason, message, string.Empty);
                case "block":
                    return new ModerationDecision(ModerationAction.Block, true, false, reason, message, string.Empty);
            }
        }

        throw new ContentScreenUnavailableException("the host answered the text screen in a form the engine does not understand, so the timeline was not rendered");
    }

    public Task<bool> ScreenGenerationPromptAsync(string text, IReadOnlyList<ModerationImageInput> images, ModerationAttribution attribution, CancellationToken ct) =>
        throw new NotSupportedException();

    public Task<bool> ScreenGeneratedTextAsync(string text, string site, ModerationAttribution attribution, CancellationToken ct) =>
        throw new NotSupportedException();

    public Task<bool> ScreenPublishAsync(ModerationInput input, ModerationAttribution attribution, CancellationToken ct) =>
        throw new NotSupportedException();
}
