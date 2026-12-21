using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using KultVibe.Application.Common;
using KultVibe.Application.Compete;
using KultVibe.Application.Identity;
using KultVibe.Application.Profiles;
using KultVibe.Domain.Compete;
using KultVibe.Domain.Exceptions;
using KultVibe.Domain.Enums;
using KultVibe.Domain.Profiles;
using KultVibe.Infrastructure.Compete;
using KultVibe.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace KultVibe.Infrastructure.Profiles;

public sealed class ProfileService : IProfileService
{
    private readonly ApplicationDbContext _db;
    private readonly IRankService _ranks;
    private readonly IAchievementService _achievements;
    private readonly IMatchService _matches;
    private readonly ITeamService _teams;

    public ProfileService(ApplicationDbContext db, IRankService ranks, IAchievementService achievements, IMatchService matches, ITeamService teams)
    {
        _db = db; _ranks = ranks; _achievements = achievements; _matches = matches; _teams = teams;
    }

    public async Task<PublicProfileDto> GetPublicAsync(string handle, CancellationToken ct = default)
    {
        var normalized = (handle ?? string.Empty).Trim().TrimStart('@').ToLowerInvariant();
        var user = await _db.Users.AsNoTracking().IgnoreAutoIncludes().FirstOrDefaultAsync(u => u.HandleNormalized == normalized && u.DeletedAt == null, ct)
                   ?? throw new NotFoundException("Player not found");
        var ranks = await _ranks.ForUserAsync(user.Id, ct);
        return new PublicProfileDto
        {
            Handle = user.Handle!, UserType = user.UserType.ToString(), AvatarUrl = user.AvatarUrl, Bio = user.Bio, Region = user.Region, City = user.City,
            MainGame = user.MainGame, Games = user.Games?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? Array.Empty<string>(),
            IsFoundingMember = user.IsFoundingMember, FoundingNumber = user.FoundingNumber, JoinedAt = user.CreatedAt,
            Overall = ranks.Overall, Ratings = ranks.Ratings, Streak = ranks.Streak,
            Achievements = (await _achievements.ForUserAsync(user.Id, ct)).Where(a => a.Completed).ToArray(),
            RecentMatches = await _matches.ForUserAsync(user.Id, 10, ct),
            Teams = await _teams.ForUserAsync(user.Id, ct),
            Placements = await KultVibe.Infrastructure.Compete.TournamentService.PlacementsForAsync(_db, user.Id, ct),
        };
    }
}

public sealed class SearchService : ISearchService
{
    private readonly ApplicationDbContext _db;
    private readonly TimeProvider _time;

    public SearchService(ApplicationDbContext db, TimeProvider time)
    {
        _db = db; _time = time;
    }

    public async Task<SearchResultDto> SearchAsync(string query, string? type, PageQuery page, CancellationToken ct = default)
    {
        var q = (query ?? string.Empty).Trim().TrimStart('@');
        if (q.Length < 2 || q.Length > 50) throw new ValidationException("Search for 2 to 50 characters");
        var kind = (type ?? "all").Trim().ToLowerInvariant();
        if (kind is not ("all" or "players" or "creators" or "tournaments")) throw new ValidationException("Type must be all, players, creators or tournaments");
        var (p, size) = page.Normalised(kind == "all" ? 10 : 50);
        // LIKE wildcards in the query are matched literally.
        var pattern = "%" + q.Replace("[", "[[]").Replace("%", "[%]").Replace("_", "[_]").ToLowerInvariant() + "%";
        var thresholds = await RankService.ThresholdsAsync(_db, ct);

        async Task<PlayerSearchItem[]> PeopleAsync(UserType userType)
        {
            var rows = await _db.Users.AsNoTracking().IgnoreAutoIncludes()
                .Where(u => u.DeletedAt == null && u.HandleNormalized != null && u.UserType == userType && EF.Functions.Like(u.HandleNormalized, pattern))
                .OrderBy(u => u.HandleNormalized!.Length).ThenBy(u => u.HandleNormalized)
                .Skip((p - 1) * size).Take(size)
                .Select(u => new { u.Id, u.Handle, u.AvatarUrl, u.City, u.MainGame, u.IsFoundingMember, u.FoundingNumber, Best = _db.PlayerRatings.Where(r => r.UserId == u.Id).Max(r => (int?)r.Elo) })
                .ToListAsync(ct);
            return rows.Select(r => new PlayerSearchItem
            {
                Handle = r.Handle!, AvatarUrl = r.AvatarUrl, City = r.City, MainGame = r.MainGame, IsFoundingMember = r.IsFoundingMember, FoundingNumber = r.FoundingNumber,
                Tier = RankTiers.For(r.Best ?? Elo.StartingRating, thresholds).Tier,
            }).ToArray();
        }

        var now = _time.GetUtcNow().UtcDateTime;
        return new SearchResultDto
        {
            Players = kind is "all" or "players" ? await PeopleAsync(UserType.Gamer) : Array.Empty<PlayerSearchItem>(),
            Creators = kind is "all" or "creators" ? await PeopleAsync(UserType.Creator) : Array.Empty<PlayerSearchItem>(),
            Tournaments = kind is "all" or "tournaments"
                ? (await _db.Tournaments.AsNoTracking().Where(t => t.Status != TournamentStatus.Cancelled && (EF.Functions.Like(t.Title, pattern) || EF.Functions.Like(t.Game, pattern)))
                    .OrderBy(t => t.Status).ThenBy(t => t.StartsAt).Skip((p - 1) * size).Take(size).ToListAsync(ct))
                    .Select(t => TournamentService.ToListItem(t, now)).ToArray()
                : Array.Empty<TournamentListItemDto>(),
            Page = p,
            PageSize = size,
        };
    }
}

public sealed class TeamService : ITeamService
{
    private readonly ApplicationDbContext _db;
    private readonly INotificationService _notifications;
    private readonly TimeProvider _time;

    public TeamService(ApplicationDbContext db, INotificationService notifications, TimeProvider time)
    {
        _db = db; _notifications = notifications; _time = time;
    }

    private DateTime Now => _time.GetUtcNow().UtcDateTime;
    public const int MaxMembers = 10;

    public async Task<TeamDto> CreateAsync(Guid userId, CreateTeamRequest request, CancellationToken ct = default)
    {
        var name = request.Name?.Trim() ?? string.Empty;
        var errors = new List<string>();
        if (name.Length is < 3 or > 40) errors.Add("Team name must be 3 to 40 characters");
        if (request.Tag is { } tag && (tag.Trim().Length is < 2 or > 6 || !tag.Trim().All(char.IsLetterOrDigit))) errors.Add("Tag must be 2 to 6 letters or numbers");
        if (request.Game?.Trim().Length > 40) errors.Add("Game must be 40 characters or fewer");
        if (errors.Count > 0) throw new ValidationException(errors);
        await RequireHandleAsync(userId, ct);
        if (await _db.Teams.AnyAsync(t => t.NameNormalized == name.ToLowerInvariant(), ct)) throw new ConflictException("That team name is taken");

        var team = new Team { Name = name, NameNormalized = name.ToLowerInvariant(), Tag = request.Tag?.Trim().ToUpperInvariant(), Game = string.IsNullOrWhiteSpace(request.Game) ? null : request.Game.Trim(), OwnerUserId = userId };
        team.Members.Add(new TeamMember { UserId = userId, Role = TeamRole.Captain, JoinedAt = Now });
        _db.Teams.Add(team);
        try { await _db.SaveChangesAsync(ct); }
        catch (DbUpdateException) { throw new ConflictException("That team name is taken"); }
        return await GetAsync(team.Id, userId, ct);
    }

    public async Task<TeamDto> GetAsync(Guid teamId, Guid? callerId, CancellationToken ct = default)
    {
        var team = await _db.Teams.AsNoTracking().Include(t => t.Members).FirstOrDefaultAsync(t => t.Id == teamId, ct) ?? throw new NotFoundException("Team not found");
        // The roster is public; who has been invited is only for the team's own members.
        var member = callerId is Guid me && team.Members.Any(m => m.UserId == me);
        var invites = member
            ? await _db.TeamInvites.AsNoTracking().Where(i => i.TeamId == teamId && i.Status == InviteStatus.Pending).ToListAsync(ct)
            : new List<TeamInvite>();
        var refs = await PlayerRefs.LoadAsync(_db, team.Members.Select(m => m.UserId).Concat(invites.SelectMany(i => new[] { i.InvitedUserId, i.InvitedByUserId })).Append(team.OwnerUserId), ct);
        return new TeamDto
        {
            Id = team.Id, Name = team.Name, Tag = team.Tag, Game = team.Game, OwnerHandle = refs.Get(team.OwnerUserId).Handle, CreatedAt = team.CreatedAt,
            Members = team.Members.OrderBy(m => m.Role).ThenBy(m => m.JoinedAt).Select(m => new TeamMemberDto { Player = refs.Get(m.UserId), Role = m.Role.ToString(), JoinedAt = m.JoinedAt }).ToArray(),
            PendingInvites = invites.Select(i => ToInviteDto(i, team.Name, refs)).ToArray(),
        };
    }

    public async Task<TeamSummaryDto[]> ForUserAsync(Guid userId, CancellationToken ct = default)
        => await _db.TeamMembers.AsNoTracking().Where(m => m.UserId == userId)
            .Join(_db.Teams.AsNoTracking(), m => m.TeamId, t => t.Id, (m, t) => t)
            .Select(t => new TeamSummaryDto { Id = t.Id, Name = t.Name, Tag = t.Tag, Game = t.Game, MemberCount = _db.TeamMembers.Count(x => x.TeamId == t.Id) })
            .ToArrayAsync(ct);

    public async Task<TeamInviteDto> InviteAsync(Guid userId, Guid teamId, InviteToTeamRequest request, CancellationToken ct = default)
    {
        var team = await _db.Teams.AsNoTracking().Include(t => t.Members).FirstOrDefaultAsync(t => t.Id == teamId, ct) ?? throw new NotFoundException("Team not found");
        // Outsiders get the same 404 as a missing team; members who are not captain get 403.
        if (!team.Members.Any(m => m.UserId == userId)) throw new NotFoundException("Team not found");
        if (!team.Members.Any(m => m.UserId == userId && m.Role == TeamRole.Captain)) throw new ForbiddenException("Only the captain can invite players");
        var handle = (request.Handle ?? string.Empty).Trim().TrimStart('@').ToLowerInvariant();
        var invitee = await _db.Users.AsNoTracking().IgnoreAutoIncludes().FirstOrDefaultAsync(u => u.HandleNormalized == handle && u.DeletedAt == null, ct)
                      ?? throw new NotFoundException("No player with that handle");
        if (team.Members.Any(m => m.UserId == invitee.Id)) throw new ConflictException("Already on the team");
        if (team.Members.Count >= MaxMembers) throw new BusinessRuleException($"Teams can have up to {MaxMembers} players");
        if (await _db.TeamInvites.AnyAsync(i => i.TeamId == teamId && i.InvitedUserId == invitee.Id && i.Status == InviteStatus.Pending, ct))
            throw new ConflictException("Already invited");

        var invite = new TeamInvite { TeamId = teamId, InvitedUserId = invitee.Id, InvitedByUserId = userId };
        _db.TeamInvites.Add(invite);
        try { await _db.SaveChangesAsync(ct); }
        catch (DbUpdateException) { throw new ConflictException("Already invited"); }
        await _notifications.NotifyAsync(invitee.Id, "TeamInvite", $"Team invite: {team.Name}", "You've been invited to join a team.", "/dashboard/teams", ct: ct);
        var refs = await PlayerRefs.LoadAsync(_db, new[] { invite.InvitedUserId, invite.InvitedByUserId }, ct);
        return ToInviteDto(invite, team.Name, refs);
    }

    public async Task<TeamInviteDto[]> MyInvitesAsync(Guid userId, CancellationToken ct = default)
    {
        var invites = await _db.TeamInvites.AsNoTracking().Where(i => i.InvitedUserId == userId && i.Status == InviteStatus.Pending)
            .Join(_db.Teams.AsNoTracking(), i => i.TeamId, t => t.Id, (i, t) => new { I = i, t.Name }).OrderByDescending(x => x.I.CreatedAt).ToListAsync(ct);
        var refs = await PlayerRefs.LoadAsync(_db, invites.SelectMany(x => new[] { x.I.InvitedUserId, x.I.InvitedByUserId }), ct);
        return invites.Select(x => ToInviteDto(x.I, x.Name, refs)).ToArray();
    }

    public async Task<TeamDto> RespondAsync(Guid userId, Guid inviteId, bool accept, CancellationToken ct = default)
    {
        var invite = await _db.TeamInvites.FirstOrDefaultAsync(i => i.Id == inviteId && i.InvitedUserId == userId, ct) ?? throw new NotFoundException("Invite not found");
        if (invite.Status != InviteStatus.Pending) throw new ConflictException("This invite was already answered");
        invite.Status = accept ? InviteStatus.Accepted : InviteStatus.Declined;
        invite.RespondedAt = Now;
        if (accept)
        {
            var count = await _db.TeamMembers.CountAsync(m => m.TeamId == invite.TeamId, ct);
            if (count >= MaxMembers) throw new BusinessRuleException($"Teams can have up to {MaxMembers} players");
            if (!await _db.TeamMembers.AnyAsync(m => m.TeamId == invite.TeamId && m.UserId == userId, ct))
                _db.TeamMembers.Add(new TeamMember { TeamId = invite.TeamId, UserId = userId, Role = TeamRole.Member, JoinedAt = Now });
        }
        await _db.SaveChangesAsync(ct);
        var team = await _db.Teams.AsNoTracking().FirstAsync(t => t.Id == invite.TeamId, ct);
        await _notifications.NotifyAsync(invite.InvitedByUserId, "TeamInviteAnswered", accept ? $"New teammate on {team.Name}" : $"Invite declined for {team.Name}", null, "/dashboard/teams", ct: ct);
        return await GetAsync(invite.TeamId, userId, ct);
    }

    public async Task LeaveAsync(Guid userId, Guid teamId, CancellationToken ct = default)
    {
        var team = await _db.Teams.Include(t => t.Members).FirstOrDefaultAsync(t => t.Id == teamId, ct) ?? throw new NotFoundException("Team not found");
        var me = team.Members.FirstOrDefault(m => m.UserId == userId) ?? throw new NotFoundException("You are not on this team");
        team.Members.Remove(me);
        if (me.Role == TeamRole.Captain)
        {
            var next = team.Members.OrderBy(m => m.JoinedAt).FirstOrDefault();
            if (next is null)
            {
                await _db.TeamInvites.Where(i => i.TeamId == teamId).ExecuteDeleteAsync(ct);
                _db.Teams.Remove(team);
            }
            else
            {
                next.Role = TeamRole.Captain;
                team.OwnerUserId = next.UserId;
            }
        }
        await _db.SaveChangesAsync(ct);
    }

    private async Task RequireHandleAsync(Guid userId, CancellationToken ct)
    {
        var handle = await _db.Users.Where(u => u.Id == userId && u.DeletedAt == null).Select(u => u.Handle).FirstOrDefaultAsync(ct);
        if (string.IsNullOrWhiteSpace(handle)) throw new BusinessRuleException("Pick a handle first");
    }

    private static TeamInviteDto ToInviteDto(TeamInvite i, string teamName, Dictionary<Guid, PlayerRefDto> refs) => new()
    {
        Id = i.Id, TeamId = i.TeamId, TeamName = teamName, InvitedHandle = refs.Get(i.InvitedUserId).Handle, InvitedByHandle = refs.Get(i.InvitedByUserId).Handle,
        Status = i.Status.ToString(), CreatedAt = i.CreatedAt,
    };
}

public sealed class AccountDataService : IAccountDataService
{
    private readonly ApplicationDbContext _db;
    private readonly IAvatarService _avatars;
    private readonly TimeProvider _time;
    private readonly ILogger<AccountDataService> _logger;

    private readonly IFieldProtector _fields;

    public AccountDataService(ApplicationDbContext db, IAvatarService avatars, TimeProvider time, ILogger<AccountDataService> logger, IFieldProtector fields)
    {
        _db = db; _avatars = avatars; _time = time; _logger = logger; _fields = fields;
    }

    public async Task<object> ExportAsync(Guid userId, CancellationToken ct = default)
    {
        var u = await _db.Users.AsNoTracking().FirstOrDefaultAsync(x => x.Id == userId && x.DeletedAt == null, ct) ?? throw new UnauthorizedException(AuthService.SessionExpiredMessage);
        return new
        {
            exportedAt = _time.GetUtcNow().UtcDateTime,
            account = new
            {
                u.Id, u.Email, u.Handle, UserType = u.UserType.ToString(), u.CompanyName, u.Interests, u.Games, u.City, u.Region, u.Bio, u.AvatarUrl, u.MainGame,
                Phone = _fields.PhoneOf(u), u.PhoneVerifiedAt, u.EmailVerifiedAt, u.OnboardedAt, u.LastLoginAt, u.CreatedAt, u.IsFoundingMember, u.FoundingNumber,
                u.ReferralCode, u.ReferredByCode, u.Source, Roles = u.Roles.Select(r => r.Role.ToString()),
            },
            signIns = await _db.ExternalLogins.AsNoTracking().Where(e => e.UserId == userId).Select(e => new { Provider = e.Provider.ToString(), e.Email, e.CreatedAt }).ToListAsync(ct),
            ratings = await _db.PlayerRatings.AsNoTracking().Where(r => r.UserId == userId).Select(r => new { r.Game, r.Elo, r.Wins, r.Losses, r.UpdatedAt }).ToListAsync(ct),
            eloHistory = await _db.EloHistory.AsNoTracking().Where(h => h.UserId == userId).OrderBy(h => h.Id).Select(h => new { h.Game, h.MatchId, h.Before, h.After, h.Delta, h.CreatedAt }).ToListAsync(ct),
            matches = await _db.Matches.AsNoTracking().Where(m => m.PlayerAId == userId || m.PlayerBId == userId)
                .Select(m => new { m.Id, m.Game, m.TournamentId, m.PlayerAId, m.PlayerBId, m.WinnerId, m.ScoreA, m.ScoreB, m.EvidenceUrl, m.ReversesMatchId, m.PlayedAt }).ToListAsync(ct),
            tournaments = await _db.TournamentRegistrations.AsNoTracking().Where(r => r.UserId == userId).Select(r => new { r.TournamentId, r.CreatedAt }).ToListAsync(ct),
            teams = await _db.TeamMembers.AsNoTracking().Where(m => m.UserId == userId).Select(m => new { m.TeamId, Role = m.Role.ToString(), m.JoinedAt }).ToListAsync(ct),
            achievements = await _db.UserAchievements.AsNoTracking().Where(a => a.UserId == userId).Select(a => new { a.AchievementKey, a.CompletedAt, a.RewardStatus }).ToListAsync(ct),
            notifications = await _db.Notifications.AsNoTracking().Where(n => n.UserId == userId).OrderByDescending(n => n.CreatedAt).Select(n => new { n.Type, n.Title, n.Body, n.CreatedAt, n.ReadAt }).ToListAsync(ct),
            referrals = await _db.Referrals.AsNoTracking().Where(r => r.ReferrerUserId == userId || r.ReferredUserId == userId).Select(r => new { r.ReferrerUserId, r.ReferredUserId, r.Code, r.CreatedAt, r.ConvertedAt, r.RewardStatus }).ToListAsync(ct),
        };
    }

    public async Task DeleteAsync(Guid userId, CancellationToken ct = default)
    {
        var user = await _db.Users.FirstOrDefaultAsync(x => x.Id == userId && x.DeletedAt == null, ct) ?? throw new UnauthorizedException(AuthService.SessionExpiredMessage);
        if (user.AvatarPublicId is not null)
        {
            try { await _avatars.RemoveAsync(userId, ct); }
            catch (Exception ex) { _logger.LogWarning(ex, "Avatar removal failed during account deletion"); }
        }
        var now = _time.GetUtcNow().UtcDateTime;
        // Personal fields are wiped; the row and its id stay so matches, ratings history and audit entries still resolve.
        user.DeletedAt = now;
        user.Email = $"deleted-{user.Id:N}@deleted.invalid";
        user.Handle = null; user.HandleNormalized = null; user.PasswordHash = null; user.CompanyName = null;
        user.Bio = null; user.AvatarUrl = null; user.AvatarPublicId = null; user.City = null; user.Region = null; user.MainGame = null;
        user.Games = null; user.Interests = null; user.Phone = null; user.PhoneVerifiedAt = null;
        user.PhoneEncrypted = null; user.PhoneHash = null;
        user.TokensValidAfter = now;
        await _db.RefreshTokens.Where(t => t.UserId == userId && t.RevokedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.RevokedAt, now).SetProperty(t => t.RevokedReason, "account-deleted"), ct);
        await _db.ExternalLogins.Where(e => e.UserId == userId).ExecuteDeleteAsync(ct);
        await _db.OtpCodes.Where(o => o.UserId == userId).ExecuteDeleteAsync(ct);
        await _db.Notifications.Where(n => n.UserId == userId).ExecuteDeleteAsync(ct);
        await _db.TeamInvites.Where(i => i.InvitedUserId == userId && i.Status == InviteStatus.Pending)
            .ExecuteUpdateAsync(s => s.SetProperty(i => i.Status, InviteStatus.Cancelled), ct);
        await _db.SaveChangesAsync(ct);
    }
}

/// <summary>Cloudinary settings. Bound from "Cloudinary". Avatar uploads are off until all three are set.</summary>
public sealed class CloudinaryOptions
{
    public const string SectionName = "Cloudinary";
    public string CloudName { get; set; } = string.Empty;
    public string ApiKey { get; set; } = string.Empty;
    public string ApiSecret { get; set; } = string.Empty;
    public long MaxAvatarBytes { get; set; } = 2 * 1024 * 1024;
    public long MaxSponsorLogoBytes { get; set; } = 1024 * 1024;
    /// <summary>Match evidence screenshots (Prompt 6).</summary>
    public long MaxEvidenceBytes { get; set; } = 8 * 1024 * 1024;
    /// <summary>Organisation logos (Prompt 6).</summary>
    public long MaxOrgLogoBytes { get; set; } = 1024 * 1024;
}

/// <summary>
/// Signed direct uploads: the browser uploads to Cloudinary with a short-lived signature that pins
/// the folder, public id and allowed formats. On confirm we ask Cloudinary for the stored file and
/// reject (and delete) anything over the size limit or not an allowed image type.
/// </summary>
public sealed class CloudinaryAvatarService : IAvatarService
{
    public static readonly string[] AllowedFormats = { "jpg", "jpeg", "png", "webp" };
    private readonly HttpClient _http;
    private readonly CloudinaryOptions _options;
    private readonly ApplicationDbContext _db;
    private readonly TimeProvider _time;

    public CloudinaryAvatarService(HttpClient http, IOptions<CloudinaryOptions> options, ApplicationDbContext db, TimeProvider time)
    {
        _http = http; _options = options.Value; _db = db; _time = time;
        _http.BaseAddress ??= new Uri("https://api.cloudinary.com/v1_1/");
    }

    public bool IsConfigured => !string.IsNullOrWhiteSpace(_options.CloudName) && !string.IsNullOrWhiteSpace(_options.ApiKey) && !string.IsNullOrWhiteSpace(_options.ApiSecret);

    private static string Folder(Guid userId) => $"kultvibe/avatars/{userId:N}";

    public Task<AvatarUploadSignatureDto> CreateSignatureAsync(Guid userId, CancellationToken ct = default)
    {
        EnsureConfigured();
        return Task.FromResult(CloudinaryApi.CreateSignature(_options, _time, Folder(userId), _options.MaxAvatarBytes));
    }

    public async Task<string> ConfirmAsync(Guid userId, ConfirmAvatarRequest request, CancellationToken ct = default)
    {
        EnsureConfigured();
        var fullId = (request.PublicId ?? string.Empty).Trim();
        if (!fullId.StartsWith(Folder(userId) + "/", StringComparison.Ordinal) || fullId.Length > 200 || fullId.Contains(".."))
            throw new ValidationException("That upload does not belong to your account");

        var resource = await GetResourceAsync(fullId, ct) ?? throw new ValidationException("Upload not found. Try again.");
        if (!AllowedFormats.Contains(resource.Format?.ToLowerInvariant()) || resource.Bytes > _options.MaxAvatarBytes || resource.Bytes <= 0
            || !await CloudinaryApi.HasImageSignatureAsync(_http, resource, ct))
        {
            await DestroyAsync(fullId, ct);
            throw new ValidationException($"Avatar must be a JPG, PNG or WebP image up to {_options.MaxAvatarBytes / (1024 * 1024)} MB");
        }

        var user = await _db.Users.FirstOrDefaultAsync(u => u.Id == userId && u.DeletedAt == null, ct) ?? throw new UnauthorizedException(AuthService.SessionExpiredMessage);
        var previous = user.AvatarPublicId;
        user.AvatarPublicId = fullId;
        user.AvatarUrl = $"https://res.cloudinary.com/{_options.CloudName}/image/upload/c_fill,g_face,w_256,h_256,f_auto,q_auto/v{resource.Version}/{fullId}";
        await _db.SaveChangesAsync(ct);
        if (previous is not null && previous != fullId) await DestroyAsync(previous, ct);
        return user.AvatarUrl;
    }

    public async Task RemoveAsync(Guid userId, CancellationToken ct = default)
    {
        var user = await _db.Users.FirstOrDefaultAsync(u => u.Id == userId, ct) ?? throw new UnauthorizedException(AuthService.SessionExpiredMessage);
        var previous = user.AvatarPublicId;
        user.AvatarPublicId = null;
        user.AvatarUrl = null;
        await _db.SaveChangesAsync(ct);
        if (previous is not null && IsConfigured) await DestroyAsync(previous, ct);
    }

    private void EnsureConfigured()
    {
        if (!IsConfigured) throw new BusinessRuleException("Avatar uploads are not set up yet");
    }

    private Task<CloudinaryApi.Resource?> GetResourceAsync(string publicId, CancellationToken ct) => CloudinaryApi.GetResourceAsync(_http, _options, publicId, ct);
    private Task DestroyAsync(string publicId, CancellationToken ct) => CloudinaryApi.DestroyAsync(_http, _options, _time, publicId, ct);
}

/// <summary>Signing and the two admin calls (resource lookup, destroy) shared by every signed upload.</summary>
public static class CloudinaryApi
{
    public static readonly string[] ImageFormats = { "jpg", "jpeg", "png", "webp" };

    public static string Sign(CloudinaryOptions options, SortedDictionary<string, string> parameters)
    {
        var toSign = string.Join("&", parameters.Select(p => $"{p.Key}={p.Value}")) + options.ApiSecret;
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(toSign))).ToLowerInvariant();
    }

    /// <summary>
    /// Incoming transformation: Cloudinary re-encodes the upload before storing it, which drops EXIF and
    /// other metadata (camera, GPS location) from the stored original, and caps its size.
    /// </summary>
    public const string UploadTransformation = "c_limit,w_1024,h_1024";

    /// <summary>A signature that pins folder, public id, formats and the metadata-stripping transformation.</summary>
    public static AvatarUploadSignatureDto CreateSignature(CloudinaryOptions options, TimeProvider time, string folder, long maxBytes)
    {
        var timestamp = time.GetUtcNow().ToUnixTimeSeconds();
        var publicId = Guid.NewGuid().ToString("N");
        var formats = string.Join(",", ImageFormats);
        var signature = Sign(options, new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["allowed_formats"] = formats, ["folder"] = folder, ["public_id"] = publicId, ["timestamp"] = timestamp.ToString(),
            ["transformation"] = UploadTransformation,
        });
        return new AvatarUploadSignatureDto
        {
            UploadUrl = $"https://api.cloudinary.com/v1_1/{options.CloudName}/image/upload", ApiKey = options.ApiKey, Timestamp = timestamp,
            Signature = signature, Folder = folder, PublicId = publicId, AllowedFormats = formats, MaxBytes = maxBytes,
            Transformation = UploadTransformation,
        };
    }

    public sealed class Resource
    {
        [JsonPropertyName("bytes")] public long Bytes { get; set; }
        [JsonPropertyName("format")] public string? Format { get; set; }
        [JsonPropertyName("version")] public long Version { get; set; }
        [JsonPropertyName("secure_url")] public string? SecureUrl { get; set; }
    }

    /// <summary>
    /// Reads the first bytes of the stored file and checks the magic number matches the format Cloudinary
    /// reports (JPEG, PNG or WebP). A file that only claims to be an image fails.
    /// </summary>
    public static async Task<bool> HasImageSignatureAsync(HttpClient http, Resource resource, CancellationToken ct)
    {
        if (!Uri.TryCreate(resource.SecureUrl, UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps
            || !url.Host.Equals("res.cloudinary.com", StringComparison.OrdinalIgnoreCase)) return false;
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, KultVibe.Application.Common.ImageSignature.BytesNeeded - 1);
            using var res = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!res.IsSuccessStatusCode) return false;
            await using var stream = await res.Content.ReadAsStreamAsync(ct);
            var head = new byte[KultVibe.Application.Common.ImageSignature.BytesNeeded];
            var read = 0;
            while (read < head.Length && await stream.ReadAsync(head.AsMemory(read), ct) is var n and > 0) read += n;
            var detected = KultVibe.Application.Common.ImageSignature.Detect(head.AsSpan(0, read));
            var claimed = resource.Format?.ToLowerInvariant() == "jpeg" ? "jpg" : resource.Format?.ToLowerInvariant();
            return detected is not null && detected == claimed;
        }
        catch (HttpRequestException) { return false; }
    }

    public static async Task<Resource?> GetResourceAsync(HttpClient http, CloudinaryOptions options, string publicId, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, $"{options.CloudName}/resources/image/upload/{Uri.EscapeDataString(publicId).Replace("%2F", "/")}");
        req.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{options.ApiKey}:{options.ApiSecret}")));
        using var res = await http.SendAsync(req, ct);
        if (res.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
        res.EnsureSuccessStatusCode();
        return await res.Content.ReadFromJsonAsync<Resource>(cancellationToken: ct);
    }

    public static async Task DestroyAsync(HttpClient http, CloudinaryOptions options, TimeProvider time, string publicId, CancellationToken ct)
    {
        var timestamp = time.GetUtcNow().ToUnixTimeSeconds().ToString();
        var signature = Sign(options, new SortedDictionary<string, string>(StringComparer.Ordinal) { ["public_id"] = publicId, ["timestamp"] = timestamp });
        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["public_id"] = publicId, ["timestamp"] = timestamp, ["api_key"] = options.ApiKey, ["signature"] = signature,
        });
        using var res = await http.PostAsync($"{options.CloudName}/image/destroy", content, ct);
    }
}
