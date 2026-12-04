using KultVibe.Application.Common;
using KultVibe.Application.Profiles;
using KultVibe.Shared.Wrappers;

namespace KultVibe.Application.Admin;

public sealed class AdminUserDto
{
    public Guid Id { get; init; }
    public string Email { get; init; } = string.Empty;
    public string? Handle { get; init; }
    public string UserType { get; init; } = string.Empty;
    public string[] Roles { get; init; } = Array.Empty<string>();
    public bool EmailVerified { get; init; }
    public bool PhoneVerified { get; init; }
    public bool IsFoundingMember { get; init; }
    public int? FoundingNumber { get; init; }
    public string? Source { get; init; }
    public bool Deleted { get; init; }
    public DateTime CreatedAt { get; init; }
}

public sealed class RoleRequest
{
    /// <summary>Streamer, OrgAdmin, Referee or Admin.</summary>
    public string Role { get; init; } = string.Empty;
}

public sealed class SourceBreakdownRowDto
{
    public string Source { get; init; } = string.Empty;
    public int WaitlistSignups { get; init; }
    public int Accounts { get; init; }
    public int VerifiedAccounts { get; init; }
}

public sealed class FoundingSettingsDto
{
    public int Limit { get; init; }
    public int Assigned { get; init; }
    public int FromWaitlist { get; init; }
    public int? LastNumber { get; init; }
}

public sealed class UpdateFoundingSettingsRequest
{
    public int Limit { get; init; }
}

public sealed class AuditLogDto
{
    public long Id { get; init; }
    public Guid? ActorUserId { get; init; }
    public string? ActorHandle { get; init; }
    public string Action { get; init; } = string.Empty;
    public string EntityType { get; init; } = string.Empty;
    public string? EntityId { get; init; }
    public string? Details { get; init; }
    public DateTime CreatedAt { get; init; }
}

public sealed class AiBudgetDto
{
    public string Feature { get; init; } = string.Empty;
    public decimal MonthlyLimitUsd { get; init; }
    public bool Enabled { get; init; }
    public decimal SpentThisMonthUsd { get; init; }
    public DateTime UpdatedAt { get; init; }
}

public sealed class SaveAiBudgetRequest
{
    public decimal MonthlyLimitUsd { get; init; }
    public bool Enabled { get; init; }
}

public interface IAdminService
{
    Task<PagedResult<AdminUserDto>> UsersAsync(string? query, PageQuery page, CancellationToken ct = default);
    Task<AdminUserDto> GrantRoleAsync(Guid userId, RoleRequest request, AdminActor actor, CancellationToken ct = default);
    Task<AdminUserDto> RevokeRoleAsync(Guid userId, string role, AdminActor actor, CancellationToken ct = default);
    Task<SourceBreakdownRowDto[]> SourcesAsync(CancellationToken ct = default);
    Task<FoundingSettingsDto> FoundingSettingsAsync(CancellationToken ct = default);
    Task<FoundingSettingsDto> UpdateFoundingSettingsAsync(UpdateFoundingSettingsRequest request, AdminActor actor, CancellationToken ct = default);
    Task<PagedResult<AuditLogDto>> AuditAsync(PageQuery page, CancellationToken ct = default);
    Task<AiBudgetDto[]> AiBudgetsAsync(CancellationToken ct = default);
    Task<AiBudgetDto> SaveAiBudgetAsync(string feature, SaveAiBudgetRequest request, AdminActor actor, CancellationToken ct = default);
}

/// <summary>AI features ask this before every call (Phase 2: no feature calls it yet).</summary>
public interface IAiBudgetGuard
{
    Task<bool> IsAllowedAsync(string feature, CancellationToken ct = default);
}

/// <summary>Founding Members (SRS D13 / ENG-07) and referral conversion, run when an account becomes verified.</summary>
public interface IAccountLifecycle
{
    /// <summary>At registration: records the referral code (if it is a member's) and the acquisition source.</summary>
    Task ApplySignupRefAsync(Domain.Identity.User user, string? referralCode, string? source, CancellationToken ct = default);
    /// <summary>
    /// When the account counts as verified (email; plus phone when phone verification is on): assigns the
    /// Founding number if eligible, gives the user a referral code, and converts their referral. Idempotent.
    /// </summary>
    Task OnVerifiedAsync(Guid userId, CancellationToken ct = default);
}
