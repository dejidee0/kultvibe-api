using KultVibe.Application.Compete;
using KultVibe.Application.Profiles;
using KultVibe.Domain.Compete;
using KultVibe.Domain.Identity;
using KultVibe.Domain.Profiles;
using KultVibe.Infrastructure.Persistence;
using KultVibe.Infrastructure.Profiles;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace KultVibe.Infrastructure.Compete.Engine;

/// <summary>Features:Formats:{Name}. Single elimination is always on; formats outside the engine are always off.</summary>
public sealed class FormatFlags : IFormatFlags
{
    public static readonly TournamentFormat[] EngineFormats =
        { TournamentFormat.SingleElimination, TournamentFormat.DoubleElimination, TournamentFormat.RoundRobin, TournamentFormat.GroupStage };

    private readonly IConfiguration _config;
    public FormatFlags(IConfiguration config) => _config = config;

    public bool IsEnabled(TournamentFormat format)
        => format == TournamentFormat.SingleElimination
           || (EngineFormats.Contains(format) && _config.GetValue($"Features:Formats:{format}", true));

    public string[] Enabled() => EngineFormats.Where(IsEnabled).Select(f => f.ToString()).ToArray();
}

/// <summary>CMP-10 hook: Prompt 7 pays prizes from escrow here. Until then nothing moves.</summary>
public sealed class NoOpPayoutService : IPayoutService
{
    private readonly ILogger<NoOpPayoutService> _logger;
    public NoOpPayoutService(ILogger<NoOpPayoutService> logger) => _logger = logger;

    public Task TournamentCompletedAsync(Guid tournamentId, CancellationToken ct = default)
    {
        _logger.LogInformation("Tournament {TournamentId} completed: payout step is a no-op until the wallet ships", tournamentId);
        return Task.CompletedTask;
    }
}

/// <summary>Who may do what in the tournament engine. Every check reads roles from the database, not the token.</summary>
public sealed class CompeteAccess
{
    private readonly ApplicationDbContext _db;
    public CompeteAccess(ApplicationDbContext db) => _db = db;

    public Task<bool> IsAdminAsync(Guid userId, CancellationToken ct)
        => _db.UserRoles.AnyAsync(r => r.UserId == userId && r.Role == Role.Admin, ct);

    public Task<bool> IsRefereeAsync(Guid userId, CancellationToken ct)
        => _db.UserRoles.AnyAsync(r => r.UserId == userId && (r.Role == Role.Referee || r.Role == Role.Admin), ct);

    public async Task<OrgMemberRole?> OrgRoleAsync(Guid organisationId, Guid userId, CancellationToken ct)
        => await _db.OrganisationMembers.Where(m => m.OrganisationId == organisationId && m.UserId == userId).Select(m => (OrgMemberRole?)m.Role).FirstOrDefaultAsync(ct);

    /// <summary>Platform admins, or the organisation's owner and tournament admins.</summary>
    public async Task<bool> CanManageAsync(Tournament t, Guid userId, CancellationToken ct)
    {
        if (await IsAdminAsync(userId, ct)) return true;
        if (t.OrganisationId is null) return false;
        var role = await OrgRoleAsync(t.OrganisationId.Value, userId, ct);
        return role is OrgMemberRole.Owner or OrgMemberRole.TournamentAdmin;
    }

    /// <summary>No scope rows (a Prompt 5 referee) or a null-organisation row means every tournament.</summary>
    public async Task<bool> RefereeCoversAsync(Guid refereeId, Guid? organisationId, CancellationToken ct)
    {
        if (await IsAdminAsync(refereeId, ct)) return true;
        var scopes = await _db.RefereeScopes.AsNoTracking().Where(s => s.UserId == refereeId).Select(s => s.OrganisationId).ToListAsync(ct);
        return scopes.Count == 0 || scopes.Any(s => s is null) || (organisationId is not null && scopes.Contains(organisationId));
    }

    /// <summary>A referee never rules on a match they play in, or one involving a teammate.</summary>
    public async Task<bool> RefereeConflictAsync(Guid refereeId, TournamentMatch m, CancellationToken ct)
    {
        var entryIds = new[] { m.EntryAId, m.EntryBId }.Where(e => e is not null).Select(e => e!.Value).ToArray();
        var players = (await EngineQueries.PlayersAsync(_db, entryIds, ct)).Values.SelectMany(x => x).Distinct().ToList();
        if (players.Contains(refereeId)) return true;
        var refereeTeams = _db.TeamMembers.Where(tm => tm.UserId == refereeId).Select(tm => tm.TeamId);
        return await _db.TeamMembers.AnyAsync(tm => refereeTeams.Contains(tm.TeamId) && players.Contains(tm.UserId), ct);
    }
}

public static class EngineQueries
{
    /// <summary>The players of each entry: the solo player, or the squad members.</summary>
    public static async Task<Dictionary<Guid, List<Guid>>> PlayersAsync(ApplicationDbContext db, IReadOnlyCollection<Guid> entryIds, CancellationToken ct)
    {
        var result = entryIds.Distinct().ToDictionary(id => id, _ => new List<Guid>());
        if (result.Count == 0) return result;
        var ids = result.Keys.ToArray();
        var solo = await db.TournamentEntries.AsNoTracking().Where(e => ids.Contains(e.Id) && e.UserId != null).Select(e => new { e.Id, UserId = e.UserId!.Value }).ToListAsync(ct);
        foreach (var s in solo) result[s.Id].Add(s.UserId);
        var members = await db.TournamentEntryMembers.AsNoTracking().Where(m => ids.Contains(m.EntryId)).ToListAsync(ct);
        foreach (var m in members) if (!result[m.EntryId].Contains(m.UserId)) result[m.EntryId].Add(m.UserId);
        return result;
    }

    /// <summary>
    /// As <see cref="PlayersAsync(ApplicationDbContext, IReadOnlyCollection{Guid}, CancellationToken)"/>, using entries the
    /// caller already loaded: solo entries (a player, no squad) need no query; squads still read their members.
    /// </summary>
    public static Task<Dictionary<Guid, List<Guid>>> PlayersAsync(ApplicationDbContext db, IReadOnlyCollection<TournamentEntry> loaded, IReadOnlyCollection<Guid> entryIds, CancellationToken ct)
    {
        var byId = loaded.ToDictionary(e => e.Id);
        var ids = entryIds.Distinct().ToList();
        if (ids.Any(id => !byId.TryGetValue(id, out var e) || e.UserId is null || e.TeamId is not null)) return PlayersAsync(db, ids, ct);
        return Task.FromResult(ids.ToDictionary(id => id, id => new List<Guid> { byId[id].UserId!.Value }));
    }

    /// <summary>The viewer's entry ids (solo, captain or squad member) in the given tournaments.</summary>
    public static async Task<List<TournamentEntry>> EntriesForUserAsync(ApplicationDbContext db, Guid userId, Guid? tournamentId, CancellationToken ct)
    {
        var memberOf = db.TournamentEntryMembers.Where(m => m.UserId == userId).Select(m => m.EntryId);
        var q = db.TournamentEntries.AsNoTracking().Where(e => e.UserId == userId || e.CaptainUserId == userId || memberOf.Contains(e.Id));
        if (tournamentId is not null) q = q.Where(e => e.TournamentId == tournamentId);
        return await q.ToListAsync(ct);
    }

    public static async Task<Dictionary<Guid, EntryRefDto>> RefsAsync(ApplicationDbContext db, IEnumerable<TournamentEntry> entries, CancellationToken ct)
    {
        var list = entries.ToList();
        if (list.Count == 0) return new();
        var players = await PlayersAsync(db, list.Select(e => e.Id).ToArray(), ct);
        var people = await PlayerRefs.LoadAsync(db, players.Values.SelectMany(x => x).Concat(list.Select(e => e.CaptainUserId)), ct);
        var teamIds = list.Where(e => e.TeamId is not null).Select(e => e.TeamId!.Value).Distinct().ToArray();
        var teams = await db.Teams.AsNoTracking().Where(t => teamIds.Contains(t.Id)).Select(t => new { t.Id, t.Name }).ToDictionaryAsync(t => t.Id, t => t.Name, ct);
        return list.ToDictionary(e => e.Id, e =>
        {
            var squad = e.TeamId is not null;
            var captain = people.Get(e.CaptainUserId);
            var name = squad ? (teams.TryGetValue(e.TeamId!.Value, out var tn) ? tn : e.DisplayName) : captain.Handle ?? e.DisplayName;
            return new EntryRefDto
            {
                Id = e.Id, Name = name, AvatarUrl = squad ? null : captain.AvatarUrl, TeamId = e.TeamId, Seed = e.Seed, SeedElo = e.SeedElo,
                Status = e.Status.ToString(), CheckedIn = e.CheckedInAt is not null,
                Members = squad ? players[e.Id].OrderBy(u => u == e.CaptainUserId ? 0 : 1).Select(people.Get).ToArray() : Array.Empty<PlayerRefDto>(),
            };
        });
    }

    public static string RoundLabel(TournamentMatch m, IReadOnlyCollection<TournamentMatch> all)
    {
        int Max(BracketSection s) => all.Where(x => x.Section == s && x.GroupNumber == m.GroupNumber).Select(x => x.Round).DefaultIfEmpty(1).Max();
        switch (m.Section)
        {
            case BracketSection.GrandFinal: return m.Round == 1 ? "Grand final" : "Grand final reset";
            case BracketSection.Losers: return m.Round == Max(BracketSection.Losers) ? "Losers final" : $"Losers round {m.Round}";
            case BracketSection.RoundRobin: return $"Round {m.Round}";
            case BracketSection.Group: return $"Group {GroupLetter(m.GroupNumber ?? 1)} · Round {m.Round}";
            default:
                var remaining = Max(m.Section) - m.Round + 1;
                var label = remaining switch { 1 => "Final", 2 => "Semi-final", 3 => "Quarter-final", _ => $"Round of {1 << remaining}" };
                var doubleElim = all.Any(x => x.Section == BracketSection.Losers || x.Section == BracketSection.GrandFinal);
                if (m.Section == BracketSection.Playoff) return $"Playoff {label.ToLowerInvariant()}";
                return doubleElim ? (remaining == 1 ? "Winners final" : $"Winners {label.ToLowerInvariant()}") : label;
        }
    }

    public static string GroupLetter(int group) => group is >= 1 and <= 26 ? ((char)('A' + group - 1)).ToString() : group.ToString();

    public static Dictionary<Guid, int> Seeds(IEnumerable<TournamentEntry> entries)
        => entries.Where(e => e.Seed is not null).ToDictionary(e => e.Id, e => e.Seed!.Value);

    public static BracketMatchDto ToDto(TournamentMatch m, IReadOnlyCollection<TournamentMatch> all, IReadOnlyDictionary<Guid, EntryRefDto> refs) => new()
    {
        Id = m.Id, Section = m.Section.ToString(), Round = m.Round, Position = m.Position, Group = m.GroupNumber, RoundLabel = RoundLabel(m, all),
        A = m.EntryAId is { } a && refs.TryGetValue(a, out var ra) ? ra : null,
        B = m.EntryBId is { } b && refs.TryGetValue(b, out var rb) ? rb : null,
        SlotA = m.SlotA.ToString(), SlotB = m.SlotB.ToString(), Status = m.Status.ToString(), WinnerEntryId = m.WinnerEntryId,
        ScoreA = m.ScoreA, ScoreB = m.ScoreB, Uncontested = m.Uncontested, NextMatchId = m.NextMatchId, ReadyAt = m.ReadyAt, CompletedAt = m.CompletedAt,
    };

    public static string MatchLabel(TournamentMatch m, IReadOnlyDictionary<Guid, EntryRefDto> refs)
    {
        string Name(Guid? id) => id is { } x && refs.TryGetValue(x, out var r) ? r.Name : "TBD";
        return $"{Name(m.EntryAId)} vs {Name(m.EntryBId)}";
    }
}
