using System.Text.Json.Nodes;

namespace ReelBolt.Engine.Local;

/// <summary>The units an estimate is expressed in: the provider's own charge in US dollars, or hosted credits.</summary>
public static class AiEstimateKinds
{
    public const string ProviderUsd = "provider-usd";
    public const string Credits = "credits";
}

/// <summary>What an operation expects to cost. Low and high are null when the price is not known.</summary>
public sealed record AiEstimate(string Kind, decimal? Low, decimal? High, decimal? BalanceCredits = null, bool Affordable = true, string? Code = null, string? Message = null);

/// <summary>A named refusal that the editor shows as it is: a stable code and a plain sentence.</summary>
public sealed class AiRefusalException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>The request parameters are not usable for this capability.</summary>
public sealed class AiParameterException(string message, string code = AiParameterException.InvalidRequestCode) : Exception(message)
{
    public const string InvalidRequestCode = "invalid_request";
    public const string ResolutionUnsupportedCode = "ai_resolution_unsupported";

    public string Code { get; } = code;
}

/// <summary>The resolution and aspect-ratio labels a video setup accepts; null means the engine cannot know and passes the label on.</summary>
public sealed record AiVideoOptions(IReadOnlyList<string>? Resolutions, IReadOnlyList<string>? AspectRatios);

/// <summary>An operation that can tell the editor which resolutions and aspect ratios it accepts.</summary>
public interface IAiVideoOptions
{
    AiVideoOptions Options();

    void Validate(JsonObject parameters);
}

/// <summary>The handle of one running operation, as the implementation that started it understands it.</summary>
public sealed record AiRemoteJob(string Id);

/// <summary>The states a job reports.</summary>
public static class AiJobStates
{
    public const string Queued = "queued";
    public const string Running = "running";
    public const string Succeeded = "succeeded";
    public const string Failed = "failed";
    public const string Cancelled = "cancelled";

    public static bool IsTerminal(string state) => state is Succeeded or Failed or Cancelled;
}

/// <summary>One poll of a running operation.</summary>
public sealed record AiPoll(string State, string? ErrorCode = null, string? Message = null);

/// <summary>The produced media: a stream the caller disposes, and the file extension it should be stored with.</summary>
public sealed class AiOutput(Stream content, string extension, IDisposable? owner = null) : IAsyncDisposable
{
    public Stream Content { get; } = content;

    public string Extension { get; } = extension;

    public async ValueTask DisposeAsync()
    {
        await Content.DisposeAsync().ConfigureAwait(false);
        owner?.Dispose();
    }
}

/// <summary>One AI capability run one way: with the customer's own key or through ReelBolt cloud. The editor never knows which.</summary>
public interface IAiOperation
{
    string Capability { get; }

    Task<AiEstimate> EstimateAsync(JsonObject parameters, CancellationToken cancellationToken);

    Task<AiRemoteJob> StartAsync(JsonObject parameters, AiEstimate accepted, CancellationToken cancellationToken);

    Task<AiPoll> PollAsync(AiRemoteJob job, CancellationToken cancellationToken);

    Task<AiOutput> ResultAsync(AiRemoteJob job, CancellationToken cancellationToken);

    Task CancelAsync(AiRemoteJob job, CancellationToken cancellationToken);
}

/// <summary>Picks the operation that runs a capability in its configured mode, or null when there is none.</summary>
public interface IAiOperations
{
    IAiOperation? For(string capability);
}
