namespace ReelBolt.Inference.Api.Services.ApiKeys;

/// <summary>What the public-API credential handler established about the current request.</summary>
public sealed record ApiKeyRequestInfo(
    Guid? KeyId,
    Guid OrganizationId,
    IReadOnlyList<Guid>? AllowedProjectIds,
    IReadOnlyCollection<string> Scopes)
{
    /// <summary>True when the credential is a CLI OAuth access token rather than an API key.</summary>
    public bool IsOAuth { get; init; }

    /// <summary>The OAuth access-token row id; null for an API key.</summary>
    public Guid? OAuthTokenId { get; init; }

    /// <summary>The stable token family of the grant; every OAuth limit and queue row is keyed on it.</summary>
    public Guid? OAuthFamilyId { get; init; }
}

/// <summary>The public-API credential behind the current request, or null members when the caller has none.</summary>
public interface IApiKeyContext
{
    /// <summary>True when the request was authenticated with an API key.</summary>
    bool IsApiKey { get; }

    /// <summary>True when the request was authenticated with a CLI OAuth access token.</summary>
    bool IsOAuth => false;

    Guid? KeyId { get; }

    /// <summary>The OAuth access-token row id; null for an API key.</summary>
    Guid? OAuthTokenId => null;

    /// <summary>The OAuth grant's token family id, stable across refreshes; null for an API key.</summary>
    Guid? OAuthFamilyId => null;

    Guid? OrganizationId { get; }

    /// <summary>The projects the key is limited to; null = no project restriction.</summary>
    IReadOnlyList<Guid>? AllowedProjectIds { get; }

    IReadOnlyCollection<string> Scopes { get; }
}

public sealed class HttpApiKeyContext(IHttpContextAccessor accessor) : IApiKeyContext
{
    internal const string ItemKey = "ReelBolt.ApiKey.Request";

    private ApiKeyRequestInfo? Info =>
        accessor.HttpContext?.Items.TryGetValue(ItemKey, out object? value) == true ? value as ApiKeyRequestInfo : null;

    public bool IsApiKey => Info is { IsOAuth: false };
    public bool IsOAuth => Info?.IsOAuth == true;
    public Guid? KeyId => Info?.KeyId;
    public Guid? OAuthTokenId => Info?.OAuthTokenId;
    public Guid? OAuthFamilyId => Info?.OAuthFamilyId;
    public Guid? OrganizationId => Info?.OrganizationId;
    public IReadOnlyList<Guid>? AllowedProjectIds => Info?.AllowedProjectIds;
    public IReadOnlyCollection<string> Scopes => Info?.Scopes ?? [];
}
