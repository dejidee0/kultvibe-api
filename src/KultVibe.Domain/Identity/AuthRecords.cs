using KultVibe.Domain.Common;

namespace KultVibe.Domain.Identity;

public enum OtpPurpose
{
    VerifyEmail = 1,
    ResetPassword = 2,
    VerifyPhone = 3,
}

/// <summary>
/// A 6-digit one-time code. Only a keyed hash is stored; the code itself exists only in the
/// email. Valid for 10 minutes and for at most <see cref="MaxAttempts"/> guesses.
/// </summary>
public class OtpCode : BaseEntity
{
    public const int MaxAttempts = 5;
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    public Guid UserId { get; set; }
    public OtpPurpose Purpose { get; set; }
    public string CodeHash { get; set; } = string.Empty;
    public DateTime ExpiresAt { get; set; }
    public int Attempts { get; set; }
    public DateTime? ConsumedAt { get; set; }

    /// <summary>Phone codes only: the number (234XXXXXXXXXX) the code was sent to.</summary>
    public string? Destination { get; set; }
    /// <summary>Phone codes only: provider message id and the latest delivery status from its webhook.</summary>
    public string? ProviderMessageId { get; set; }
    public string? DeliveryStatus { get; set; }
    public DateTime? DeliveryUpdatedAt { get; set; }

    public bool IsUsable(DateTime now) => ConsumedAt is null && Attempts < MaxAttempts && now < ExpiresAt;
}

/// <summary>
/// A refresh token. Only its SHA-256 hash is stored. Every use rotates it: the old token is
/// revoked and points at its replacement. Presenting a token that was already rotated is
/// treated as theft and revokes the whole family (TDD section 9).
/// </summary>
public class RefreshToken : BaseEntity
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromDays(7);

    public Guid UserId { get; set; }
    public string TokenHash { get; set; } = string.Empty;

    /// <summary>All tokens descended from one sign-in share a family.</summary>
    public Guid FamilyId { get; set; }
    public DateTime ExpiresAt { get; set; }
    public DateTime? RevokedAt { get; set; }
    public string? RevokedReason { get; set; }
    public Guid? ReplacedByTokenId { get; set; }
    public string? CreatedByIp { get; set; }

    /// <summary>Optimistic concurrency: two requests rotating the same token cannot both win.</summary>
    public byte[] RowVersion { get; set; } = Array.Empty<byte>();

    public bool IsActive(DateTime now) => RevokedAt is null && now < ExpiresAt;
}

public enum ExternalProvider
{
    Google = 1,
    Discord = 2,
}

/// <summary>Links a user to a Google or Discord account.</summary>
public class ExternalLogin : BaseEntity
{
    public Guid UserId { get; set; }
    public ExternalProvider Provider { get; set; }
    public string ProviderUserId { get; set; } = string.Empty;
    public string? Email { get; set; }
}

/// <summary>
/// One OAuth sign-in attempt: the hashed state, the PKCE verifier, and after the callback the
/// hashed one-time code the frontend exchanges by POST. No token ever travels in a URL.
/// </summary>
public class OAuthFlow : BaseEntity
{
    public static readonly TimeSpan StateLifetime = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan ExchangeLifetime = TimeSpan.FromMinutes(1);

    public ExternalProvider Provider { get; set; }
    public string StateHash { get; set; } = string.Empty;
    public string CodeVerifier { get; set; } = string.Empty;
    public string ReturnTo { get; set; } = "/dashboard";
    public DateTime ExpiresAt { get; set; }

    public Guid? UserId { get; set; }
    public string? ExchangeCodeHash { get; set; }
    public DateTime? ExchangeExpiresAt { get; set; }
    public DateTime? ConsumedAt { get; set; }
}
