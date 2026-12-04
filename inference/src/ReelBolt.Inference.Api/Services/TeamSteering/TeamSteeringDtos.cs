using System.Text.Json.Serialization;

namespace ReelBolt.Inference.Api.Services.TeamSteering;

/// <summary>Where on the film the customer is pointing: an offered item id and the timeline revision the page showed. Never a time.</summary>
public sealed record TeamAnchorRequest(string? ItemId, long? Revision);

/// <summary>A message to the running team. <c>Kind</c> is <c>direction</c> (default) or <c>answer</c> (to a question the team asked).</summary>
public sealed record PostTeamMessageRequest(string? Text, TeamAnchorRequest? Anchor, string? Kind);

/// <summary>The credits the customer accepts for an extension (the figure the quote showed, as <c>acceptEstimateCredits</c> on a run start). Nothing is extended without it.</summary>
public sealed record ExtendTeamCeilingRequest(double? AcceptEstimateCredits);

public sealed record TeamMessageResponse(
    Guid Id,
    long Sequence,
    string Kind,
    string Text,
    string? AnchorItemId,
    long? AnchorRevision,
    string Status,
    bool Mine,
    string AuthorName,
    DateTime CreatedAt);

/// <param name="HasCleanRender">
/// Whether a finished (rendered) version that passes the free checks exists, so the page can warn before "Stop here": with none, stopping keeps
/// what was spent and gives no film. No render is made during a team session yet, so this is false until the engine records one.
/// </param>
public sealed record TeamMessageListResponse(IReadOnlyList<TeamMessageResponse> Messages, long LastSequence, bool HasCleanRender = false);

/// <summary>What an extension of the session ceiling costs, and whether the caller's balance covers it.</summary>
public sealed record TeamExtensionQuoteResponse(bool BillingEnabled, long? CreditsMillis, long? AvailableMillis, bool Affordable, double? Credits = null);

/// <summary>An accepted control; the engine acts on it at the next turn boundary.</summary>
public sealed record TeamControlResponse(Guid Id, long Sequence, string Control, DateTime CreatedAt);

/// <summary>A refusal or an answer: <c>Value</c> on success, otherwise the status, code and message to send.</summary>
public sealed record TeamSteeringResult<T>(
    int StatusCode,
    T? Value,
    string? Code = null,
    string? Message = null,
    IReadOnlyDictionary<string, object?>? Extra = null) where T : class
{
    [JsonIgnore]
    public bool Ok => Value is not null;

    public static TeamSteeringResult<T> Success(T value, int status = 200) => new(status, value);

    public static TeamSteeringResult<T> Refuse(int status, string code, string message, IReadOnlyDictionary<string, object?>? extra = null) =>
        new(status, null, code, message, extra);
}

/// <summary>
/// The price of extending a run's session ceiling: the extra turns at their worst case at the members' profiles. The engine's
/// team scheduler (slice S17) owns the figure; until it provides one the default answers null and an extension is refused.
/// </summary>
public interface ITeamExtensionQuote
{
    Task<long?> QuoteMillisAsync(Guid organizationId, Guid projectId, Guid executionId, CancellationToken ct);
}

/// <summary>The default: no figure yet (the team scheduler of S17 is not wired), so an extension cannot be offered.</summary>
public sealed class UnavailableTeamExtensionQuote : ITeamExtensionQuote
{
    public Task<long?> QuoteMillisAsync(Guid organizationId, Guid projectId, Guid executionId, CancellationToken ct) =>
        Task.FromResult<long?>(null);
}
