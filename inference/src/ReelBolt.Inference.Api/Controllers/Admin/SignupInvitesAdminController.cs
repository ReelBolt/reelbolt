using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Shared.Auth;
using ReelBolt.Shared.Data.Models;

namespace ReelBolt.Inference.Api.Controllers.Admin;

/// <summary>Body of an invite creation.</summary>
public sealed record CreateSignupInviteRequest(string? Label, int? MaxUses, int? ExpiresInDays);

/// <summary>An invite as the admin lists it; the plain code is only in <see cref="CreatedSignupInvite"/>.</summary>
public sealed record SignupInviteDto(Guid Id, string? Label, int MaxUses, int UsedCount, DateTime? ExpiresAt, DateTime? RevokedAt, DateTime CreatedAt);

/// <summary>A new invite with its plain code, shown once.</summary>
public sealed record CreatedSignupInvite(SignupInviteDto Invite, string Code);

/// <summary>
/// Platform-admin management of the signup invite codes that open an account while <c>SIGNUP_INVITE_ONLY</c> is on.
/// The Go API checks and consumes the codes; only their SHA-256 is stored.
/// </summary>
[ApiController]
[Route("api/v1/admin/signup-invites")]
[Authorize]
public class SignupInvitesAdminController(InferenceApiDbContext db, ICurrentUser currentUser, TimeProvider? time = null) : ControllerBase
{
    public const int MaxUsesCeiling = 1000;
    public const int MaxExpiryDays = 365;
    private const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";

    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <summary>Lower-case hex SHA-256 of the normalized (trimmed, upper-cased) code: the value the Go API looks up.</summary>
    public static string HashCode(string code) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(code.Trim().ToUpperInvariant()))).ToLowerInvariant();

    [HttpGet]
    public async Task<IActionResult> List(CancellationToken ct)
    {
        if (!currentUser.IsPlatformAdmin) return Forbid();
        var rows = await db.SignupInvites.AsNoTracking().OrderByDescending(i => i.CreatedAt).Take(500).ToListAsync(ct);
        return Ok(rows.Select(ToDto));
    }

    [HttpPost]
    public async Task<IActionResult> Create([FromBody] CreateSignupInviteRequest? request, CancellationToken ct)
    {
        if (!currentUser.IsPlatformAdmin) return Forbid();
        int maxUses = request?.MaxUses ?? 1;
        if (maxUses < 1 || maxUses > MaxUsesCeiling) return BadRequest(new { error = "INVALID_MAX_USES" });
        if (request?.ExpiresInDays is { } days && (days < 1 || days > MaxExpiryDays)) return BadRequest(new { error = "INVALID_EXPIRY" });

        DateTime now = _time.GetUtcNow().UtcDateTime;
        string code = NewCode();
        SignupInvite invite = new()
        {
            Id = Guid.NewGuid(),
            CodeHash = HashCode(code),
            Label = request?.Label?.Trim() is { Length: > 0 } label ? label[..Math.Min(label.Length, 200)] : null,
            MaxUses = maxUses,
            ExpiresAt = request?.ExpiresInDays is { } expires ? now.AddDays(expires) : null,
            CreatedByUserId = currentUser.UserId,
            CreatedAt = now
        };
        db.SignupInvites.Add(invite);
        await db.SaveChangesAsync(ct);
        return Ok(new CreatedSignupInvite(ToDto(invite), code));
    }

    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Revoke(Guid id, CancellationToken ct)
    {
        if (!currentUser.IsPlatformAdmin) return Forbid();
        SignupInvite? invite = await db.SignupInvites.FirstOrDefaultAsync(i => i.Id == id, ct);
        if (invite is null) return NotFound();
        invite.RevokedAt ??= _time.GetUtcNow().UtcDateTime;
        await db.SaveChangesAsync(ct);
        return Ok(ToDto(invite));
    }

    private static string NewCode()
    {
        Span<char> chars = stackalloc char[12];
        for (int i = 0; i < chars.Length; i++) chars[i] = Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)];
        return $"{new string(chars[..4])}-{new string(chars[4..8])}-{new string(chars[8..])}";
    }

    private static SignupInviteDto ToDto(SignupInvite i) => new(i.Id, i.Label, i.MaxUses, i.UsedCount, i.ExpiresAt, i.RevokedAt, i.CreatedAt);
}
