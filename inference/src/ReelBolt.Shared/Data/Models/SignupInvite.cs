namespace ReelBolt.Shared.Data.Models;

/// <summary>
/// A signup invite code for the first weeks of the open beta (the Go API's <c>SIGNUP_INVITE_ONLY</c> switch). Only the
/// SHA-256 of the code is stored; the platform admin sees the plain code once, when it is created. The Go API
/// consumes a use by an atomic update of <see cref="UsedCount"/>. Owned by the Inference API schema (<c>signup_invites</c>).
/// </summary>
public class SignupInvite
{
    public Guid Id { get; set; }

    /// <summary>Lower-case hex SHA-256 of the code as typed (trimmed, upper-cased).</summary>
    public string CodeHash { get; set; } = string.Empty;

    /// <summary>Who the invite is for, for the admin's own bookkeeping.</summary>
    public string? Label { get; set; }

    public int MaxUses { get; set; } = 1;
    public int UsedCount { get; set; }
    public DateTime? ExpiresAt { get; set; }
    public DateTime? RevokedAt { get; set; }
    public Guid? CreatedByUserId { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
