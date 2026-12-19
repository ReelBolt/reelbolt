using ReelBolt.Shared.Billing;
using Microsoft.EntityFrameworkCore;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Shared.Auth;
using ReelBolt.Shared.Tenancy;

namespace ReelBolt.Inference.Api.Services.OAuth;

public static class PublicOAuthGrantTypes
{
    public const string AuthorizationCode = "authorization_code";
    public const string RefreshToken = "refresh_token";
    public const string DeviceCode = "urn:ietf:params:oauth:grant-type:device_code";

    public static readonly TimeSpan AuthorizationCodeLifetime = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan AccessTokenLifetime = TimeSpan.FromHours(1);
    public static readonly TimeSpan RefreshTokenLifetime = TimeSpan.FromDays(30);
    public static readonly TimeSpan DeviceCodeLifetime = TimeSpan.FromMinutes(10);
    public const int DeviceIntervalSeconds = 5;
    public const int SlowDownIncrementSeconds = 5;
    public const string VerificationPath = "/api/public/v1/oauth/device";
    public const string SignInPath = "/app/login";
}

public sealed record PublicOAuthError(string Code, string Description)
{
    public bool Redirectable { get; init; }
}

public sealed record PublicOAuthTokenSet(string AccessToken, string RefreshToken, int ExpiresIn, string Scope);

public sealed record PublicOAuthTokenRow(
    Guid Id, Guid FamilyId, Guid UserId, Guid OrganizationId, string Scope, DateTime CreatedAt, DateTime ExpiresAt);

public enum PublicOAuthTokenStatus
{
    Ok,
    Invalid,
    Revoked,
    Expired
}

public sealed record PublicOAuthVerifyResult(PublicOAuthTokenStatus Status, PublicOAuthTokenRow? Token);

public sealed record PublicOAuthAuthorizeRequest(
    string? ResponseType,
    string? ClientId,
    string? RedirectUri,
    string? Scope,
    string? State,
    string? CodeChallenge,
    string? CodeChallengeMethod);

public sealed record PublicOAuthAuthorizeValidation(
    bool IsValid,
    PublicOAuthError? Error,
    string[] Scopes,
    Guid RequestId)
{
    public string RedirectUri { get; init; } = string.Empty;
    public string State { get; init; } = string.Empty;
    public string CodeChallenge { get; init; } = string.Empty;
}

public sealed record PublicOAuthConsentResult(string? RedirectUri, PublicOAuthError? Error);

public sealed record PublicOAuthDeviceCodeResponse(
    string DeviceCode,
    string UserCode,
    string VerificationUri,
    string VerificationUriComplete,
    int Interval,
    int ExpiresIn);

public sealed record PublicOAuthDeviceGrant(
    Guid Id, string Status, DateTime ExpiresAt, string ClientId, string Scope, DateTime CreatedAt);

public interface IPublicOAuthService
{
    PublicOAuthAuthorizeValidation ValidateAuthorize(PublicOAuthAuthorizeRequest request);

    Task<PublicOAuthAuthorizeValidation> BeginConsentAsync(
        PublicOAuthAuthorizeValidation validation, Guid userId, Guid organizationId, CancellationToken ct);

    Task<PublicOAuthConsentResult> DecideConsentAsync(
        Guid requestId, Guid userId, bool approve, CancellationToken ct);

    Task<(PublicOAuthTokenSet? Tokens, PublicOAuthError? Error)> ExchangeAuthorizationCodeAsync(
        string? code, string? redirectUri, string? clientId, string? codeVerifier, string? scope, CancellationToken ct);

    Task<(PublicOAuthTokenSet? Tokens, PublicOAuthError? Error)> RefreshAsync(
        string? refreshToken, string? clientId, string? scope, CancellationToken ct);

    Task<(PublicOAuthDeviceCodeResponse? Response, PublicOAuthError? Error)> CreateDeviceCodeAsync(
        string? clientId, string? scope, string verificationUri, CancellationToken ct);

    Task<PublicOAuthDeviceGrant?> FindDeviceGrantAsync(string? userCode, CancellationToken ct);

    Task<bool> RoleRefusesDeviceAsync(string? userCode, Guid userId, Guid organizationId, CancellationToken ct);

    Task<bool> DecideDeviceAsync(string? userCode, Guid userId, Guid organizationId, bool approve, CancellationToken ct);

    Task<(PublicOAuthTokenSet? Tokens, PublicOAuthError? Error)> PollDeviceCodeAsync(
        string? deviceCode, string? clientId, CancellationToken ct);

    Task RevokeAsync(string? token, string? clientId, CancellationToken ct);

    Task<PublicOAuthVerifyResult> VerifyAccessTokenAsync(string? token, CancellationToken ct);
}

public sealed class PublicOAuthService(InferenceApiDbContext db, TimeProvider? time = null) : IPublicOAuthService
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    public static bool IsIssuedBeforeInvalidation(DateTime issuedAt, DateTime? invalidatedAt)
    {
        if (invalidatedAt is not { } cutoff) return false;
        long issued = new DateTimeOffset(DateTime.SpecifyKind(issuedAt, DateTimeKind.Utc)).ToUnixTimeSeconds();
        long invalidated = new DateTimeOffset(DateTime.SpecifyKind(cutoff, DateTimeKind.Utc)).ToUnixTimeSeconds();
        return issued < invalidated;
    }

    public static bool IsLoopbackRedirectUri(string? redirectUri)
    {
        if (!Uri.TryCreate(redirectUri, UriKind.Absolute, out Uri? uri)) return false;
        if (uri.Scheme != Uri.UriSchemeHttp) return false;
        if (!string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            return false;
        string host = uri.Host.TrimStart('[').TrimEnd(']');
        if (host is not ("127.0.0.1" or "::1")) return false;
        if (uri.AbsolutePath != "/callback") return false;
        return uri.Port is > 0 and <= 65535;
    }

    public PublicOAuthAuthorizeValidation ValidateAuthorize(PublicOAuthAuthorizeRequest request)
    {
        bool trustedRedirect = IsLoopbackRedirectUri(request.RedirectUri);
        string redirect = trustedRedirect ? request.RedirectUri! : string.Empty;
        string state = request.State ?? string.Empty;

        PublicOAuthAuthorizeValidation Fail(string code, string description) =>
            new(false, new PublicOAuthError(code, description) { Redirectable = trustedRedirect }, [], Guid.Empty)
            {
                RedirectUri = redirect,
                State = state
            };

        if (!string.Equals(request.ClientId, PublicOAuthTokenCodec.ClientId, StringComparison.Ordinal))
            return new PublicOAuthAuthorizeValidation(false,
                new PublicOAuthError("unauthorized_client", "The client is not allowed to use this endpoint."), [], Guid.Empty)
            {
                RedirectUri = redirect,
                State = state
            };
        if (!trustedRedirect)
            return Fail("invalid_request", "The redirect URI must be a loopback http URI ending in /callback.");
        if (!string.Equals(request.ResponseType, "code", StringComparison.Ordinal))
            return Fail("unsupported_response_type", "Only response_type=code is supported.");
        if (string.IsNullOrEmpty(state) || state.Length > 500)
            return Fail("invalid_request", "state is required.");
        if (!string.Equals(request.CodeChallengeMethod, "S256", StringComparison.Ordinal))
            return Fail("invalid_request", "PKCE S256 is required.");
        if (!PublicOAuthTokenCodec.IsBase64Url(request.CodeChallenge ?? string.Empty, 43, 128))
            return Fail("invalid_request", "code_challenge is not a valid S256 challenge.");

        string[] scopes = ParseScopes(request.Scope, out bool scopesValid);
        if (!scopesValid || scopes.Length == 0)
            return Fail("invalid_scope", "The requested scope is not known.");

        return new PublicOAuthAuthorizeValidation(true, null, scopes, Guid.Empty)
        {
            RedirectUri = redirect,
            State = state,
            CodeChallenge = request.CodeChallenge!
        };
    }

    public async Task<PublicOAuthAuthorizeValidation> BeginConsentAsync(
        PublicOAuthAuthorizeValidation validation, Guid userId, Guid organizationId, CancellationToken ct)
    {
        PublicOAuthAuthorizationCode row = new()
        {
            Id = Guid.NewGuid(),
            ClientId = PublicOAuthTokenCodec.ClientId,
            UserId = userId,
            OrganizationId = organizationId,
            RedirectUri = validation.RedirectUri,
            CodeChallenge = validation.CodeChallenge,
            Scope = string.Join(' ', validation.Scopes),
            State = validation.State,
            CreatedAt = _time.GetUtcNow().UtcDateTime,
            ExpiresAt = _time.GetUtcNow().UtcDateTime.Add(PublicOAuthGrantTypes.AuthorizationCodeLifetime)
        };
        db.PublicOAuthAuthorizationCodes.Add(row);
        await db.SaveChangesAsync(ct);
        return validation with { RequestId = row.Id };
    }

    public async Task<PublicOAuthConsentResult> DecideConsentAsync(
        Guid requestId, Guid userId, bool approve, CancellationToken ct)
    {
        PublicOAuthAuthorizationCode? row = await db.PublicOAuthAuthorizationCodes
            .FirstOrDefaultAsync(r => r.Id == requestId && r.UserId == userId
                && r.ConsumedAt == null && r.CodeHash == null, ct);
        DateTime now = _time.GetUtcNow().UtcDateTime;
        if (row is null || row.ExpiresAt <= now)
            return new PublicOAuthConsentResult(null, new PublicOAuthError("invalid_request", "The authorization request is no longer valid."));

        if (!approve)
        {
            row.ConsumedAt = now;
            await db.SaveChangesAsync(ct);
            return new PublicOAuthConsentResult(Redirect(row.RedirectUri, null, row.State, "access_denied"), null);
        }

        if (!await RoleMayHoldAsync(row.Scope, row.UserId, row.OrganizationId, ct))
        {
            row.ConsumedAt = now;
            await db.SaveChangesAsync(ct);
            return new PublicOAuthConsentResult(Redirect(row.RedirectUri, null, row.State, "access_denied"), null);
        }

        string code = PublicOAuthTokenCodec.Generate(PublicOAuthTokenCodec.Prefix);
        row.CodeHash = PublicOAuthTokenCodec.Hash(code);
        await db.SaveChangesAsync(ct);
        return new PublicOAuthConsentResult(Redirect(row.RedirectUri, code, row.State, null), null);
    }

    public async Task<(PublicOAuthTokenSet? Tokens, PublicOAuthError? Error)> ExchangeAuthorizationCodeAsync(
        string? code, string? redirectUri, string? clientId, string? codeVerifier, string? scope, CancellationToken ct)
    {
        if (!string.Equals(clientId, PublicOAuthTokenCodec.ClientId, StringComparison.Ordinal))
            return (null, new PublicOAuthError("invalid_client", "The client is not allowed to use this endpoint."));
        if (string.IsNullOrEmpty(code) || string.IsNullOrEmpty(redirectUri) || string.IsNullOrEmpty(codeVerifier))
            return (null, InvalidGrant());

        string hash = PublicOAuthTokenCodec.Hash(code);
        PublicOAuthAuthorizationCode? row = await db.PublicOAuthAuthorizationCodes
            .FirstOrDefaultAsync(r => r.CodeHash == hash, ct);
        DateTime now = _time.GetUtcNow().UtcDateTime;
        if (row is null)
            return (null, InvalidGrant());
        if (row.ConsumedAt is not null)
        {
            List<Guid> issuedFamilies = await db.PublicOAuthTokens.AsNoTracking()
                .Where(t => t.RotatedFromId == row.Id).Select(t => t.FamilyId).Distinct().ToListAsync(ct);
            foreach (Guid issuedFamily in issuedFamilies) await RevokeFamilyAsync(issuedFamily, now, ct);
            await db.SaveChangesAsync(ct);
            return (null, InvalidGrant());
        }
        if (row.ExpiresAt <= now)
            return (null, InvalidGrant());
        if (!string.Equals(row.RedirectUri, redirectUri, StringComparison.Ordinal))
            return (null, InvalidGrant());
        if (!PublicOAuthTokenCodec.VerifyPkce(codeVerifier, row.CodeChallenge))
            return (null, InvalidGrant());
        if (!ScopeWithin(scope, row.Scope))
            return (null, new PublicOAuthError("invalid_scope", "The requested scope exceeds the granted scope."));
        if (await GrantStateAsync(row.UserId, row.OrganizationId, row.CreatedAt, ct) != GrantState.Active)
            return (null, InvalidGrant());

        row.ConsumedAt = now;
        PublicOAuthTokenSet tokens = await IssueAsync(null, row.UserId, row.OrganizationId, NarrowedScope(scope, row.Scope), row.Id, ct);
        if (!await SaveOrConflictAsync(ct)) return (null, InvalidGrant());
        return (tokens, null);
    }

    public async Task<(PublicOAuthTokenSet? Tokens, PublicOAuthError? Error)> RefreshAsync(
        string? refreshToken, string? clientId, string? scope, CancellationToken ct)
    {
        if (!string.Equals(clientId, PublicOAuthTokenCodec.ClientId, StringComparison.Ordinal))
            return (null, new PublicOAuthError("invalid_client", "The client is not allowed to use this endpoint."));
        if (string.IsNullOrEmpty(refreshToken))
            return (null, InvalidGrant());

        string hash = PublicOAuthTokenCodec.Hash(refreshToken);
        PublicOAuthToken? found = await db.PublicOAuthTokens.AsNoTracking()
            .FirstOrDefaultAsync(t => t.TokenHash == hash && t.Kind == "refresh", ct);
        if (found is null)
            return (null, InvalidGrant());
        return await InFamilyLockAsync(found.FamilyId, () => RefreshLockedAsync(hash, scope, ct), ct);
    }

    private async Task<(PublicOAuthTokenSet? Tokens, PublicOAuthError? Error)> RefreshLockedAsync(
        string hash, string? scope, CancellationToken ct)
    {
        PublicOAuthToken? row = await db.PublicOAuthTokens
            .FirstOrDefaultAsync(t => t.TokenHash == hash && t.Kind == "refresh", ct);
        DateTime now = _time.GetUtcNow().UtcDateTime;
        if (row is null)
            return (null, InvalidGrant());
        if (row.RevokedAt is not null)
            return (null, InvalidGrant());
        if (row.ConsumedAt is not null)
        {
            await RevokeFamilyAsync(row.FamilyId, now, ct);
            await db.SaveChangesAsync(ct);
            return (null, InvalidGrant());
        }
        if (row.ExpiresAt <= now)
            return (null, InvalidGrant());
        if (RequestsMediaEgress(scope) || !ScopeWithin(scope, row.Scope))
            return (null, new PublicOAuthError("invalid_scope", "The requested scope exceeds the granted scope."));
        GrantState state = await GrantStateAsync(row.UserId, row.OrganizationId, row.CreatedAt, ct);
        if (state == GrantState.SessionsInvalidated)
        {
            await RevokeFamilyAsync(row.FamilyId, now, ct);
            await db.SaveChangesAsync(ct);
            return (null, InvalidGrant());
        }
        if (state == GrantState.Inactive)
        {
            await RevokeFamilyAsync(row.FamilyId, now, ct);
            await db.SaveChangesAsync(ct);
            return (null, InvalidGrant());
        }
        if (state == GrantState.Suspended)
            return (null, new PublicOAuthError("access_denied", "This account or organization is suspended."));
        if (state != GrantState.Active)
            return (null, InvalidGrant());

        row.ConsumedAt = now;
        PublicOAuthTokenSet tokens = await IssueAsync(
            row.FamilyId, row.UserId, row.OrganizationId, NarrowedScope(scope, row.Scope), row.Id, ct);
        if (!await SaveOrConflictAsync(ct))
        {
            List<PublicOAuthToken> family = await db.PublicOAuthTokens
                .Where(t => t.FamilyId == row.FamilyId && t.RevokedAt == null).ToListAsync(ct);
            foreach (PublicOAuthToken token in family) token.RevokedAt = now;
            await db.SaveChangesAsync(ct);
            return (null, InvalidGrant());
        }
        return (tokens, null);
    }

    public async Task<(PublicOAuthDeviceCodeResponse? Response, PublicOAuthError? Error)> CreateDeviceCodeAsync(
        string? clientId, string? scope, string verificationUri, CancellationToken ct)
    {
        if (!string.Equals(clientId, PublicOAuthTokenCodec.ClientId, StringComparison.Ordinal))
            return (null, new PublicOAuthError("invalid_client", "The client is not allowed to use this endpoint."));
        string[] scopes = ParseScopes(scope, out bool scopesValid);
        if (!scopesValid || scopes.Length == 0)
            return (null, new PublicOAuthError("invalid_scope", "The requested scope is not known."));

        DateTime now = _time.GetUtcNow().UtcDateTime;
        string deviceCode = PublicOAuthTokenCodec.Generate(PublicOAuthTokenCodec.DevicePrefix);
        string userCode = PublicOAuthTokenCodec.NewUserCode();
        db.PublicOAuthDeviceCodes.Add(new PublicOAuthDeviceCode
        {
            Id = Guid.NewGuid(),
            DeviceCodeHash = PublicOAuthTokenCodec.Hash(deviceCode),
            UserCodeHash = PublicOAuthTokenCodec.HashUserCode(userCode),
            ClientId = PublicOAuthTokenCodec.ClientId,
            Scope = string.Join(' ', scopes),
            Status = "pending",
            IntervalSeconds = PublicOAuthGrantTypes.DeviceIntervalSeconds,
            CreatedAt = now,
            ExpiresAt = now.Add(PublicOAuthGrantTypes.DeviceCodeLifetime)
        });
        await db.SaveChangesAsync(ct);
        string complete = $"{verificationUri}?user_code={Uri.EscapeDataString(userCode)}";
        return (new PublicOAuthDeviceCodeResponse(
            deviceCode, userCode, verificationUri, complete,
            PublicOAuthGrantTypes.DeviceIntervalSeconds, (int)PublicOAuthGrantTypes.DeviceCodeLifetime.TotalSeconds), null);
    }

    public async Task<PublicOAuthDeviceGrant?> FindDeviceGrantAsync(string? userCode, CancellationToken ct)
    {
        string hash = PublicOAuthTokenCodec.HashUserCode(userCode);
        if (hash == PublicOAuthTokenCodec.Hash(string.Empty)) return null;
        PublicOAuthDeviceCode? row = await db.PublicOAuthDeviceCodes.AsNoTracking()
            .FirstOrDefaultAsync(d => d.UserCodeHash == hash && d.Status == "pending", ct);
        if (row is null || row.ExpiresAt <= _time.GetUtcNow().UtcDateTime) return null;
        return new PublicOAuthDeviceGrant(row.Id, row.Status, row.ExpiresAt, row.ClientId, row.Scope, row.CreatedAt);
    }

    public async Task<bool> RoleRefusesDeviceAsync(
        string? userCode, Guid userId, Guid organizationId, CancellationToken ct)
    {
        string hash = PublicOAuthTokenCodec.HashUserCode(userCode);
        if (hash == PublicOAuthTokenCodec.Hash(string.Empty)) return false;
        DateTime now = _time.GetUtcNow().UtcDateTime;
        PublicOAuthDeviceCode? row = await db.PublicOAuthDeviceCodes.AsNoTracking()
            .FirstOrDefaultAsync(d => d.UserCodeHash == hash && d.Status == "pending", ct);
        return row is not null && row.ExpiresAt > now && !await RoleMayHoldAsync(row.Scope, userId, organizationId, ct);
    }

    public async Task<bool> DecideDeviceAsync(
        string? userCode, Guid userId, Guid organizationId, bool approve, CancellationToken ct)
    {
        string hash = PublicOAuthTokenCodec.HashUserCode(userCode);
        if (hash == PublicOAuthTokenCodec.Hash(string.Empty)) return false;
        DateTime now = _time.GetUtcNow().UtcDateTime;
        PublicOAuthDeviceCode? row = await db.PublicOAuthDeviceCodes.AsNoTracking()
            .FirstOrDefaultAsync(d => d.UserCodeHash == hash && d.Status == "pending", ct);
        if (row is null || row.ExpiresAt <= now) return false;
        if (approve && !await RoleMayHoldAsync(row.Scope, userId, organizationId, ct)) return false;

        string status = approve ? "approved" : "denied";
        Guid? approvedUser = approve ? userId : null;
        Guid? approvedOrganization = approve ? organizationId : null;
        if (db.Database.IsRelational())
        {
            int decided = await db.PublicOAuthDeviceCodes
                .Where(d => d.Id == row.Id && d.Status == "pending" && d.ExpiresAt > now)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(d => d.Status, status)
                    .SetProperty(d => d.UserId, approvedUser)
                    .SetProperty(d => d.OrganizationId, approvedOrganization), ct);
            return decided == 1;
        }

        PublicOAuthDeviceCode tracked = await db.PublicOAuthDeviceCodes.FirstAsync(d => d.Id == row.Id, ct);
        if (tracked.Status != "pending") return false;
        tracked.Status = status;
        tracked.UserId = approvedUser;
        tracked.OrganizationId = approvedOrganization;
        await db.SaveChangesAsync(ct);
        return true;
    }

    public async Task<(PublicOAuthTokenSet? Tokens, PublicOAuthError? Error)> PollDeviceCodeAsync(
        string? deviceCode, string? clientId, CancellationToken ct)
    {
        if (!string.Equals(clientId, PublicOAuthTokenCodec.ClientId, StringComparison.Ordinal))
            return (null, new PublicOAuthError("invalid_client", "The client is not allowed to use this endpoint."));
        if (string.IsNullOrEmpty(deviceCode))
            return (null, InvalidGrant());

        string hash = PublicOAuthTokenCodec.Hash(deviceCode);
        PublicOAuthDeviceCode? row = await db.PublicOAuthDeviceCodes
            .FirstOrDefaultAsync(d => d.DeviceCodeHash == hash, ct);
        DateTime now = _time.GetUtcNow().UtcDateTime;
        if (row is null) return (null, InvalidGrant());
        if (row.ConsumedAt is not null) return (null, InvalidGrant());
        if (row.ExpiresAt <= now)
            return (null, new PublicOAuthError("expired_token", "The device code has expired."));
        if (row.Status == "denied")
            return (null, new PublicOAuthError("access_denied", "The user denied the request."));
        if (row.Status != "approved")
        {
            bool tooSoon = row.LastPolledAt is { } last && now - last < TimeSpan.FromSeconds(row.IntervalSeconds);
            row.LastPolledAt = now;
            if (tooSoon) row.IntervalSeconds += PublicOAuthGrantTypes.SlowDownIncrementSeconds;
            await db.SaveChangesAsync(ct);
            return (null, tooSoon
                ? new PublicOAuthError("slow_down", "Poll less frequently.")
                : new PublicOAuthError("authorization_pending", "The user has not answered yet."));
        }

        if (row.UserId is not Guid userId || row.OrganizationId is not Guid organizationId
            || await GrantStateAsync(userId, organizationId, row.CreatedAt, ct) != GrantState.Active)
            return (null, new PublicOAuthError("access_denied", "The grant is no longer usable."));

        row.ConsumedAt = now;
        PublicOAuthTokenSet tokens = await IssueAsync(null, userId, organizationId, row.Scope, null, ct);
        if (!await SaveOrConflictAsync(ct)) return (null, InvalidGrant());
        return (tokens, null);
    }

    public async Task RevokeAsync(string? token, string? clientId, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(token) || !string.Equals(clientId, PublicOAuthTokenCodec.ClientId, StringComparison.Ordinal))
            return;
        string hash = PublicOAuthTokenCodec.Hash(token);
        PublicOAuthToken? row = await db.PublicOAuthTokens.AsNoTracking().FirstOrDefaultAsync(t => t.TokenHash == hash, ct);
        if (row is null) return;
        await InFamilyLockAsync(row.FamilyId, async () =>
        {
            await RevokeFamilyAsync(row.FamilyId, _time.GetUtcNow().UtcDateTime, ct);
            await db.SaveChangesAsync(ct);
            return true;
        }, ct);
    }

    public async Task<PublicOAuthVerifyResult> VerifyAccessTokenAsync(string? token, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(token) || !PublicOAuthTokenCodec.IsAccessToken(token))
            return new PublicOAuthVerifyResult(PublicOAuthTokenStatus.Invalid, null);
        string hash = PublicOAuthTokenCodec.Hash(token);
        PublicOAuthToken? row = await db.PublicOAuthTokens.AsNoTracking()
            .FirstOrDefaultAsync(t => t.TokenHash == hash && t.Kind == "access", ct);
        if (row is null) return new PublicOAuthVerifyResult(PublicOAuthTokenStatus.Invalid, null);
        if (row.RevokedAt is not null)
            return new PublicOAuthVerifyResult(PublicOAuthTokenStatus.Revoked, null);
        if (row.ExpiresAt <= _time.GetUtcNow().UtcDateTime)
            return new PublicOAuthVerifyResult(PublicOAuthTokenStatus.Expired, null);
        return new PublicOAuthVerifyResult(PublicOAuthTokenStatus.Ok,
            new PublicOAuthTokenRow(row.Id, row.FamilyId, row.UserId, row.OrganizationId, row.Scope, row.CreatedAt, row.ExpiresAt));
    }

    private async Task<PublicOAuthTokenSet> IssueAsync(
        Guid? familyId, Guid userId, Guid organizationId, string scope, Guid? rotatedFromId, CancellationToken ct)
    {
        DateTime now = _time.GetUtcNow().UtcDateTime;
        Guid family = familyId ?? Guid.NewGuid();
        string access = PublicOAuthTokenCodec.Generate(PublicOAuthTokenCodec.AccessPrefix);
        string refresh = PublicOAuthTokenCodec.Generate(PublicOAuthTokenCodec.RefreshPrefix);
        db.PublicOAuthTokens.Add(new PublicOAuthToken
        {
            Id = Guid.NewGuid(),
            FamilyId = family,
            TokenHash = PublicOAuthTokenCodec.Hash(access),
            Kind = "access",
            ClientId = PublicOAuthTokenCodec.ClientId,
            UserId = userId,
            OrganizationId = organizationId,
            Scope = scope,
            CreatedAt = now,
            ExpiresAt = now.Add(PublicOAuthGrantTypes.AccessTokenLifetime)
        });
        db.PublicOAuthTokens.Add(new PublicOAuthToken
        {
            Id = Guid.NewGuid(),
            FamilyId = family,
            TokenHash = PublicOAuthTokenCodec.Hash(refresh),
            Kind = "refresh",
            ClientId = PublicOAuthTokenCodec.ClientId,
            UserId = userId,
            OrganizationId = organizationId,
            Scope = scope,
            CreatedAt = now,
            ExpiresAt = now.Add(PublicOAuthGrantTypes.RefreshTokenLifetime),
            RotatedFromId = rotatedFromId
        });
        await Task.CompletedTask;
        return new PublicOAuthTokenSet(access, refresh, (int)PublicOAuthGrantTypes.AccessTokenLifetime.TotalSeconds, scope);
    }

    private async Task<bool> SaveOrConflictAsync(CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear();
            return false;
        }
    }

    private async Task<T> InFamilyLockAsync<T>(Guid familyId, Func<Task<T>> body, CancellationToken ct)
    {
        if (!db.Database.IsNpgsql()) return await body();
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        string lockKey = "oauthfamily:" + familyId.ToString("D");
        await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtext({lockKey}))", ct);
        T result = await body();
        await transaction.CommitAsync(ct);
        return result;
    }

    private async Task<bool> RoleMayHoldAsync(string scope, Guid userId, Guid organizationId, CancellationToken ct)
    {
        bool wantsAdmin = scope.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Contains(ApiScopes.WebhooksManage, StringComparer.Ordinal);
        if (!wantsAdmin) return true;
        OrganizationRole? role = await db.OrganizationMemberships.AsNoTracking()
            .Where(m => m.UserId == userId && m.OrganizationId == organizationId)
            .Select(m => (OrganizationRole?)m.Role)
            .FirstOrDefaultAsync(ct);
        return role is OrganizationRole.Owner or OrganizationRole.Admin;
    }

    private async Task RevokeFamilyAsync(Guid familyId, DateTime now, CancellationToken ct)
    {
        List<PublicOAuthToken> rows = await db.PublicOAuthTokens
            .Where(t => t.FamilyId == familyId && t.RevokedAt == null).ToListAsync(ct);
        foreach (PublicOAuthToken row in rows) row.RevokedAt = now;
    }

    private enum GrantState
    {
        Active,
        Inactive,
        Suspended,
        SessionsInvalidated
    }

    private async Task<GrantState> GrantStateAsync(Guid userId, Guid organizationId, DateTime grantedAt, CancellationToken ct)
    {
        var user = await db.ApplicationUsers.AsNoTracking()
            .Where(u => u.Id == userId && !u.IsServiceAccount)
            .Select(u => new { u.TokensInvalidatedAt })
            .FirstOrDefaultAsync(ct);
        if (user is null) return GrantState.Inactive;
        bool orgActive = await db.Organizations.AsNoTracking()
            .AnyAsync(o => o.Id == organizationId && o.DeletedAt == null, ct);
        if (!orgActive) return GrantState.Inactive;
        if (await AccountSuspension.IsSuspendedAsync(db, organizationId, userId, ct))
            return GrantState.Suspended;
        bool member = await db.OrganizationMemberships.AsNoTracking()
            .AnyAsync(m => m.UserId == userId && m.OrganizationId == organizationId, ct);
        if (!member) return GrantState.Inactive;
        return IsIssuedBeforeInvalidation(grantedAt, user.TokensInvalidatedAt)
            ? GrantState.SessionsInvalidated
            : GrantState.Active;
    }

    private static string NarrowedScope(string? requested, string granted) =>
        string.IsNullOrWhiteSpace(requested)
            ? granted
            : string.Join(' ', requested.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.Ordinal));

    private static string[] ParseScopes(string? scope, out bool valid)
    {
        valid = true;
        if (string.IsNullOrWhiteSpace(scope)) return [];
        string[] scopes = scope.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (scopes.Any(s => !ApiScopes.IsKnown(s) || string.Equals(s, ApiScopes.MediaEgress, StringComparison.Ordinal)))
        {
            valid = false;
            return [];
        }
        return scopes.Distinct(StringComparer.Ordinal).ToArray();
    }

    private static bool RequestsMediaEgress(string? scope) =>
        scope is not null && scope.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Contains(ApiScopes.MediaEgress, StringComparer.Ordinal);

    private static bool ScopeWithin(string? requested, string granted)
    {
        if (string.IsNullOrWhiteSpace(requested)) return true;
        HashSet<string> grantedScopes = new(
            granted.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), StringComparer.Ordinal);
        return requested.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .All(grantedScopes.Contains);
    }

    private static PublicOAuthError InvalidGrant() =>
        new("invalid_grant", "The grant is invalid, expired or already used.");

    private static string Redirect(string redirectUri, string? code, string state, string? error)
    {
        List<string> query = [];
        if (error is not null) query.Add("error=" + Uri.EscapeDataString(error));
        if (code is not null) query.Add("code=" + Uri.EscapeDataString(code));
        query.Add("state=" + Uri.EscapeDataString(state));
        return redirectUri + "?" + string.Join('&', query);
    }
}
