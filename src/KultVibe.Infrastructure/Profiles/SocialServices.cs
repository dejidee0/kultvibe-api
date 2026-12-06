using KultVibe.Application.Admin;
using KultVibe.Application.Common;
using KultVibe.Application.Identity;
using KultVibe.Application.Profiles;
using KultVibe.Domain.Admin;
using KultVibe.Domain.Compete;
using KultVibe.Domain.Exceptions;
using KultVibe.Domain.Identity;
using KultVibe.Domain.Profiles;
using KultVibe.Infrastructure.Common;
using KultVibe.Infrastructure.Persistence;
using KultVibe.Shared.Wrappers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace KultVibe.Infrastructure.Profiles;

/// <summary>Loads the public face of users (handle, avatar, Founding badge) in one query.</summary>
public static class PlayerRefs
{
    public static async Task<Dictionary<Guid, PlayerRefDto>> LoadAsync(ApplicationDbContext db, IEnumerable<Guid> ids, CancellationToken ct)
    {
        var set = ids.Distinct().ToArray();
        if (set.Length == 0) return new();
        return await db.Users.AsNoTracking().IgnoreAutoIncludes().Where(u => set.Contains(u.Id))
            .Select(u => new { u.Id, Ref = new PlayerRefDto { Handle = u.DeletedAt == null ? u.Handle : null, AvatarUrl = u.DeletedAt == null ? u.AvatarUrl : null, IsFoundingMember = u.IsFoundingMember, FoundingNumber = u.FoundingNumber } })
            .ToDictionaryAsync(x => x.Id, x => x.Ref, ct);
    }

    public static PlayerRefDto Get(this Dictionary<Guid, PlayerRefDto> refs, Guid id) => refs.TryGetValue(id, out var r) ? r : new PlayerRefDto();
}

public sealed class NotificationService : INotificationService
{
    private readonly ApplicationDbContext _db;
    private readonly IRealtimePublisher _realtime;
    private readonly INotificationEmailSender _email;
    private readonly TimeProvider _time;
    private readonly ILogger<NotificationService> _logger;

    public NotificationService(ApplicationDbContext db, IRealtimePublisher realtime, INotificationEmailSender email, TimeProvider time, ILogger<NotificationService> logger)
    {
        _db = db; _realtime = realtime; _email = email; _time = time; _logger = logger;
    }

    public async Task NotifyAsync(Guid userId, string type, string title, string? body, string? link, bool email = false, CancellationToken ct = default)
    {
        var user = await _db.Users.AsNoTracking().IgnoreAutoIncludes().Where(u => u.Id == userId && u.DeletedAt == null)
            .Select(u => new { u.Email, u.Handle }).FirstOrDefaultAsync(ct);
        if (user is null) return;

        var n = new Notification { UserId = userId, Type = type, Title = Trim(title, 140)!, Body = Trim(body, 500), Link = link, CreatedAt = _time.GetUtcNow().UtcDateTime };
        _db.Notifications.Add(n);
        await _db.SaveChangesAsync(ct);

        try { await _realtime.ToUserAsync(userId, IRealtimePublisher.NotificationReceived, ToDto(n), ct); }
        catch (Exception ex) { _logger.LogWarning(ex, "Realtime push failed for a notification"); }

        if (email)
        {
            try { await _email.SendAsync(user.Email, user.Handle, title, title, body ?? string.Empty, link, ct); }
            catch (Exception ex) { _logger.LogError(ex, "Notification email failed ({Type})", type); }
        }
    }

    public async Task<PagedResult<NotificationDto>> ListAsync(Guid userId, bool unreadOnly, PageQuery page, CancellationToken ct = default)
    {
        var (p, size) = page.Normalised();
        var q = _db.Notifications.AsNoTracking().Where(n => n.UserId == userId);
        if (unreadOnly) q = q.Where(n => n.ReadAt == null);
        var result = await q.OrderByDescending(n => n.CreatedAt).ToPageAsync(p, size, ct);
        return new PagedResult<NotificationDto> { Items = result.Items.Select(ToDto).ToList(), Total = result.Total, Page = p, PageSize = size };
    }

    public Task<int> UnreadCountAsync(Guid userId, CancellationToken ct = default)
        => _db.Notifications.CountAsync(n => n.UserId == userId && n.ReadAt == null, ct);

    public async Task MarkReadAsync(Guid userId, Guid id, CancellationToken ct = default)
    {
        var updated = await _db.Notifications.Where(n => n.Id == id && n.UserId == userId)
            .ExecuteUpdateAsync(s => s.SetProperty(n => n.ReadAt, n => n.ReadAt ?? _time.GetUtcNow().UtcDateTime), ct);
        if (updated == 0) throw new NotFoundException("Notification not found");
    }

    public Task MarkAllReadAsync(Guid userId, CancellationToken ct = default)
        => _db.Notifications.Where(n => n.UserId == userId && n.ReadAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(n => n.ReadAt, _time.GetUtcNow().UtcDateTime), ct);

    public async Task DeleteAsync(Guid userId, Guid id, CancellationToken ct = default)
    {
        var deleted = await _db.Notifications.Where(n => n.Id == id && n.UserId == userId).ExecuteDeleteAsync(ct);
        if (deleted == 0) throw new NotFoundException("Notification not found");
    }

    public Task ClearAsync(Guid userId, CancellationToken ct = default)
        => _db.Notifications.Where(n => n.UserId == userId).ExecuteDeleteAsync(ct);

    public static NotificationDto ToDto(Notification n) => new()
    {
        Id = n.Id, Type = n.Type, Title = n.Title, Body = n.Body, Link = n.Link, Read = n.ReadAt.HasValue, CreatedAt = n.CreatedAt,
    };

    private static string? Trim(string? s, int max) => s is null ? null : s.Length <= max ? s : s[..max];
}

/// <summary>
/// Founding Members (SRS D13 / ENG-07) and referral conversion. Runs when an account becomes verified:
/// email verified, plus phone verified when Features:PhoneVerification is on.
/// <para>Eligible: every account whose email is on the waitlist, and every account among the first N
/// accounts to verify their email (N = AppSettings "FoundingMembers:Limit", default 1,000).
/// Numbers are sequential and handed out under an application lock, with a unique index as a backstop.</para>
/// </summary>
public sealed class AccountLifecycle : IAccountLifecycle
{
    private readonly ApplicationDbContext _db;
    private readonly INotificationService _notifications;
    private readonly IAchievementService _achievements;
    private readonly AccountFeatures _features;
    private readonly TimeProvider _time;
    private readonly ILogger<AccountLifecycle> _logger;

    public AccountLifecycle(ApplicationDbContext db, INotificationService notifications, IAchievementService achievements,
        IOptions<AccountFeatures> features, TimeProvider time, ILogger<AccountLifecycle> logger)
    {
        _db = db; _notifications = notifications; _achievements = achievements; _features = features.Value; _time = time; _logger = logger;
    }

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    public async Task ApplySignupRefAsync(User user, string? referralCode, string? source, CancellationToken ct = default)
    {
        var raw = string.IsNullOrWhiteSpace(referralCode) ? null : referralCode.Trim();
        var code = raw is null ? null : ReferralCodes.Normalise(raw);
        var isMember = code is not null && (await _db.Users.AnyAsync(u => u.ReferralCode == code && u.DeletedAt == null, ct)
                                            || await _db.WaitlistEntries.AnyAsync(w => w.OwnReferralCode == code, ct));

        // Someone referred to the waitlist keeps that referral when they create the account.
        var waitlist = await _db.WaitlistEntries.AsNoTracking().Where(w => w.Email == user.Email)
            .Select(w => new { w.ReferralCode, w.Source, w.OwnReferralCode }).FirstOrDefaultAsync(ct);
        if (isMember && code != waitlist?.OwnReferralCode) user.ReferredByCode = code;
        else if (waitlist?.Source == ReferralCodes.Referral) user.ReferredByCode = waitlist.ReferralCode;

        user.Source = raw is null && source is null && waitlist?.Source is not null
            ? waitlist.Source
            : ReferralCodes.DeriveSource(source, raw, isMember);
    }

    public async Task OnVerifiedAsync(Guid userId, CancellationToken ct = default)
    {
        var user = await _db.Users.FirstOrDefaultAsync(u => u.Id == userId, ct);
        if (user is null || user.DeletedAt is not null || !user.IsEmailVerified) return;
        if (_features.PhoneVerification && user.PhoneVerifiedAt is null) return;

        var newReferrals = new List<(Guid ReferrerId, Guid ReferredId)>();

        // 1. The user's own referral code: the one they had on the waitlist, else a new one.
        if (user.ReferralCode is null)
        {
            var fromWaitlist = await _db.WaitlistEntries.AsNoTracking().Where(w => w.Email == user.Email).Select(w => w.OwnReferralCode).FirstOrDefaultAsync(ct);
            var code = fromWaitlist is not null && !await _db.Users.AnyAsync(u => u.ReferralCode == fromWaitlist, ct) ? fromWaitlist : null;
            while (code is null)
            {
                var candidate = ReferralCodes.Generate();
                if (!await _db.Users.AnyAsync(u => u.ReferralCode == candidate, ct) && !await _db.WaitlistEntries.AnyAsync(w => w.OwnReferralCode == candidate, ct))
                    code = candidate;
            }
            user.ReferralCode = code;

            // People who used this code while its owner was still only on the waitlist.
            var earlier = await _db.Users.Where(u => u.ReferredByCode == code && u.Id != user.Id && u.EmailVerifiedAt != null && u.DeletedAt == null)
                .Where(u => !_db.Referrals.Any(r => r.ReferredUserId == u.Id)).Select(u => u.Id).ToListAsync(ct);
            foreach (var id in earlier)
            {
                _db.Referrals.Add(new Referral { ReferrerUserId = user.Id, ReferredUserId = id, Code = code, ConvertedAt = Now });
                newReferrals.Add((user.Id, id));
            }
        }

        // 2. Convert the referral this user came in on.
        if (user.ReferredByCode is not null && !await _db.Referrals.AnyAsync(r => r.ReferredUserId == user.Id, ct))
        {
            var referrerId = await _db.Users.Where(u => u.ReferralCode == user.ReferredByCode && u.Id != user.Id && u.DeletedAt == null)
                .Select(u => (Guid?)u.Id).FirstOrDefaultAsync(ct);
            if (referrerId is not null)
            {
                _db.Referrals.Add(new Referral { ReferrerUserId = referrerId.Value, ReferredUserId = user.Id, Code = user.ReferredByCode, ConvertedAt = Now });
                newReferrals.Add((referrerId.Value, user.Id));
            }
        }

        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex)
        {
            // A concurrent verification of the same account already did this work.
            _logger.LogWarning(ex, "Referral bookkeeping raced for user {UserId}", user.Id);
            foreach (var entry in _db.ChangeTracker.Entries<Referral>().Where(e => e.State == EntityState.Added).ToList()) entry.State = EntityState.Detached;
            newReferrals.Clear();
            await _db.Entry(user).ReloadAsync(ct);
        }

        // 3. Founding Member.
        if (!user.IsFoundingMember) await AssignFoundingAsync(user, ct);

        foreach (var (referrerId, _) in newReferrals)
        {
            await _notifications.NotifyAsync(referrerId, "Referral", "A friend you invited joined", "Your referral is confirmed. Rewards are coming later.", "/dashboard/referrals", ct: ct);
            await _achievements.EvaluateAsync(referrerId, ct);
        }
    }

    private async Task AssignFoundingAsync(User user, CancellationToken ct)
    {
        var onWaitlist = await _db.WaitlistEntries.AnyAsync(w => w.Email == user.Email, ct);
        var limit = await FoundingLimitAsync(_db, ct);
        var verifiedAt = user.EmailVerifiedAt!.Value;
        if (!onWaitlist)
        {
            // Position among accounts by email verification time (ties broken by id), deleted accounts included.
            var before = await _db.Users.CountAsync(u => u.EmailVerifiedAt != null && u.Id != user.Id
                && (u.EmailVerifiedAt < verifiedAt || (u.EmailVerifiedAt == verifiedAt && u.Id.CompareTo(user.Id) < 0)), ct);
            if (before >= limit) return;
        }

        var strategy = _db.Database.CreateExecutionStrategy();
        var number = await strategy.ExecuteAsync(async () =>
        {
            await using var tx = await _db.Database.BeginTransactionAsync(ct);
            // Serialises number assignment across requests and app instances.
            await _db.Database.ExecuteSqlRawAsync("EXEC sp_getapplock @Resource = 'kv-founding-members', @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 15000", ct);
            var already = await _db.Users.AsNoTracking().IgnoreAutoIncludes().Where(u => u.Id == user.Id).Select(u => u.FoundingNumber).FirstAsync(ct);
            if (already is not null) { await tx.CommitAsync(ct); return already.Value; }
            var next = (await _db.Users.MaxAsync(u => (int?)u.FoundingNumber, ct) ?? 0) + 1;
            var now = Now;
            await _db.Users.Where(u => u.Id == user.Id && u.FoundingNumber == null)
                .ExecuteUpdateAsync(s => s.SetProperty(u => u.IsFoundingMember, true).SetProperty(u => u.FoundingNumber, next).SetProperty(u => u.FoundingAssignedAt, now), ct);
            await tx.CommitAsync(ct);
            return next;
        });

        // Keep the tracked entity in step without marking it modified.
        var entry = _db.Entry(user);
        entry.Property(u => u.IsFoundingMember).CurrentValue = true;
        entry.Property(u => u.IsFoundingMember).OriginalValue = true;
        entry.Property(u => u.FoundingNumber).CurrentValue = number;
        entry.Property(u => u.FoundingNumber).OriginalValue = number;
        entry.Property(u => u.FoundingAssignedAt).CurrentValue ??= Now;
        entry.Property(u => u.FoundingAssignedAt).OriginalValue = entry.Property(u => u.FoundingAssignedAt).CurrentValue;
    }

    public static async Task<int> FoundingLimitAsync(ApplicationDbContext db, CancellationToken ct)
    {
        var value = await db.AppSettings.AsNoTracking().Where(s => s.Key == AppSetting.FoundingMembersLimit).Select(s => s.Value).FirstOrDefaultAsync(ct);
        return int.TryParse(value, out var limit) && limit >= 0 ? limit : AppSetting.FoundingMembersDefaultLimit;
    }
}

public sealed class ReferralService : IReferralService
{
    private readonly ApplicationDbContext _db;
    public ReferralService(ApplicationDbContext db) => _db = db;

    public async Task<ReferralSummaryDto> GetMineAsync(Guid userId, CancellationToken ct = default)
    {
        var user = await _db.Users.AsNoTracking().IgnoreAutoIncludes().FirstOrDefaultAsync(u => u.Id == userId && u.DeletedAt == null, ct)
                   ?? throw new UnauthorizedException(AuthService.SessionExpiredMessage);
        if (user.ReferralCode is null) return new ReferralSummaryDto();

        var signups = await _db.Users.CountAsync(u => u.ReferredByCode == user.ReferralCode && u.Id != userId, ct);
        var converted = await _db.Referrals.CountAsync(r => r.ReferrerUserId == userId && r.ConvertedAt != null, ct);
        var recent = await _db.Users.AsNoTracking().IgnoreAutoIncludes()
            .Where(u => u.ReferredByCode == user.ReferralCode && u.Id != userId)
            .OrderByDescending(u => u.CreatedAt).Take(20)
            .Select(u => new ReferralItemDto
            {
                Handle = u.DeletedAt == null ? u.Handle : null,
                JoinedAt = u.CreatedAt,
                Converted = _db.Referrals.Any(r => r.ReferredUserId == u.Id && r.ConvertedAt != null),
            }).ToArrayAsync(ct);
        return new ReferralSummaryDto { Code = user.ReferralCode, Signups = signups, Converted = converted, Recent = recent };
    }

    public async Task<PagedResult<RecruiterDto>> TopRecruitersAsync(PageQuery page, CancellationToken ct = default)
    {
        var (p, size) = page.Normalised();
        var grouped = _db.Referrals.Where(r => r.ConvertedAt != null)
            .GroupBy(r => r.ReferrerUserId)
            .Select(g => new { UserId = g.Key, Count = g.Count(), Latest = g.Max(r => r.ConvertedAt) })
            .Where(g => _db.Users.Any(u => u.Id == g.UserId && u.DeletedAt == null));
        var total = await grouped.CountAsync(ct);
        var rows = await grouped.OrderByDescending(g => g.Count).ThenBy(g => g.Latest).Skip((p - 1) * size).Take(size).ToListAsync(ct);
        var refs = await PlayerRefs.LoadAsync(_db, rows.Select(r => r.UserId), ct);
        return new PagedResult<RecruiterDto>
        {
            Items = rows.Select((r, i) => new RecruiterDto { Position = (p - 1) * size + i + 1, Player = refs.Get(r.UserId), Converted = r.Count }).ToList(),
            Total = total, Page = p, PageSize = size,
        };
    }
}

public sealed class AchievementService : IAchievementService
{
    private readonly ApplicationDbContext _db;
    private readonly INotificationService _notifications;
    private readonly TimeProvider _time;

    public AchievementService(ApplicationDbContext db, INotificationService notifications, TimeProvider time)
    {
        _db = db; _notifications = notifications; _time = time;
    }

    public async Task<AchievementDto[]> ForUserAsync(Guid userId, CancellationToken ct = default)
    {
        var defs = await _db.AchievementDefinitions.AsNoTracking().OrderBy(a => a.SortOrder).ToListAsync(ct);
        var done = await _db.UserAchievements.AsNoTracking().Where(a => a.UserId == userId).ToDictionaryAsync(a => a.AchievementKey, ct);
        var metrics = await MetricsAsync(userId, ct);
        return defs.Select(d =>
        {
            var progress = Math.Min(metrics[d.Metric], d.Target);
            done.TryGetValue(d.Key, out var completed);
            return new AchievementDto
            {
                Key = d.Key, Name = d.Name, Description = d.Description, Target = d.Target,
                Progress = completed is not null ? d.Target : progress,
                Completed = completed is not null, CompletedAt = completed?.CompletedAt,
                RewardDescription = d.RewardDescription, RewardStatus = completed?.RewardStatus ?? "Pending",
            };
        }).ToArray();
    }

    public async Task EvaluateAsync(Guid userId, CancellationToken ct = default)
    {
        var defs = await _db.AchievementDefinitions.AsNoTracking().ToListAsync(ct);
        var done = await _db.UserAchievements.Where(a => a.UserId == userId).Select(a => a.AchievementKey).ToListAsync(ct);
        var metrics = await MetricsAsync(userId, ct);
        var earned = defs.Where(d => !done.Contains(d.Key) && metrics[d.Metric] >= d.Target).ToList();
        if (earned.Count == 0) return;
        foreach (var d in earned) _db.UserAchievements.Add(new UserAchievement { UserId = userId, AchievementKey = d.Key, CompletedAt = _time.GetUtcNow().UtcDateTime });
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            // Another request recorded the same achievement first.
            foreach (var e in _db.ChangeTracker.Entries<UserAchievement>().Where(e => e.State == EntityState.Added).ToList()) e.State = EntityState.Detached;
            return;
        }
        foreach (var d in earned)
            await _notifications.NotifyAsync(userId, "Achievement", $"Achievement unlocked: {d.Name}", d.Description, "/dashboard", ct: ct);
    }

    public async Task RevokeUnearnedAsync(Guid userId, IReadOnlyCollection<string> keys, CancellationToken ct = default)
    {
        var defs = await _db.AchievementDefinitions.AsNoTracking().Where(d => keys.Contains(d.Key)).ToListAsync(ct);
        if (defs.Count == 0) return;
        var metrics = await MetricsAsync(userId, ct);
        var lost = defs.Where(d => metrics[d.Metric] < d.Target).Select(d => d.Key).ToList();
        if (lost.Count == 0) return;
        await _db.UserAchievements.Where(a => a.UserId == userId && lost.Contains(a.AchievementKey)).ExecuteDeleteAsync(ct);
    }

    private async Task<Dictionary<AchievementMetric, int>> MetricsAsync(Guid userId, CancellationToken ct)
    {
        var matches = await CompeteQueries.LiveMatches(_db).Where(m => m.PlayerAId == userId || m.PlayerBId == userId)
            .Select(m => new { m.WinnerId, m.PlayedAt }).ToListAsync(ct);
        var played = matches.Count;
        var won = matches.Count(m => m.WinnerId == userId);
        var streak = Streaks.Compute(matches.Select(m => Streaks.LagosDay(m.PlayedAt)), Streaks.LagosDay(_time.GetUtcNow().UtcDateTime));
        return new Dictionary<AchievementMetric, int>
        {
            [AchievementMetric.MatchesPlayed] = played,
            [AchievementMetric.MatchesWon] = won,
            [AchievementMetric.StreakDays] = streak.Longest,
            [AchievementMetric.TournamentsJoined] = await _db.TournamentRegistrations.CountAsync(r => r.UserId == userId, ct),
            [AchievementMetric.Referrals] = await _db.Referrals.CountAsync(r => r.ReferrerUserId == userId && r.ConvertedAt != null, ct),
            [AchievementMetric.TournamentPodiums] = await _db.TournamentPlacements.CountAsync(p => p.UserId == userId, ct),
            [AchievementMetric.TournamentWins] = await _db.TournamentPlacements.CountAsync(p => p.UserId == userId && p.Place == 1, ct),
            [AchievementMetric.FoundersCupWins] = await _db.TournamentPlacements.Where(p => p.UserId == userId && p.Place == 1)
                .Join(_db.Tournaments, p => p.TournamentId, t => t.Id, (p, t) => t.Title).CountAsync(title => title.Contains(TournamentPlacement.FoundersCupTitle), ct),
        };
    }
}

/// <summary>Shared Compete queries: rating history excluding reversed matches and the reversals themselves.</summary>
public static class CompeteQueries
{
    /// <summary>Results that stand: not reversals, and not reversed.</summary>
    public static IQueryable<Match> LiveMatches(ApplicationDbContext db)
        => db.Matches.Where(m => m.ReversesMatchId == null && !db.Matches.Any(r => r.ReversesMatchId == m.Id));

    public static IQueryable<EloHistory> LiveHistory(ApplicationDbContext db)
        => db.EloHistory.Where(h => !db.Matches.Any(m => m.Id == h.MatchId && m.ReversesMatchId != null)
                                    && !db.Matches.Any(m => m.ReversesMatchId == h.MatchId));
}
