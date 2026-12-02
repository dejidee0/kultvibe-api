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

    public DateTime? EmailVerifiedAt { get; set; }
    public DateTime? OnboardedAt { get; set; }
    public DateTime? LastLoginAt { get; set; }

    /// <summary>Soft delete (XCT-12). Deleted users cannot sign in.</summary>
    public DateTime? DeletedAt { get; set; }

    public List<UserRole> Roles { get; set; } = new();

    public bool IsEmailVerified => EmailVerifiedAt.HasValue;
    public bool HasRole(Role role) => Roles.Any(r => r.Role == role);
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
