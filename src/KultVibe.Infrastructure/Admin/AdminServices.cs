using KultVibe.Application.Admin;
using KultVibe.Application.Common;
using KultVibe.Domain.Admin;
using KultVibe.Domain.Exceptions;
using KultVibe.Domain.Identity;
using KultVibe.Domain.Profiles;
using KultVibe.Infrastructure.Common;
using KultVibe.Infrastructure.Persistence;
using KultVibe.Infrastructure.Profiles;
using KultVibe.Shared.Wrappers;
using Microsoft.EntityFrameworkCore;

namespace KultVibe.Infrastructure.Admin;

public sealed class AdminService : IAdminService
{
    private readonly ApplicationDbContext _db;
    private readonly IAuditTrail _audit;
    private readonly TimeProvider _time;

    private readonly ISecurityAlerts? _alerts;

    public AdminService(ApplicationDbContext db, IAuditTrail audit, TimeProvider time, ISecurityAlerts? alerts = null)
    {
        _db = db; _audit = audit; _time = time; _alerts = alerts;
    }

    private Task AlertRoleChangeAsync(User user, string verb, Role role, AdminActor actor, CancellationToken ct)
        => _alerts?.RaiseAsync(ISecurityAlerts.RoleChange, $"Role {verb}: {role}",
               $"{role} was {verb} for @{user.Handle ?? user.Id.ToString()} by admin {actor.UserId} from {actor.Ip ?? "an unknown address"} at {Now:u}.",
               $"{user.Id}:{role}:{verb}", ct) ?? Task.CompletedTask;

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    public async Task<PagedResult<AdminUserDto>> UsersAsync(string? query, PageQuery page, CancellationToken ct = default)
    {
        var (p, size) = page.Normalised(100);
        var q = _db.Users.AsNoTracking().AsQueryable();
        if (!string.IsNullOrWhiteSpace(query))
        {
            var term = "%" + query.Trim().TrimStart('@').ToLowerInvariant().Replace("[", "[[]").Replace("%", "[%]").Replace("_", "[_]") + "%";
            q = q.Where(u => EF.Functions.Like(u.Email, term) || (u.HandleNormalized != null && EF.Functions.Like(u.HandleNormalized, term)));
        }
        var result = await q.OrderByDescending(u => u.CreatedAt).ToPageAsync(p, size, ct);
        return new PagedResult<AdminUserDto> { Items = result.Items.Select(ToDto).ToList(), Total = result.Total, Page = p, PageSize = size };
    }

    public async Task<AdminUserDto> GrantRoleAsync(Guid userId, RoleRequest request, AdminActor actor, CancellationToken ct = default)
    {
        var role = ParseRole(request.Role);
        var user = await _db.Users.FirstOrDefaultAsync(u => u.Id == userId && u.DeletedAt == null, ct) ?? throw new NotFoundException("User not found");
        if (!user.IsEmailVerified) throw new BusinessRuleException("Only verified accounts can be given roles");
        if (user.HasRole(role)) throw new ConflictException($"Already has the {role} role");
        user.Roles.Add(new UserRole { UserId = user.Id, Role = role, GrantedAt = Now });
        _audit.Record(actor.UserId, "user.role.grant", "User", user.Id.ToString(), new { role = role.ToString() }, actor.Ip);
        await _db.SaveChangesAsync(ct);
        await AlertRoleChangeAsync(user, "granted", role, actor, ct);
        return ToDto(user);
    }

    public async Task<AdminUserDto> RevokeRoleAsync(Guid userId, string role, AdminActor actor, CancellationToken ct = default)
    {
        var parsed = ParseRole(role);
        var user = await _db.Users.FirstOrDefaultAsync(u => u.Id == userId, ct) ?? throw new NotFoundException("User not found");
        var existing = user.Roles.FirstOrDefault(r => r.Role == parsed) ?? throw new NotFoundException($"Does not have the {parsed} role");
        if (parsed == Role.Admin)
        {
            if (actor.UserId == userId) throw new BusinessRuleException("You cannot remove your own Admin role");
            if (await _db.UserRoles.CountAsync(r => r.Role == Role.Admin, ct) <= 1) throw new BusinessRuleException("At least one admin must remain");
        }
        user.Roles.Remove(existing);
        _audit.Record(actor.UserId, "user.role.revoke", "User", user.Id.ToString(), new { role = parsed.ToString() }, actor.Ip);
        await _db.SaveChangesAsync(ct);
        await AlertRoleChangeAsync(user, "removed", parsed, actor, ct);
        return ToDto(user);
    }

    public async Task<SourceBreakdownRowDto[]> SourcesAsync(CancellationToken ct = default)
    {
        var waitlist = await _db.WaitlistEntries.AsNoTracking().GroupBy(w => w.Source ?? ReferralCodes.Direct)
            .Select(g => new { Source = g.Key, Count = g.Count() }).ToListAsync(ct);
        var accounts = await _db.Users.AsNoTracking().Where(u => u.DeletedAt == null).GroupBy(u => u.Source ?? ReferralCodes.Direct)
            .Select(g => new { Source = g.Key, Count = g.Count(), Verified = g.Count(u => u.EmailVerifiedAt != null) }).ToListAsync(ct);
        return waitlist.Select(w => w.Source).Union(accounts.Select(a => a.Source))
            .Select(s => new SourceBreakdownRowDto
            {
                Source = s,
                WaitlistSignups = waitlist.FirstOrDefault(w => w.Source == s)?.Count ?? 0,
                Accounts = accounts.FirstOrDefault(a => a.Source == s)?.Count ?? 0,
                VerifiedAccounts = accounts.FirstOrDefault(a => a.Source == s)?.Verified ?? 0,
            })
            .OrderByDescending(r => r.WaitlistSignups + r.Accounts).ThenBy(r => r.Source).ToArray();
    }

    public async Task<FoundingSettingsDto> FoundingSettingsAsync(CancellationToken ct = default)
    {
        var limit = await AccountLifecycle.FoundingLimitAsync(_db, ct);
        var assigned = await _db.Users.CountAsync(u => u.FoundingNumber != null, ct);
        var fromWaitlist = await _db.Users.CountAsync(u => u.FoundingNumber != null && _db.WaitlistEntries.Any(w => w.Email == u.Email), ct);
        var last = await _db.Users.MaxAsync(u => u.FoundingNumber, ct);
        return new FoundingSettingsDto { Limit = limit, Assigned = assigned, FromWaitlist = fromWaitlist, LastNumber = last };
    }

    public async Task<FoundingSettingsDto> UpdateFoundingSettingsAsync(UpdateFoundingSettingsRequest request, AdminActor actor, CancellationToken ct = default)
    {
        if (request.Limit is < 0 or > 1_000_000) throw new ValidationException("Limit must be between 0 and 1,000,000");
        var setting = await _db.AppSettings.FirstOrDefaultAsync(s => s.Key == AppSetting.FoundingMembersLimit, ct);
        var before = setting?.Value;
        if (setting is null)
        {
            setting = new AppSetting { Key = AppSetting.FoundingMembersLimit };
            _db.AppSettings.Add(setting);
        }
        setting.Value = request.Limit.ToString();
        setting.UpdatedAt = Now;
        setting.UpdatedByUserId = actor.UserId;
        _audit.Record(actor.UserId, "settings.founding.limit", "AppSetting", AppSetting.FoundingMembersLimit, new { before, after = setting.Value }, actor.Ip);
        await _db.SaveChangesAsync(ct);
        return await FoundingSettingsAsync(ct);
    }

    public async Task<PagedResult<AuditLogDto>> AuditAsync(PageQuery page, CancellationToken ct = default)
    {
        var (p, size) = page.Normalised(100);
        var result = await _db.AuditLogs.AsNoTracking().OrderByDescending(a => a.Id).ToPageAsync(p, size, ct);
        var refs = await PlayerRefs.LoadAsync(_db, result.Items.Where(a => a.ActorUserId != null).Select(a => a.ActorUserId!.Value), ct);
        return new PagedResult<AuditLogDto>
        {
            Items = result.Items.Select(a => new AuditLogDto
            {
                Id = a.Id, ActorUserId = a.ActorUserId, ActorHandle = a.ActorUserId is null ? null : refs.Get(a.ActorUserId.Value).Handle,
                Action = a.Action, EntityType = a.EntityType, EntityId = a.EntityId, Details = a.Details, CreatedAt = a.CreatedAt,
            }).ToList(),
            Total = result.Total, Page = p, PageSize = size,
        };
    }

    public async Task<AiBudgetDto[]> AiBudgetsAsync(CancellationToken ct = default)
    {
        var monthStart = new DateTime(Now.Year, Now.Month, 1, 0, 0, 0, DateTimeKind.Utc);
        var budgets = await _db.AiBudgets.AsNoTracking().OrderBy(b => b.Feature).ToListAsync(ct);
        var spend = await _db.AiUsage.AsNoTracking().Where(u => u.CreatedAt >= monthStart).GroupBy(u => u.Feature)
            .Select(g => new { Feature = g.Key, Cost = g.Sum(u => u.CostUsd) }).ToDictionaryAsync(x => x.Feature, x => x.Cost, ct);
        return budgets.Select(b => new AiBudgetDto
        {
            Feature = b.Feature, MonthlyLimitUsd = b.MonthlyLimitUsd, Enabled = b.Enabled, SpentThisMonthUsd = spend.GetValueOrDefault(b.Feature), UpdatedAt = b.UpdatedAt,
        }).ToArray();
    }

    public async Task<AiBudgetDto> SaveAiBudgetAsync(string feature, SaveAiBudgetRequest request, AdminActor actor, CancellationToken ct = default)
    {
        var key = (feature ?? string.Empty).Trim().ToLowerInvariant();
        if (key.Length is < 2 or > 60 || !key.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')) throw new ValidationException("Feature must be 2 to 60 letters, numbers, dashes or underscores");
        if (request.MonthlyLimitUsd is < 0 or > 100_000) throw new ValidationException("Monthly limit must be between 0 and 100,000 USD");
        var budget = await _db.AiBudgets.FirstOrDefaultAsync(b => b.Feature == key, ct);
        var before = budget is null ? null : new { budget.MonthlyLimitUsd, budget.Enabled };
        if (budget is null)
        {
            budget = new AiBudget { Feature = key };
            _db.AiBudgets.Add(budget);
        }
        budget.MonthlyLimitUsd = request.MonthlyLimitUsd;
        budget.Enabled = request.Enabled;
        budget.UpdatedAt = Now;
        budget.UpdatedByUserId = actor.UserId;
        _audit.Record(actor.UserId, "ai.budget.save", "AiBudget", key, new { before, after = new { request.MonthlyLimitUsd, request.Enabled } }, actor.Ip);
        await _db.SaveChangesAsync(ct);
        return (await AiBudgetsAsync(ct)).First(b => b.Feature == key);
    }

    private static Role ParseRole(string? role)
        => Enum.TryParse<Role>(role?.Trim(), true, out var r) && Enum.IsDefined(r) ? r : throw new ValidationException("Role must be Streamer, OrgAdmin, Referee or Admin");

    private static AdminUserDto ToDto(User u) => new()
    {
        Id = u.Id, Email = u.Email, Handle = u.Handle, UserType = u.UserType.ToString(), Roles = u.Roles.Select(r => r.Role.ToString()).OrderBy(r => r).ToArray(),
        EmailVerified = u.IsEmailVerified, PhoneVerified = u.PhoneVerifiedAt is not null, IsFoundingMember = u.IsFoundingMember, FoundingNumber = u.FoundingNumber,
        Source = u.Source, Deleted = u.DeletedAt is not null, CreatedAt = u.CreatedAt,
    };
}

/// <summary>An AI feature runs only when its budget row exists, is enabled, and this month's spend is under the limit.</summary>
public sealed class AiBudgetGuard : IAiBudgetGuard
{
    private readonly ApplicationDbContext _db;
    private readonly TimeProvider _time;

    public AiBudgetGuard(ApplicationDbContext db, TimeProvider time)
    {
        _db = db; _time = time;
    }

    public async Task<bool> IsAllowedAsync(string feature, CancellationToken ct = default)
    {
        var budget = await _db.AiBudgets.AsNoTracking().FirstOrDefaultAsync(b => b.Feature == feature, ct);
        if (budget is null || !budget.Enabled) return false;
        var now = _time.GetUtcNow().UtcDateTime;
        var monthStart = new DateTime(now.Year, now.Month, 1, 0, 0, 0, DateTimeKind.Utc);
        var spent = await _db.AiUsage.Where(u => u.Feature == feature && u.CreatedAt >= monthStart).SumAsync(u => (decimal?)u.CostUsd, ct) ?? 0;
        return spent < budget.MonthlyLimitUsd;
    }
}
