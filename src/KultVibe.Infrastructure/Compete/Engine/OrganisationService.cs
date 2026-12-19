using System.Net.Mail;
using System.Text.RegularExpressions;
using KultVibe.Application.Common;
using KultVibe.Application.Compete;
using KultVibe.Application.Profiles;
using KultVibe.Domain.Compete;
using KultVibe.Domain.Exceptions;
using KultVibe.Domain.Profiles;
using KultVibe.Infrastructure.Common;
using KultVibe.Infrastructure.Persistence;
using KultVibe.Infrastructure.Profiles;
using KultVibe.Shared.Wrappers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace KultVibe.Infrastructure.Compete.Engine;

/// <summary>B and G1-G8: organisations apply, are approved by an admin, and run only their own tournaments.</summary>
public sealed partial class OrganisationService : IOrganisationService
{
    public static readonly string[] ReservedSlugs =
    {
        Organisation.PlatformSlug, "admin", "api", "apply", "new", "org", "orgs", "settings", "support", "help", "www", "referee", "compete", "dashboard",
    };

    private readonly ApplicationDbContext _db;
    private readonly IAuditTrail _audit;
    private readonly TimeProvider _time;
    private readonly CompeteAccess _access;
    private readonly ITournamentService _tournaments;
    private readonly IFormatFlags _formats;
    private readonly INotificationService _notifications;
    private readonly HttpClient _http;
    private readonly CloudinaryOptions _cloudinary;

    public OrganisationService(ApplicationDbContext db, IAuditTrail audit, TimeProvider time, CompeteAccess access, ITournamentService tournaments, IFormatFlags formats,
        INotificationService notifications, HttpClient http, IOptions<CloudinaryOptions> cloudinary)
    {
        _db = db; _audit = audit; _time = time; _access = access; _tournaments = tournaments; _formats = formats; _notifications = notifications;
        _http = http; _cloudinary = cloudinary.Value;
        _http.BaseAddress ??= new Uri("https://api.cloudinary.com/v1_1/");
    }

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    [GeneratedRegex("^[a-z0-9](?:[a-z0-9-]{1,28})[a-z0-9]$")]
    private static partial Regex SlugPattern();

    [GeneratedRegex("^[A-Za-z0-9_.]{1,30}$")]
    private static partial Regex SocialHandlePattern();

    // ---------------- Access ----------------

    private sealed record OrgAccess(Organisation Org, OrgMemberRole? Role, bool IsAdmin)
    {
        public bool CanManage => IsAdmin || Role is OrgMemberRole.Owner or OrgMemberRole.TournamentAdmin;
        public bool IsOwner => IsAdmin || Role == OrgMemberRole.Owner;
        public string? RoleName => Role?.ToString() ?? (IsAdmin ? "PlatformAdmin" : null);
    }

    /// <summary>Non-members get 404 (the organisation's console does not exist for them); members without the right get 403.</summary>
    private async Task<OrgAccess> AccessAsync(string slug, Guid userId, bool manage, bool owner, CancellationToken ct, bool track = false)
    {
        var normalized = (slug ?? string.Empty).Trim().ToLowerInvariant();
        var q = track ? _db.Organisations : _db.Organisations.AsNoTracking();
        var org = await q.FirstOrDefaultAsync(o => o.Slug == normalized, ct) ?? throw new NotFoundException("Organisation not found");
        var admin = await _access.IsAdminAsync(userId, ct);
        var role = await _access.OrgRoleAsync(org.Id, userId, ct);
        var a = new OrgAccess(org, role, admin);
        if (!admin && role is null) throw new NotFoundException("Organisation not found");
        if (owner && !a.IsOwner) throw new ForbiddenException("Only the organisation owner can do this");
        if (manage && !a.CanManage) throw new ForbiddenException("You do not manage tournaments for this organisation");
        return a;
    }

    private async Task<OrganisationDto> ToDtoAsync(Organisation o, string? myRole, bool canManage, CancellationToken ct)
    {
        PlayerRefDto? owner = null;
        if (o.OwnerUserId is { } id) owner = (await PlayerRefs.LoadAsync(_db, new[] { id }, ct)).Get(id);
        return new OrganisationDto
        {
            Id = o.Id, Name = o.Name, Slug = o.Slug, Bio = o.Bio, ContactEmail = o.ContactEmail, City = o.City, Website = o.Website, XHandle = o.XHandle,
            Instagram = o.Instagram, Discord = o.Discord, LogoUrl = o.LogoUrl, Status = o.Status.ToString(), IsPlatform = o.IsPlatform,
            VerificationRequested = o.VerificationRequested, ReviewNote = o.ReviewNote, MyRole = myRole, CanManage = canManage, Owner = owner, CreatedAt = o.CreatedAt,
        };
    }

    // ---------------- Organisation ----------------

    private static void ValidateOrg(SaveOrganisationRequest r, bool creating, List<string> errors)
    {
        var name = r.Name?.Trim() ?? string.Empty;
        if (name.Length is < 3 or > 60) errors.Add("Name must be 3 to 60 characters");
        if (creating)
        {
            var slug = r.Slug?.Trim().ToLowerInvariant() ?? string.Empty;
            if (!SlugPattern().IsMatch(slug) || slug.Contains("--")) errors.Add("Slug must be 3 to 30 lower-case letters, digits and single hyphens");
            else if (ReservedSlugs.Contains(slug)) errors.Add("That slug is taken");
        }
        if (string.IsNullOrWhiteSpace(r.ContactEmail) || r.ContactEmail.Trim().Length > 254 || !MailAddress.TryCreate(r.ContactEmail.Trim(), out _))
            errors.Add("Contact email must be a valid email address");
        if (r.Bio?.Trim().Length > 500) errors.Add("Bio must be 500 characters or fewer");
        if (!string.IsNullOrWhiteSpace(r.City) && ProfileValues.Canonical(r.City, ProfileValues.Cities) is null) errors.Add("City must be Lagos, Abuja, Port Harcourt, Ibadan or Other");
        if (!string.IsNullOrWhiteSpace(r.Website) && !(r.Website.Trim().Length <= 200 && Uri.TryCreate(r.Website.Trim(), UriKind.Absolute, out var w) && w.Scheme == Uri.UriSchemeHttps && string.IsNullOrEmpty(w.UserInfo)))
            errors.Add("Website must be an https link");
        if (!string.IsNullOrWhiteSpace(r.XHandle) && !SocialHandlePattern().IsMatch(r.XHandle.Trim().TrimStart('@'))) errors.Add("X handle can use letters, digits, dots and underscores");
        if (!string.IsNullOrWhiteSpace(r.Instagram) && !SocialHandlePattern().IsMatch(r.Instagram.Trim().TrimStart('@'))) errors.Add("Instagram handle can use letters, digits, dots and underscores");
        if (!string.IsNullOrWhiteSpace(r.Discord) && !(TournamentService.IsCommunityLink(r.Discord) && !r.Discord.Contains("whatsapp", StringComparison.OrdinalIgnoreCase)))
            errors.Add("Discord must be an https Discord invite link");
    }

    private static void ApplyOrg(Organisation o, SaveOrganisationRequest r)
    {
        o.Name = r.Name.Trim();
        o.NameNormalized = o.Name.ToLowerInvariant();
        o.ContactEmail = r.ContactEmail?.Trim();
        o.Bio = Blank(r.Bio);
        o.City = ProfileValues.Canonical(r.City, ProfileValues.Cities);
        o.Website = Blank(r.Website);
        o.XHandle = Blank(r.XHandle)?.TrimStart('@');
        o.Instagram = Blank(r.Instagram)?.TrimStart('@');
        o.Discord = Blank(r.Discord);
        o.VerificationRequested = r.VerificationRequested;
    }

    public async Task<OrganisationDto> ApplyAsync(Guid userId, SaveOrganisationRequest request, CancellationToken ct = default)
    {
        var errors = new List<string>();
        ValidateOrg(request, creating: true, errors);
        if (errors.Count > 0) throw new ValidationException(errors);
        var user = await _db.Users.AsNoTracking().IgnoreAutoIncludes().FirstOrDefaultAsync(u => u.Id == userId && u.DeletedAt == null, ct) ?? throw new UnauthorizedException("Sign in to continue");
        if (!user.IsEmailVerified) throw new BusinessRuleException("Verify your email before applying");
        if (string.IsNullOrWhiteSpace(user.Handle)) throw new BusinessRuleException("Pick a handle before applying");
        if (await _db.Organisations.AnyAsync(o => o.OwnerUserId == userId && o.Status == OrganisationStatus.Pending, ct))
            throw new ConflictException("You already have an application waiting for review");
        if (await _db.Organisations.CountAsync(o => o.OwnerUserId == userId && o.Status == OrganisationStatus.Approved, ct) >= 3)
            throw new BusinessRuleException("You can own up to 3 organisations");
        var slug = request.Slug!.Trim().ToLowerInvariant();
        var name = request.Name.Trim().ToLowerInvariant();
        if (await _db.Organisations.AnyAsync(o => o.Slug == slug, ct)) throw new ConflictException("That slug is taken");
        if (await _db.Organisations.AnyAsync(o => o.NameNormalized == name, ct)) throw new ConflictException("An organisation with that name already exists");
        var org = new Organisation { Slug = slug, Status = OrganisationStatus.Pending, OwnerUserId = userId, CreatedAt = Now, UpdatedAt = Now };
        ApplyOrg(org, request);
        _db.Organisations.Add(org);
        _db.OrganisationMembers.Add(new OrganisationMember { OrganisationId = org.Id, UserId = userId, Role = OrgMemberRole.Owner, AddedAt = Now });
        _audit.Record(userId, "org.apply", "Organisation", org.Id.ToString(), new { org.Name, org.Slug }, null);
        try { await _db.SaveChangesAsync(ct); }
        catch (DbUpdateException) { throw new ConflictException("That name or slug is taken"); }
        return await ToDtoAsync(org, nameof(OrgMemberRole.Owner), false, ct);
    }

    public async Task<OrganisationDto[]> MineAsync(Guid userId, CancellationToken ct = default)
    {
        var rows = await _db.OrganisationMembers.AsNoTracking().Where(m => m.UserId == userId)
            .Join(_db.Organisations.AsNoTracking(), m => m.OrganisationId, o => o.Id, (m, o) => new { m.Role, O = o })
            .OrderBy(x => x.O.Name).ToListAsync(ct);
        var list = new List<OrganisationDto>();
        foreach (var r in rows)
            list.Add(await ToDtoAsync(r.O, r.Role.ToString(), r.Role is OrgMemberRole.Owner or OrgMemberRole.TournamentAdmin && r.O.Status == OrganisationStatus.Approved, ct));
        return list.ToArray();
    }

    public async Task<OrgHomeDto> HomeAsync(string slug, Guid userId, CancellationToken ct = default)
    {
        var a = await AccessAsync(slug, userId, false, false, ct);
        var now = Now;
        var rows = await TournamentRowsAsync(a.Org.Id, ct);
        var tournamentIds = rows.Select(r => r.Id).ToList();
        var openDisputes = await _db.Disputes.AsNoTracking().Where(d => d.OrganisationId == a.Org.Id && (d.Status == DisputeStatus.Open || d.Status == DisputeStatus.Claimed))
            .OrderBy(d => d.SlaDeadline).ToListAsync(ct);
        var noShows = await NoShowMatchesAsync(tournamentIds, now, ct);
        var monthStart = new DateTime(now.Year, now.Month, 1, 0, 0, 0, DateTimeKind.Utc);
        var players = await _db.TournamentEntries.AsNoTracking().Where(e => tournamentIds.Contains(e.TournamentId) && e.CreatedAt >= monthStart)
            .Join(_db.TournamentEntryMembers.AsNoTracking(), e => e.Id, m => m.EntryId, (e, m) => m.UserId).Distinct().CountAsync(ct);
        var solo = await _db.TournamentEntries.AsNoTracking().Where(e => tournamentIds.Contains(e.TournamentId) && e.CreatedAt >= monthStart && e.UserId != null)
            .Select(e => e.UserId!.Value).Distinct().CountAsync(ct);
        var disputeRows = await DisputeService.RowsAsync(_db, openDisputes, now, ct);
        var attention = disputeRows.Select(d => new AttentionItemDto
            {
                Kind = d.Overdue ? "MissedSla" : "Dispute", Title = $"Dispute: {d.MatchLabel}", Detail = $"{d.TournamentTitle} · {d.RoundLabel}",
                Link = $"/org/{a.Org.Slug}/tournaments/{d.TournamentId}", At = d.SlaDeadline,
            })
            .Concat(noShows.Select(n => new AttentionItemDto
            {
                Kind = "NoShow", Title = $"No-show: {n.Label}", Detail = $"{n.Title} · waiting since {n.ReadyAt:HH:mm} UTC",
                Link = $"/org/{a.Org.Slug}/tournaments/{n.TournamentId}", At = n.Deadline,
            }))
            .OrderBy(x => x.At).Take(20).ToArray();
        return new OrgHomeDto
        {
            Organisation = await ToDtoAsync(a.Org, a.RoleName, a.CanManage && a.Org.Status == OrganisationStatus.Approved, ct),
            RunningNow = rows.Count(r => r.Stage == nameof(TournamentStage.Live)),
            LiveMatches = rows.Sum(r => r.LiveMatches),
            PlayersThisMonth = players + solo,
            NeedsAction = openDisputes.Count + noShows.Count,
            OpenDisputes = openDisputes.Count,
            NoShows = noShows.Count,
            Tournaments = rows.Where(r => r.Stage is not (nameof(TournamentStage.Completed) or nameof(TournamentStage.Cancelled))).OrderBy(r => r.StartsAt).Take(10).ToArray(),
            Attention = attention,
        };
    }

    private sealed record NoShowRow(Guid TournamentId, string Title, Guid MatchId, string Label, DateTime ReadyAt, DateTime Deadline);

    private async Task<List<NoShowRow>> NoShowMatchesAsync(IReadOnlyCollection<Guid> tournamentIds, DateTime now, CancellationToken ct)
    {
        var live = await _db.Tournaments.AsNoTracking().Where(t => tournamentIds.Contains(t.Id) && t.Status == TournamentStatus.InProgress)
            .Select(t => new { t.Id, t.Title, t.NoShowWindowMinutes }).ToDictionaryAsync(t => t.Id, ct);
        if (live.Count == 0) return new List<NoShowRow>();
        var ids = live.Keys.ToList();
        var matches = await _db.TournamentMatches.AsNoTracking().Where(m => ids.Contains(m.TournamentId) && m.Status == MatchStatus.Ready && m.ReadyAt != null).ToListAsync(ct);
        var overdue = matches.Where(m => now >= m.ReadyAt!.Value.AddMinutes(live[m.TournamentId].NoShowWindowMinutes)).ToList();
        if (overdue.Count == 0) return new List<NoShowRow>();
        var entryIds = overdue.SelectMany(m => new[] { m.EntryAId, m.EntryBId }).Where(e => e is not null).Select(e => e!.Value).ToList();
        var refs = await EngineQueries.RefsAsync(_db, await _db.TournamentEntries.AsNoTracking().Where(e => entryIds.Contains(e.Id)).ToListAsync(ct), ct);
        return overdue.Select(m => new NoShowRow(m.TournamentId, live[m.TournamentId].Title, m.Id, EngineQueries.MatchLabel(m, refs), m.ReadyAt!.Value,
            m.ReadyAt!.Value.AddMinutes(live[m.TournamentId].NoShowWindowMinutes))).ToList();
    }

    public async Task<OrganisationDto> UpdateAsync(string slug, Guid userId, SaveOrganisationRequest request, CancellationToken ct = default)
    {
        var a = await AccessAsync(slug, userId, false, true, ct, track: true);
        var errors = new List<string>();
        ValidateOrg(request, creating: false, errors);
        if (errors.Count > 0) throw new ValidationException(errors);
        var name = request.Name.Trim().ToLowerInvariant();
        if (name != a.Org.NameNormalized && await _db.Organisations.AnyAsync(o => o.NameNormalized == name && o.Id != a.Org.Id, ct))
            throw new ConflictException("An organisation with that name already exists");
        var before = new { a.Org.Name, a.Org.ContactEmail, a.Org.Website };
        ApplyOrg(a.Org, request);
        a.Org.UpdatedAt = Now;
        _audit.Record(userId, "org.update", "Organisation", a.Org.Id.ToString(), new { before, after = new { a.Org.Name, a.Org.ContactEmail, a.Org.Website } }, null);
        await _db.SaveChangesAsync(ct);
        return await ToDtoAsync(a.Org, a.RoleName, a.CanManage, ct);
    }

    public async Task<OrganisationDto> ArchiveAsync(string slug, Guid userId, CancellationToken ct = default)
    {
        var a = await AccessAsync(slug, userId, false, true, ct, track: true);
        if (a.Org.IsPlatform) throw new BusinessRuleException("The KultVibe organisation cannot be archived");
        if (await _db.Tournaments.AnyAsync(t => t.OrganisationId == a.Org.Id && TournamentLifecycle.Active.Contains(t.Status), ct))
            throw new BusinessRuleException("Finish or cancel your running tournaments first");
        a.Org.Status = OrganisationStatus.Archived;
        a.Org.UpdatedAt = Now;
        _audit.Record(userId, "org.archive", "Organisation", a.Org.Id.ToString(), null, null);
        await _db.SaveChangesAsync(ct);
        return await ToDtoAsync(a.Org, a.RoleName, false, ct);
    }

    private static string LogoFolder(Guid orgId) => $"kultvibe/orgs/{orgId:N}";

    public async Task<AvatarUploadSignatureDto> LogoSignatureAsync(string slug, Guid userId, CancellationToken ct = default)
    {
        var a = await AccessAsync(slug, userId, false, true, ct);
        if (string.IsNullOrWhiteSpace(_cloudinary.CloudName) || string.IsNullOrWhiteSpace(_cloudinary.ApiKey) || string.IsNullOrWhiteSpace(_cloudinary.ApiSecret))
            throw new BusinessRuleException("Image uploads are not set up yet");
        return CloudinaryApi.CreateSignature(_cloudinary, _time, LogoFolder(a.Org.Id), _cloudinary.MaxOrgLogoBytes);
    }

    public async Task<OrganisationDto> ConfirmLogoAsync(string slug, Guid userId, string publicId, CancellationToken ct = default)
    {
        var a = await AccessAsync(slug, userId, false, true, ct, track: true);
        if (string.IsNullOrWhiteSpace(_cloudinary.ApiSecret)) throw new BusinessRuleException("Image uploads are not set up yet");
        var fullId = (publicId ?? string.Empty).Trim();
        if (!fullId.StartsWith(LogoFolder(a.Org.Id) + "/", StringComparison.Ordinal) || fullId.Length > 200 || fullId.Contains(".."))
            throw new ValidationException("That upload does not belong to this organisation");
        var resource = await CloudinaryApi.GetResourceAsync(_http, _cloudinary, fullId, ct) ?? throw new ValidationException("Upload not found. Try again.");
        if (!CloudinaryApi.ImageFormats.Contains(resource.Format?.ToLowerInvariant()) || resource.Bytes <= 0 || resource.Bytes > _cloudinary.MaxOrgLogoBytes
            || !await CloudinaryApi.HasImageSignatureAsync(_http, resource, ct))
        {
            await CloudinaryApi.DestroyAsync(_http, _cloudinary, _time, fullId, ct);
            throw new ValidationException($"Logo must be a JPG, PNG or WebP image up to {_cloudinary.MaxOrgLogoBytes / 1024} KB");
        }
        var previous = a.Org.LogoPublicId;
        a.Org.LogoPublicId = fullId;
        a.Org.LogoUrl = $"https://res.cloudinary.com/{_cloudinary.CloudName}/image/upload/c_fill,w_256,h_256,f_auto,q_auto/v{resource.Version}/{fullId}";
        a.Org.UpdatedAt = Now;
        _audit.Record(userId, "org.logo", "Organisation", a.Org.Id.ToString(), new { previous, current = fullId }, null);
        await _db.SaveChangesAsync(ct);
        if (previous is not null && previous != fullId) await CloudinaryApi.DestroyAsync(_http, _cloudinary, _time, previous, ct);
        return await ToDtoAsync(a.Org, a.RoleName, a.CanManage, ct);
    }

    // ---------------- Members (G8) ----------------

    public async Task<OrgMemberDto[]> MembersAsync(string slug, Guid userId, CancellationToken ct = default)
    {
        var a = await AccessAsync(slug, userId, false, false, ct);
        return await MemberListAsync(a.Org.Id, ct);
    }

    private async Task<OrgMemberDto[]> MemberListAsync(Guid orgId, CancellationToken ct)
    {
        var members = await _db.OrganisationMembers.AsNoTracking().Where(m => m.OrganisationId == orgId).ToListAsync(ct);
        var referees = await _db.RefereeScopes.AsNoTracking().Where(s => s.OrganisationId == orgId).Select(s => new { s.UserId, s.GrantedAt }).ToListAsync(ct);
        var refs = await PlayerRefs.LoadAsync(_db, members.Select(m => m.UserId).Concat(referees.Select(r => r.UserId)), ct);
        return members.OrderBy(m => m.Role).ThenBy(m => m.AddedAt)
            .Select(m => new OrgMemberDto { UserId = m.UserId, Player = refs.Get(m.UserId), Role = m.Role.ToString(), AddedAt = m.AddedAt })
            .Concat(referees.Select(r => new OrgMemberDto { UserId = r.UserId, Player = refs.Get(r.UserId), Role = "Referee", AddedAt = r.GrantedAt }))
            .ToArray();
    }

    public async Task<OrgMemberDto[]> AddMemberAsync(string slug, Guid userId, OrgMemberRequest request, CancellationToken ct = default)
    {
        var a = await AccessAsync(slug, userId, false, true, ct);
        if (!Enum.TryParse<OrgMemberRole>(request.Role, true, out var role) || role is not (OrgMemberRole.TournamentAdmin or OrgMemberRole.Caster))
            throw new ValidationException("Role must be TournamentAdmin or Caster");
        var handle = (request.Handle ?? string.Empty).Trim().TrimStart('@').ToLowerInvariant();
        var user = await _db.Users.AsNoTracking().IgnoreAutoIncludes().FirstOrDefaultAsync(u => u.HandleNormalized == handle && u.DeletedAt == null, ct)
                   ?? throw new NotFoundException("No player with that handle");
        if (!user.IsEmailVerified) throw new BusinessRuleException("That player has not verified their email");
        var existing = await _db.OrganisationMembers.FirstOrDefaultAsync(m => m.OrganisationId == a.Org.Id && m.UserId == user.Id, ct);
        if (existing?.Role == OrgMemberRole.Owner) throw new BusinessRuleException("The owner's role cannot change");
        if (existing is null)
        {
            if (await _db.OrganisationMembers.CountAsync(m => m.OrganisationId == a.Org.Id, ct) >= 20) throw new BusinessRuleException("An organisation can have up to 20 members");
            _db.OrganisationMembers.Add(new OrganisationMember { OrganisationId = a.Org.Id, UserId = user.Id, Role = role, AddedAt = Now });
        }
        else existing.Role = role;
        _audit.Record(userId, "org.member.add", "Organisation", a.Org.Id.ToString(), new { member = user.Id, role = role.ToString() }, null);
        await _db.SaveChangesAsync(ct);
        await _notifications.NotifyAsync(user.Id, "OrgMember", $"You joined {a.Org.Name}", $"You were added as {(role == OrgMemberRole.TournamentAdmin ? "a tournament admin" : "a caster")}.",
            $"/org/{a.Org.Slug}", ct: ct);
        return await MemberListAsync(a.Org.Id, ct);
    }

    public async Task<OrgMemberDto[]> RemoveMemberAsync(string slug, Guid userId, Guid memberId, CancellationToken ct = default)
    {
        var a = await AccessAsync(slug, userId, false, true, ct);
        var member = await _db.OrganisationMembers.FirstOrDefaultAsync(m => m.OrganisationId == a.Org.Id && m.UserId == memberId, ct) ?? throw new NotFoundException("Member not found");
        if (member.Role == OrgMemberRole.Owner) throw new BusinessRuleException("The owner cannot be removed");
        _db.OrganisationMembers.Remove(member);
        _audit.Record(userId, "org.member.remove", "Organisation", a.Org.Id.ToString(), new { member = memberId }, null);
        await _db.SaveChangesAsync(ct);
        return await MemberListAsync(a.Org.Id, ct);
    }

    // ---------------- Tournaments (G3-G5) ----------------

    private async Task<List<OrgTournamentRowDto>> TournamentRowsAsync(Guid orgId, CancellationToken ct)
    {
        var list = await _db.Tournaments.AsNoTracking().Where(t => t.OrganisationId == orgId).OrderByDescending(t => t.StartsAt).Take(200).ToListAsync(ct);
        var ids = list.Select(t => t.Id).ToList();
        var checkedIn = await _db.TournamentEntries.AsNoTracking().Where(e => ids.Contains(e.TournamentId) && e.CheckedInAt != null)
            .GroupBy(e => e.TournamentId).Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.Count, ct);
        var matchStats = await _db.TournamentMatches.AsNoTracking().Where(m => ids.Contains(m.TournamentId))
            .GroupBy(m => m.TournamentId)
            .Select(g => new
            {
                g.Key,
                Total = g.Count(m => m.Status != MatchStatus.Bye && m.Status != MatchStatus.Void),
                Played = g.Count(m => m.Status == MatchStatus.Confirmed || m.Status == MatchStatus.Ruled || m.Status == MatchStatus.Walkover || m.Status == MatchStatus.DoubleDisqualified),
                Live = g.Count(m => m.Status == MatchStatus.Ready || m.Status == MatchStatus.Submitted || m.Status == MatchStatus.Disputed),
            }).ToDictionaryAsync(x => x.Key, ct);
        return list.Select(t =>
        {
            matchStats.TryGetValue(t.Id, out var s);
            return new OrgTournamentRowDto
            {
                Id = t.Id, Title = t.Title, Game = t.Game, Format = t.Format.ToString(), Stage = t.Stage.ToString(), EntryType = t.EntryType.ToString(),
                Capacity = t.Capacity, RegisteredCount = t.RegisteredCount, CheckedIn = checkedIn.GetValueOrDefault(t.Id), StartsAt = t.StartsAt,
                MatchesPlayed = s?.Played ?? 0, MatchesTotal = s?.Total ?? 0, LiveMatches = s?.Live ?? 0,
                PrizeDescription = t.PrizeDescription, IsFeatured = t.IsFeatured, PrizePaid = t.PrizePaidAt is not null,
            };
        }).ToList();
    }

    public async Task<OrgTournamentRowDto[]> TournamentsAsync(string slug, Guid userId, CancellationToken ct = default)
    {
        var a = await AccessAsync(slug, userId, false, false, ct);
        return (await TournamentRowsAsync(a.Org.Id, ct)).ToArray();
    }

    private void ValidateTournament(SaveOrgTournamentRequest r, bool creating, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(r.Title) || r.Title.Trim().Length is < 3 or > 120) errors.Add("Title must be 3 to 120 characters");
        if (string.IsNullOrWhiteSpace(r.Game) || r.Game.Trim().Length > 40) errors.Add("Game is required (40 characters or fewer)");
        if (!Enum.TryParse<TournamentFormat>(r.Format, true, out var f) || !FormatFlags.EngineFormats.Contains(f))
            errors.Add("Format must be SingleElimination, DoubleElimination, RoundRobin or GroupStage");
        else if (!_formats.IsEnabled(f)) errors.Add($"{f} tournaments are switched off for now");
        if (!Enum.TryParse<EntryType>(r.EntryType, true, out var et) || !Enum.IsDefined(et)) errors.Add("Entry type must be Solo or Squad");
        if (r.Capacity is < BracketMath.MinEntries or > BracketMath.MaxEntries) errors.Add($"Size must be between {BracketMath.MinEntries} and {BracketMath.MaxEntries}");
        if (f == TournamentFormat.RoundRobin && r.Capacity > 32) errors.Add("Round robin is limited to 32 entries");
        if (r.RegistrationDeadline == default) errors.Add("Registration deadline is required");
        if (r.StartsAt == default) errors.Add("Start time is required");
        if (r.RegistrationDeadline > r.StartsAt) errors.Add("Registration must close before the tournament starts");
        if (creating && r.RegistrationDeadline <= Now) errors.Add("Registration deadline must be in the future");
        if (r.CheckInWindowMinutes is < 5 or > 240) errors.Add("Check-in window must be 5 to 240 minutes");
        if (r.ResponseWindowMinutes is < 5 or > 240) errors.Add("Response window must be 5 to 240 minutes");
        if (r.NoShowWindowMinutes is < 5 or > 120) errors.Add("No-show window must be 5 to 120 minutes");
        if (r.GroupSize is < 3 or > 8) errors.Add("Group size must be 3 to 8");
        if (r.GroupAdvance < 1 || r.GroupAdvance >= r.GroupSize) errors.Add("Players advancing per group must be at least 1 and less than the group size");
        if (r.MinElo is < 0 or > 4000) errors.Add("Minimum ELO must be between 0 and 4000");
        if (r.PrizeDescription?.Length > 500) errors.Add("Prize description must be 500 characters or fewer");
        if (r.Rules?.Length > 8000) errors.Add("Rules must be 8000 characters or fewer");
        if (r.Schedule?.Length > 4000) errors.Add("Schedule must be 4000 characters or fewer");
        if (!string.IsNullOrWhiteSpace(r.City) && ProfileValues.Canonical(r.City, ProfileValues.Cities) is null) errors.Add("City must be Lagos, Abuja, Port Harcourt, Ibadan or Other");
        if (!string.IsNullOrWhiteSpace(r.Platform) && !TournamentService.Platforms.Contains(r.Platform.Trim(), StringComparer.OrdinalIgnoreCase)) errors.Add("Platform must be Mobile, Console or PC");
        var prizes = (r.PrizeBreakdown ?? Array.Empty<string>()).Where(p => !string.IsNullOrWhiteSpace(p)).ToArray();
        if (prizes.Length > 10 || prizes.Any(p => p.Trim().Length > 80)) errors.Add("Prize breakdown: up to 10 lines of 80 characters");
        if (!string.IsNullOrWhiteSpace(r.CommunityLink) && !TournamentService.IsCommunityLink(r.CommunityLink)) errors.Add("Group link must be an https WhatsApp group or Discord invite link");
    }

    private static void ApplyText(Tournament t, SaveOrgTournamentRequest r)
    {
        t.Title = r.Title.Trim();
        t.Rules = RichTextSanitizer.Sanitize(r.Rules);
        t.Schedule = RichTextSanitizer.Sanitize(r.Schedule);
        t.PrizeDescription = RichTextSanitizer.Sanitize(r.PrizeDescription);
        var prizes = (r.PrizeBreakdown ?? Array.Empty<string>()).Select(p => p.Trim()).Where(p => p.Length > 0).ToArray();
        t.PrizeBreakdown = prizes.Length == 0 ? null : string.Join('\n', prizes);
        t.CommunityLink = Blank(r.CommunityLink);
    }

    private static void ApplyStructure(Tournament t, SaveOrgTournamentRequest r)
    {
        t.Game = r.Game.Trim();
        t.Format = Enum.Parse<TournamentFormat>(r.Format, true);
        t.EntryType = Enum.Parse<EntryType>(r.EntryType, true);
        t.TeamSize = t.EntryType == EntryType.Squad ? 4 : 1;
        t.Capacity = r.Capacity;
        t.RegistrationDeadline = DateTime.SpecifyKind(r.RegistrationDeadline.ToUniversalTime(), DateTimeKind.Utc);
        t.StartsAt = DateTime.SpecifyKind(r.StartsAt.ToUniversalTime(), DateTimeKind.Utc);
        t.CheckInWindowMinutes = r.CheckInWindowMinutes;
        t.CheckInAt = t.StartsAt.AddMinutes(-r.CheckInWindowMinutes);
        t.ResponseWindowMinutes = r.ResponseWindowMinutes;
        t.NoShowWindowMinutes = r.NoShowWindowMinutes;
        t.BracketReset = r.BracketReset;
        t.GroupSize = r.GroupSize;
        t.GroupAdvance = r.GroupAdvance;
        t.MinElo = r.MinElo;
        t.City = ProfileValues.Canonical(r.City, ProfileValues.Cities);
        t.Platform = string.IsNullOrWhiteSpace(r.Platform) ? null : TournamentService.Platforms.First(p => p.Equals(r.Platform.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Featuring puts a tournament on the home page: platform admins only. Saves (and un-features others) in one transaction.</summary>
    private async Task SaveAsync(Tournament t, bool feature, bool admin, CancellationToken ct)
    {
        t.IsFeatured = admin ? feature : t.IsFeatured && feature;
        if (!t.IsFeatured) { await _db.SaveChangesAsync(ct); return; }
        var strategy = _db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            await using var tx = await _db.Database.BeginTransactionAsync(ct);
            await _db.Tournaments.Where(x => x.IsFeatured && x.Id != t.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.IsFeatured, false), ct);
            await _db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        });
    }

    public async Task<ManageTournamentDto> CreateTournamentAsync(string slug, Guid userId, SaveOrgTournamentRequest request, string? ip, CancellationToken ct = default)
    {
        var a = await AccessAsync(slug, userId, true, false, ct);
        if (a.Org.Status is OrganisationStatus.Rejected or OrganisationStatus.Archived) throw new BusinessRuleException("This organisation cannot run tournaments");
        var errors = new List<string>();
        ValidateTournament(request, creating: true, errors);
        if (errors.Count > 0) throw new ValidationException(errors);
        var t = new Tournament { CreatedByUserId = userId, OrganisationId = a.Org.Id, Status = TournamentStatus.Draft, CreatedAt = Now, UpdatedAt = Now };
        ApplyStructure(t, request);
        ApplyText(t, request);
        _db.Tournaments.Add(t);
        _audit.Record(userId, "tournament.create", "Tournament", t.Id.ToString(),
            new { org = a.Org.Slug, t.Title, t.Game, Format = t.Format.ToString(), EntryType = t.EntryType.ToString(), t.Capacity }, ip);
        await SaveAsync(t, request.IsFeatured, a.IsAdmin, ct);
        return await ManageDtoAsync(a, t.Id, ct);
    }

    public async Task<ManageTournamentDto> UpdateTournamentAsync(string slug, Guid tournamentId, Guid userId, SaveOrgTournamentRequest request, string? ip, CancellationToken ct = default)
    {
        var a = await AccessAsync(slug, userId, true, false, ct);
        var t = await _db.Tournaments.FirstOrDefaultAsync(x => x.Id == tournamentId && x.OrganisationId == a.Org.Id, ct) ?? throw new NotFoundException("Tournament not found");
        if (t.Stage is TournamentStage.Completed or TournamentStage.Cancelled) throw new BusinessRuleException("This tournament is finished");
        var errors = new List<string>();
        ValidateTournament(request, creating: false, errors);
        if (errors.Count > 0) throw new ValidationException(errors);
        var before = new { t.Title, t.Game, Format = t.Format.ToString(), t.Capacity, t.RegistrationDeadline, t.StartsAt, t.IsFeatured };
        if (t.Stage is TournamentStage.Draft or TournamentStage.Published)
        {
            var hasEntries = t.RegisteredCount > 0;
            if (hasEntries && (!t.Format.ToString().Equals(request.Format, StringComparison.OrdinalIgnoreCase) || !t.EntryType.ToString().Equals(request.EntryType, StringComparison.OrdinalIgnoreCase)))
                throw new BusinessRuleException("Format and entry type are locked once players have registered");
            if (request.Capacity < t.RegisteredCount) throw new BusinessRuleException($"Size cannot be below the {t.RegisteredCount} entries already registered");
            ApplyStructure(t, request);
        }
        else
        {
            // After registration closes the draw depends on these: only the text can change.
            var start = DateTime.SpecifyKind(request.StartsAt.ToUniversalTime(), DateTimeKind.Utc);
            if (!t.Format.ToString().Equals(request.Format, StringComparison.OrdinalIgnoreCase) || request.Capacity != t.Capacity || start != t.StartsAt
                || request.CheckInWindowMinutes != t.CheckInWindowMinutes || !t.EntryType.ToString().Equals(request.EntryType, StringComparison.OrdinalIgnoreCase))
                throw new BusinessRuleException("Registration has closed: only the title, rules, schedule, prize and group link can change now");
            t.ResponseWindowMinutes = request.ResponseWindowMinutes;
            t.NoShowWindowMinutes = request.NoShowWindowMinutes;
        }
        ApplyText(t, request);
        t.UpdatedAt = Now;
        _audit.Record(userId, "tournament.update", "Tournament", t.Id.ToString(),
            new { before, after = new { t.Title, t.Game, Format = t.Format.ToString(), t.Capacity, t.RegistrationDeadline, t.StartsAt, t.IsFeatured } }, ip);
        await SaveAsync(t, request.IsFeatured, a.IsAdmin, ct);
        return await ManageDtoAsync(a, t.Id, ct);
    }

    public async Task<ManageTournamentDto> ManageAsync(string slug, Guid tournamentId, Guid userId, CancellationToken ct = default)
    {
        var a = await AccessAsync(slug, userId, true, false, ct);
        if (!await _db.Tournaments.AnyAsync(t => t.Id == tournamentId && t.OrganisationId == a.Org.Id, ct)) throw new NotFoundException("Tournament not found");
        return await ManageDtoAsync(a, tournamentId, ct);
    }

    public async Task<AdminActor> AuthorizeTournamentAsync(string slug, Guid tournamentId, Guid userId, string? ip, CancellationToken ct = default)
    {
        var a = await AccessAsync(slug, userId, true, false, ct);
        if (!await _db.Tournaments.AnyAsync(t => t.Id == tournamentId && t.OrganisationId == a.Org.Id, ct)) throw new NotFoundException("Tournament not found");
        return new AdminActor(userId, ip);
    }

    public static string[] ActionsFor(Tournament t) => t.Stage switch
    {
        TournamentStage.Draft => new[] { "Publish", "Cancel" },
        TournamentStage.Published => new[] { "CloseRegistration", "OpenCheckIn", "Cancel" },
        TournamentStage.RegistrationClosed => new[] { "OpenCheckIn", "Cancel" },
        TournamentStage.CheckIn => new[] { "GoLive", "Cancel" },
        TournamentStage.Live => new[] { "Cancel" },
        TournamentStage.Completed => t.PrizePaidAt is null ? new[] { "MarkPrizePaid" } : Array.Empty<string>(),
        _ => Array.Empty<string>(),
    };

    private async Task<ManageTournamentDto> ManageDtoAsync(OrgAccess a, Guid tournamentId, CancellationToken ct)
    {
        var now = Now;
        var t = await _db.Tournaments.AsNoTracking().FirstAsync(x => x.Id == tournamentId, ct);
        var detail = await _tournaments.GetForAdminAsync(tournamentId, ct);
        var entries = await _db.TournamentEntries.AsNoTracking().Where(e => e.TournamentId == t.Id).OrderBy(e => e.CreatedAt).ToListAsync(ct);
        var refs = await EngineQueries.RefsAsync(_db, entries, ct);
        var matches = await _db.TournamentMatches.AsNoTracking().Where(m => m.TournamentId == t.Id).ToListAsync(ct);
        var noShows = matches.Where(m => m.Status == MatchStatus.Ready && m.ReadyAt is not null).OrderBy(m => m.ReadyAt)
            .Select(m =>
            {
                var deadline = m.ReadyAt!.Value.AddMinutes(t.NoShowWindowMinutes);
                return new NoShowDto
                {
                    MatchId = m.Id, RoundLabel = EngineQueries.RoundLabel(m, matches),
                    A = m.EntryAId is { } x && refs.TryGetValue(x, out var ra) ? ra : null, B = m.EntryBId is { } y && refs.TryGetValue(y, out var rb) ? rb : null,
                    ReadyAt = m.ReadyAt!.Value, Deadline = deadline, AReady = m.ReadyAAt is not null, BReady = m.ReadyBAt is not null, Overdue = now >= deadline,
                };
            }).ToArray();
        var disputes = await _db.Disputes.AsNoTracking().Where(d => d.TournamentId == t.Id).OrderByDescending(d => d.OpenedAt).Take(50).ToListAsync(ct);
        return new ManageTournamentDto
        {
            Tournament = detail, Stage = t.Stage.ToString(), Actions = ActionsFor(t),
            Entries = entries.Where(e => e.Status != EntryStatus.Removed || t.Stage >= TournamentStage.Live).Select(e => new ManageEntryDto
            {
                Entry = refs[e.Id], RegisteredAt = e.CreatedAt, CheckedInAt = e.CheckedInAt, ForcedCheckIn = e.CheckedInByUserId is not null,
            }).ToArray(),
            NoShows = noShows,
            Bracket = await TournamentEngineService.BuildBracketAsync(_db, t, null, now, ct),
            Disputes = (await DisputeService.RowsAsync(_db, disputes, now, ct)).ToArray(),
            CheckedIn = entries.Count(e => e.CheckedInAt is not null),
            CheckInOpensAt = t.StartsAt.AddMinutes(-t.CheckInWindowMinutes),
            PrizePaidAt = t.PrizePaidAt, CancelReason = t.CancelReason,
            FormatEnabled = FormatFlags.EngineFormats.Contains(t.Format) && _formats.IsEnabled(t.Format),
        };
    }

    public async Task<PagedResult<DisputeRowDto>> DisputesAsync(string slug, Guid userId, PageQuery page, CancellationToken ct = default)
    {
        var a = await AccessAsync(slug, userId, true, false, ct);
        var (p, size) = page.Normalised(50);
        var q = _db.Disputes.AsNoTracking().Where(d => d.OrganisationId == a.Org.Id);
        var total = await q.CountAsync(ct);
        var list = await q.OrderBy(d => d.Status == DisputeStatus.Ruled || d.Status == DisputeStatus.Closed).ThenByDescending(d => d.OpenedAt)
            .Skip((p - 1) * size).Take(size).ToListAsync(ct);
        return new PagedResult<DisputeRowDto> { Items = await DisputeService.RowsAsync(_db, list, Now, ct), Total = total, Page = p, PageSize = size };
    }

    public async Task<OrgAnalyticsDto> AnalyticsAsync(string slug, Guid userId, CancellationToken ct = default)
    {
        var a = await AccessAsync(slug, userId, true, false, ct);
        var tournaments = await _db.Tournaments.AsNoTracking().Where(t => t.OrganisationId == a.Org.Id && t.Status != TournamentStatus.Draft)
            .Select(t => new { t.Id, t.Status, t.Game }).ToListAsync(ct);
        var ids = tournaments.Select(t => t.Id).ToList();
        var entries = await _db.TournamentEntries.AsNoTracking().Where(e => ids.Contains(e.TournamentId) && e.Status != EntryStatus.Removed)
            .Select(e => new { e.Id, e.TournamentId, e.UserId, e.CreatedAt }).ToListAsync(ct);
        var entryIds = entries.Select(e => e.Id).ToList();
        var squadPlayers = await _db.TournamentEntryMembers.AsNoTracking().Where(m => entryIds.Contains(m.EntryId)).Select(m => new { m.EntryId, m.UserId }).ToListAsync(ct);
        var playerTournaments = entries.Where(e => e.UserId is not null).Select(e => (User: e.UserId!.Value, e.TournamentId))
            .Concat(squadPlayers.Join(entries, m => m.EntryId, e => e.Id, (m, e) => (User: m.UserId, e.TournamentId)))
            .Distinct().ToList();
        var perPlayer = playerTournaments.GroupBy(x => x.User).Select(g => g.Count()).ToList();
        var ruled = await _db.Disputes.AsNoTracking().Where(d => d.OrganisationId == a.Org.Id).Select(d => new { d.OpenedAt, d.RuledAt }).ToListAsync(ct);
        var minutes = ruled.Where(d => d.RuledAt is not null).Select(d => (d.RuledAt!.Value - d.OpenedAt).TotalMinutes).ToList();
        var now = Now;
        var months = Enumerable.Range(0, 6).Select(i => new DateTime(now.Year, now.Month, 1, 0, 0, 0, DateTimeKind.Utc).AddMonths(-5 + i)).ToList();
        var games = tournaments.Join(entries, t => t.Id, e => e.TournamentId, (t, e) => t.Game).GroupBy(g => g).Select(g => new { Game = g.Key, Count = g.Count() })
            .OrderByDescending(g => g.Count).Take(5).ToList();
        return new OrgAnalyticsDto
        {
            Tournaments = tournaments.Count,
            Completed = tournaments.Count(t => t.Status == TournamentStatus.Completed),
            Entries = entries.Count,
            UniquePlayers = perPlayer.Count,
            RepeatPlayerPercent = perPlayer.Count == 0 ? 0 : (int)Math.Round(100.0 * perPlayer.Count(c => c > 1) / perPlayer.Count),
            Disputes = ruled.Count,
            AverageMinutesToRule = minutes.Count == 0 ? null : (int)Math.Round(minutes.Average()),
            EntriesPerMonth = months.Select(m => new MonthCountDto { Month = m.ToString("yyyy-MM"), Count = entries.Count(e => e.CreatedAt >= m && e.CreatedAt < m.AddMonths(1)) }).ToArray(),
            TopGames = games.Select(g => new GameShareDto { Game = g.Game, Entries = g.Count, Percent = entries.Count == 0 ? 0 : (int)Math.Round(100.0 * g.Count / entries.Count) }).ToArray(),
        };
    }

    // ---------------- Platform admin ----------------

    public async Task<PagedResult<OrganisationDto>> AdminListAsync(string? status, PageQuery page, CancellationToken ct = default)
    {
        var (p, size) = page.Normalised(100);
        var q = _db.Organisations.AsNoTracking().AsQueryable();
        if (!string.IsNullOrWhiteSpace(status) && !status.Equals("all", StringComparison.OrdinalIgnoreCase))
        {
            if (!Enum.TryParse<OrganisationStatus>(status, true, out var s) || !Enum.IsDefined(s)) throw new ValidationException("Status must be Pending, Approved, Rejected, Archived or all");
            q = q.Where(o => o.Status == s);
        }
        var total = await q.CountAsync(ct);
        var list = await q.OrderBy(o => o.Status == OrganisationStatus.Pending ? 0 : 1).ThenByDescending(o => o.CreatedAt).Skip((p - 1) * size).Take(size).ToListAsync(ct);
        var items = new List<OrganisationDto>();
        foreach (var o in list) items.Add(await ToDtoAsync(o, "PlatformAdmin", o.Status == OrganisationStatus.Approved, ct));
        return new PagedResult<OrganisationDto> { Items = items, Total = total, Page = p, PageSize = size };
    }

    public async Task<OrganisationDto> ApproveAsync(Guid id, AdminActor actor, CancellationToken ct = default)
    {
        var o = await _db.Organisations.FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw new NotFoundException("Organisation not found");
        if (o.Status == OrganisationStatus.Approved) return await ToDtoAsync(o, "PlatformAdmin", true, ct);
        if (o.Status == OrganisationStatus.Archived) throw new BusinessRuleException("This organisation is archived");
        o.Status = OrganisationStatus.Approved;
        o.ReviewedAt = Now;
        o.ReviewedByUserId = actor.UserId;
        o.ReviewNote = null;
        _audit.Record(actor.UserId, "org.approve", "Organisation", o.Id.ToString(), new { o.Name, o.Slug }, actor.Ip);
        await _db.SaveChangesAsync(ct);
        if (o.OwnerUserId is { } owner)
            await _notifications.NotifyAsync(owner, "OrgApproved", $"{o.Name} is approved", "You can publish tournaments now.", $"/org/{o.Slug}", email: true, ct);
        return await ToDtoAsync(o, "PlatformAdmin", true, ct);
    }

    public async Task<OrganisationDto> RejectAsync(Guid id, ReviewOrganisationRequest request, AdminActor actor, CancellationToken ct = default)
    {
        var note = (request.Note ?? string.Empty).Trim();
        if (note.Length is < 5 or > 300) throw new ValidationException("Give the applicant a reason (5 to 300 characters)");
        var o = await _db.Organisations.FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw new NotFoundException("Organisation not found");
        if (o.IsPlatform) throw new BusinessRuleException("The KultVibe organisation cannot be rejected");
        if (o.Status != OrganisationStatus.Pending) throw new BusinessRuleException("Only pending applications can be rejected");
        o.Status = OrganisationStatus.Rejected;
        o.ReviewedAt = Now;
        o.ReviewedByUserId = actor.UserId;
        o.ReviewNote = note;
        _audit.Record(actor.UserId, "org.reject", "Organisation", o.Id.ToString(), new { o.Name, note }, actor.Ip);
        await _db.SaveChangesAsync(ct);
        if (o.OwnerUserId is { } owner)
            await _notifications.NotifyAsync(owner, "OrgRejected", $"{o.Name} was not approved", note, "/org/new", email: true, ct);
        return await ToDtoAsync(o, "PlatformAdmin", false, ct);
    }

    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}
