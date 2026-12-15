using KultVibe.Domain.Common;
using KultVibe.Domain.Enums;

namespace KultVibe.Domain.Identity;

/// <summary>
/// A KultVibe account (TDD section 4). One person picks one <see cref="UserType"/>;
/// extra capabilities (Streamer, OrgAdmin, Referee, Admin) live in <see cref="Roles"/>.
/// </summary>
public class User : BaseEntity
{
    /// <summary>Lower-cased, trimmed email. Unique.</summary>
    public string Email { get; set; } = string.Empty;

    /// <summary>Public handle as typed. Null until onboarding sets it.</summary>
    public string? Handle { get; set; }

    /// <summary>Lower-cased handle for case-insensitive uniqueness. Null until set.</summary>
    public string? HandleNormalized { get; set; }

    /// <summary>ASP.NET Core password hash. Null for accounts created through Google or Discord only.</summary>
    public string? PasswordHash { get; set; }

    public UserType UserType { get; set; } = UserType.Gamer;
    public string? CompanyName { get; set; }

    /// <summary>Comma-separated interest votes (Music, Tech, Lifestyle), same values as the waitlist.</summary>
    public string? Interests { get; set; }

    /// <summary>Deprecated category kept for stored-data compatibility (never removed).</summary>
    public Vertical? PrimaryVertical { get; set; }

    /// <summary>Comma-separated games picked during onboarding.</summary>
    public string? Games { get; set; }
    public string? City { get; set; }

    // Profile (Phase 2, Prompt 3)
    public string? Bio { get; set; }
    /// <summary>Cloudinary delivery URL of the confirmed avatar upload.</summary>
    public string? AvatarUrl { get; set; }
    public string? AvatarPublicId { get; set; }
    /// <summary>One of the six geopolitical zones.</summary>
    public string? Region { get; set; }
    public string? MainGame { get; set; }

    /// <summary>
    /// Legacy plaintext phone. Prompt 5 stops writing it: the number lives encrypted in
    /// <see cref="PhoneEncrypted"/> and is looked up by <see cref="PhoneHash"/>. Kept (never removed) for additive migrations.
    /// </summary>
    public string? Phone { get; set; }
    /// <summary>Verified phone (234XXXXXXXXXX) encrypted with ASP.NET Core Data Protection.</summary>
    public string? PhoneEncrypted { get; set; }
    /// <summary>Keyed hash of the normalised phone: uniqueness and lookups without decrypting.</summary>
    public string? PhoneHash { get; set; }
    public DateTime? PhoneVerifiedAt { get; set; }

    /// <summary>Founding Member (SRS D13 / ENG-07): waitlist emails that register and the first verified accounts.</summary>
    public bool IsFoundingMember { get; set; }
    /// <summary>Sequential, unique, never reused.</summary>
    public int? FoundingNumber { get; set; }
    public DateTime? FoundingAssignedAt { get; set; }

    /// <summary>This user's own referral code (unique).</summary>
    public string? ReferralCode { get; set; }
    /// <summary>The code this user signed up with, if any.</summary>
    public string? ReferredByCode { get; set; }
    /// <summary>Acquisition channel from ?ref= (see WaitlistEntry.Source).</summary>
    public string? Source { get; set; }

    // Consent (Prompt 4). Terms acceptance is required to register; marketing is opt-in.
    public DateTime? AcceptedTermsAt { get; set; }
    public string? TermsVersion { get; set; }
    public bool MarketingConsent { get; set; }
    public DateTime? MarketingConsentAt { get; set; }

    public DateTime? EmailVerifiedAt { get; set; }
    public DateTime? OnboardedAt { get; set; }
    public DateTime? LastLoginAt { get; set; }

    /// <summary>
    /// Access tokens issued before this moment are rejected ("Sign out all devices", password change,
    /// account deletion). Null means no cut-off.
    /// </summary>
    public DateTime? TokensValidAfter { get; set; }

    /// <summary>Soft delete (XCT-12). Deleted users cannot sign in.</summary>
    public DateTime? DeletedAt { get; set; }

    public List<UserRole> Roles { get; set; } = new();

    public bool IsEmailVerified => EmailVerifiedAt.HasValue;
    public bool HasRole(Role role) => Roles.Any(r => r.Role == role);
    /// <summary>Admins and referees need TOTP MFA and get shorter sessions.</summary>
    public bool IsPrivileged => Roles.Any(r => r.Role is Role.Admin or Role.Referee);
}

/// <summary>Capability granted on top of the user type (TDD 4: UserRoles table).</summary>
public class UserRole
{
    public Guid UserId { get; set; }
    public Role Role { get; set; }
    public DateTime GrantedAt { get; set; } = DateTime.UtcNow;
}

public enum Role
{
    Streamer = 1,
    OrgAdmin = 2,
    Referee = 3,
    Admin = 4,
}
