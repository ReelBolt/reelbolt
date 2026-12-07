namespace ReelBolt.Inference.Api.Data;

/// <summary>
/// One pending or issued authorization code for the public API's CLI flow
/// (<c>public_oauth_authorization_codes</c>). The row is written when the consent page is rendered
/// (<see cref="CodeHash"/> null) and completed when the user approves; only the SHA-256 of the code
/// is ever stored. Single use: a lookup by hash that finds <see cref="ConsumedAt"/> set is refused.
/// </summary>
public class PublicOAuthAuthorizationCode
{
    public Guid Id { get; set; }

    /// <summary>Hex SHA-256 of the issued code; null while the consent page awaits an answer.</summary>
    public string? CodeHash { get; set; }

    public string ClientId { get; set; } = string.Empty;

    public Guid UserId { get; set; }

    public Guid OrganizationId { get; set; }

    public string RedirectUri { get; set; } = string.Empty;

    public string CodeChallenge { get; set; } = string.Empty;

    /// <summary>Space-separated granted <c>ApiScopes</c>.</summary>
    public string Scope { get; set; } = string.Empty;

    /// <summary>The client's opaque state, round-tripped unchanged.</summary>
    public string State { get; set; } = string.Empty;

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public DateTime ExpiresAt { get; set; }

    public DateTime? ConsumedAt { get; set; }
}

/// <summary>
/// One device-flow grant (<c>public_oauth_device_codes</c>). Only the SHA-256 of the device code and of
/// the normalized user code are stored. The row moves pending → approved/denied on the verification
/// page, and is consumed once the token endpoint has issued the tokens.
/// </summary>
public class PublicOAuthDeviceCode
{
    public Guid Id { get; set; }

    /// <summary>Hex SHA-256 of the device code; unique, the polling lookup key.</summary>
    public string DeviceCodeHash { get; set; } = string.Empty;

    /// <summary>Hex SHA-256 of the normalized (uppercase, separator-free) user code.</summary>
    public string UserCodeHash { get; set; } = string.Empty;

    public string ClientId { get; set; } = string.Empty;

    /// <summary>Space-separated requested <c>ApiScopes</c>.</summary>
    public string Scope { get; set; } = string.Empty;

    /// <summary><c>pending</c>, <c>approved</c> or <c>denied</c>.</summary>
    public string Status { get; set; } = "pending";

    public Guid? UserId { get; set; }

    public Guid? OrganizationId { get; set; }

    /// <summary>The RFC 8628 polling interval in seconds; raised by 5 on every <c>slow_down</c>.</summary>
    public int IntervalSeconds { get; set; } = 5;

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public DateTime ExpiresAt { get; set; }

    public DateTime? LastPolledAt { get; set; }

    public DateTime? ConsumedAt { get; set; }
}

/// <summary>
/// One issued access or refresh token (<c>public_oauth_tokens</c>). Only the SHA-256 of the token is
/// stored. Access tokens are short-lived; refresh tokens are single use and rotate within a family,
/// and presenting an already-consumed refresh token revokes the whole family.
/// </summary>
public class PublicOAuthToken
{
    public Guid Id { get; set; }

    /// <summary>Hex SHA-256 of the issued token; unique, the lookup key.</summary>
    public string TokenHash { get; set; } = string.Empty;

    /// <summary>The grant chain a refresh rotation stays in.</summary>
    public Guid FamilyId { get; set; }

    /// <summary><c>access</c> or <c>refresh</c>.</summary>
    public string Kind { get; set; } = string.Empty;

    public string ClientId { get; set; } = string.Empty;

    public Guid UserId { get; set; }

    public Guid OrganizationId { get; set; }

    /// <summary>Space-separated granted <c>ApiScopes</c>.</summary>
    public string Scope { get; set; } = string.Empty;

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public DateTime ExpiresAt { get; set; }

    public DateTime? ConsumedAt { get; set; }

    public DateTime? RevokedAt { get; set; }

    /// <summary>The refresh-token row this one replaced, when minted by a rotation.</summary>
    public Guid? RotatedFromId { get; set; }
}
