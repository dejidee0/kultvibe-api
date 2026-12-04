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

namespace KultVibe.Infrastructure.Compete;

public sealed class RankService : IRankService
{
    private readonly ApplicationDbContext _db;
    private readonly TimeProvider _time;

    public RankService(ApplicationDbContext db, TimeProvider time)
    {
        _db = db; _time = time;
    }

    public async Task<MyRanksDto> ForUserAsync(Guid userId, CancellationToken ct = default)
    {
        var thresholds = await ThresholdsAsync(_db, ct);
        var ratings = await _db.PlayerRatings.AsNoTracking().Where(r => r.UserId == userId).OrderByDescending(r => r.Elo).ToListAsync(ct);
        var history = await _db.EloHistory.AsNoTracking().Where(h => h.UserId == userId).OrderByDescending(h => h.Id).Take(50)
            .Select(h => new EloHistoryDto { Game = h.Game, MatchId = h.MatchId, Before = h.Before, After = h.After, Delta = h.Delta, CreatedAt = h.CreatedAt })
            .ToArrayAsync(ct);
        return new MyRanksDto
        {
            Overall = Overall(ratings.Select(r => r.Elo), thresholds),
            Ratings = ratings.Select(r => ToDto(r, thresholds)).ToArray(),
            History = history,
            Streak = await StreakAsync(userId, ct),
            Tiers = thresholds.OrderBy(t => t.MinElo).Select(t => new RankTierDto { Tier = t.Tier, Label = t.Label, MinElo = t.MinElo }).ToArray(),
        };
    }

    public async Task<StreakDto> StreakAsync(Guid userId, CancellationToken ct = default)
    {
        var days = await CompeteQueries.LiveMatches(_db).Where(m => m.PlayerAId == userId || m.PlayerBId == userId)
            .Select(m => m.PlayedAt).ToListAsync(ct);
        var today = Streaks.LagosDay(_time.GetUtcNow().UtcDateTime);
        var lagosDays = days.Select(Streaks.LagosDay).ToArray();
        var (current, longest) = Streaks.Compute(lagosDays, today);
        return new StreakDto { Current = current, Longest = longest, PlayedToday = lagosDays.Contains(today) };
    }

    public async Task<RankTierDto[]> TiersAsync(CancellationToken ct = default)
        => (await ThresholdsAsync(_db, ct)).OrderBy(t => t.MinElo).Select(t => new RankTierDto { Tier = t.Tier, Label = t.Label, MinElo = t.MinElo }).ToArray();

    public static async Task<List<RankThreshold>> ThresholdsAsync(ApplicationDbContext db, CancellationToken ct)
    {
        var list = await db.RankThresholds.AsNoTracking().ToListAsync(ct);
        return list.Count > 0 ? list : RankThreshold.Defaults.ToList();
    }

    public static RankSummaryDto Overall(IEnumerable<int> elos, IReadOnlyCollection<RankThreshold> thresholds)
    {
        var list = elos.ToArray();
        var best = list.Length == 0 ? Elo.StartingRating : list.Max();
        var tier = RankTiers.For(best, thresholds);
        var next = RankTiers.Next(best, thresholds);
        return new RankSummaryDto { Tier = tier.Tier, Label = tier.Label, Elo = best, NextTier = next?.Tier, NextTierMinElo = next?.MinElo };
    }

    public static GameRatingDto ToDto(PlayerRating r, IReadOnlyCollection<RankThreshold> thresholds)
    {
        var tier = RankTiers.For(r.Elo, thresholds);
        var next = RankTiers.Next(r.Elo, thresholds);
        return new GameRatingDto { Game = r.Game, Elo = r.Elo, Tier = tier.Tier, TierLabel = tier.Label, Wins = r.Wins, Losses = r.Losses, NextTier = next?.Tier, NextTierMinElo = next?.MinElo };
    }
}

public sealed class LeaderboardService : ILeaderboardService
{
    private readonly ApplicationDbContext _db;
    private readonly TimeProvider _time;

    public LeaderboardService(ApplicationDbContext db, TimeProvider time)
    {
        _db = db; _time = time;
    }

    /// <summary>Monday 00:00 in Lagos, as UTC.</summary>
    public static DateTime WeekStartUtc(DateTime nowUtc)
    {
        var lagos = nowUtc + Streaks.LagosOffset;
        var daysSinceMonday = ((int)lagos.DayOfWeek + 6) % 7;
        return lagos.Date.AddDays(-daysSinceMonday) - Streaks.LagosOffset;
    }

    public static DateTime MonthStartUtc(DateTime nowUtc)
    {
        var lagos = nowUtc + Streaks.LagosOffset;
        return new DateTime(lagos.Year, lagos.Month, 1, 0, 0, 0, DateTimeKind.Utc) - Streaks.LagosOffset;
    }

    public async Task<PagedResult<LeaderboardRowDto>> GetAsync(LeaderboardQuery query, CancellationToken ct = default)
    {
        var page = Math.Max(1, query.Page);
        var size = Math.Clamp(query.PageSize, 1, 100);
        var scope = (query.Scope ?? "global").Trim().ToLowerInvariant();
        var period = (query.Period ?? "all").Trim().ToLowerInvariant();
        if (scope is not ("global" or "region" or "city")) throw new ValidationException("Scope must be global, region or city");
        if (period is not ("weekly" or "monthly" or "all")) throw new ValidationException("Period must be weekly, monthly or all");
        var city = ProfileValues.Canonical(query.City, ProfileValues.Cities);
        var region = ProfileValues.Canonical(query.Region, ProfileValues.Regions);
        if (scope == "city" && city is null) throw new ValidationException("City must be Lagos, Abuja, Port Harcourt, Ibadan or Other");
        if (scope == "region" && region is null) throw new ValidationException("Region must be one of the six zones");
        var game = string.IsNullOrWhiteSpace(query.Game) ? null : query.Game.Trim();
        var thresholds = await RankService.ThresholdsAsync(_db, ct);

        var users = _db.Users.Where(u => u.DeletedAt == null && u.Handle != null);
        if (scope == "city") users = users.Where(u => u.City == city);
        if (scope == "region") users = users.Where(u => u.Region == region);

        var ratings = _db.PlayerRatings.Where(r => game == null || r.Game == game);
        // Best rating per user (or the one game's rating).
        var best = ratings.GroupBy(r => r.UserId)
            .Select(g => new { UserId = g.Key, Elo = g.Max(r => r.Elo), Wins = g.Sum(r => r.Wins), Losses = g.Sum(r => r.Losses) })
            .Where(r => users.Any(u => u.Id == r.UserId));

        if (period == "all")
        {
            var total = await best.CountAsync(ct);
            var rows = await best.OrderByDescending(r => r.Elo).ThenByDescending(r => r.Wins).ThenBy(r => r.UserId)
                .Skip((page - 1) * size).Take(size).ToListAsync(ct);
            return await BuildAsync(rows.Select(r => (r.UserId, r.Elo, r.Wins, r.Losses, (int?)null)).ToList(), total, page, size, game, thresholds, ct);
        }

        var now = _time.GetUtcNow().UtcDateTime;
        var from = period == "weekly" ? WeekStartUtc(now) : MonthStartUtc(now);
        var gains = _db.EloHistory.Where(h => h.CreatedAt >= from && (game == null || h.Game == game))
            .GroupBy(h => h.UserId).Select(g => new { UserId = g.Key, Gain = g.Sum(h => h.Delta) })
            .Where(g => users.Any(u => u.Id == g.UserId));
        var joined = gains.Join(best, g => g.UserId, b => b.UserId, (g, b) => new { g.UserId, g.Gain, b.Elo, b.Wins, b.Losses });
        var count = await joined.CountAsync(ct);
        var list = await joined.OrderByDescending(r => r.Gain).ThenByDescending(r => r.Elo).ThenBy(r => r.UserId)
            .Skip((page - 1) * size).Take(size).ToListAsync(ct);
        return await BuildAsync(list.Select(r => (r.UserId, r.Elo, r.Wins, r.Losses, (int?)r.Gain)).ToList(), count, page, size, game, thresholds, ct);
    }

    private async Task<PagedResult<LeaderboardRowDto>> BuildAsync(List<(Guid UserId, int Elo, int Wins, int Losses, int? Gain)> rows, int total, int page, int size,
        string? game, IReadOnlyCollection<RankThreshold> thresholds, CancellationToken ct)
    {
        var ids = rows.Select(r => r.UserId).ToArray();
        var refs = await PlayerRefs.LoadAsync(_db, ids, ct);
        var cities = await _db.Users.AsNoTracking().IgnoreAutoIncludes().Where(u => ids.Contains(u.Id)).Select(u => new { u.Id, u.City, u.MainGame }).ToDictionaryAsync(u => u.Id, ct);
        return new PagedResult<LeaderboardRowDto>
        {
            Items = rows.Select((r, i) => new LeaderboardRowDto
            {
                Position = (page - 1) * size + i + 1,
                Player = refs.Get(r.UserId),
                City = cities.TryGetValue(r.UserId, out var c) ? c.City : null,
                Game = game ?? (cities.TryGetValue(r.UserId, out var g) ? g.MainGame : null),
                Elo = r.Elo,
                Tier = RankTiers.For(r.Elo, thresholds).Tier,
                PeriodGain = r.Gain,
                Wins = r.Wins,
                Losses = r.Losses,
            }).ToList(),
            Total = total, Page = page, PageSize = size,
        };
    }

    public async Task<CityRivalryDto> CityRivalryAsync(CancellationToken ct = default)
    {
        var from = WeekStartUtc(_time.GetUtcNow().UtcDateTime);
        // Net change per player and city this week (reversals cancel out), then only gains count.
        var perPlayer = await _db.EloHistory.Where(h => h.CreatedAt >= from && h.City != null)
            .GroupBy(h => new { h.City, h.UserId }).Select(g => new { g.Key.City, g.Key.UserId, Net = g.Sum(h => h.Delta) })
            .ToListAsync(ct);
        var byCity = perPlayer.GroupBy(p => p.City!).ToDictionary(g => g.Key, g => (Gain: g.Sum(p => Math.Max(0, p.Net)), Players: g.Count()));
        var rows = ProfileValues.Cities
            .Select(c => new { City = c, Stats = byCity.TryGetValue(c, out var s) ? s : (0, 0) })
            .OrderByDescending(x => x.Stats.Item1).ThenBy(x => Array.IndexOf(ProfileValues.Cities, x.City))
            .Select((x, i) => new CityRivalryRowDto { Position = i + 1, City = x.City, EloGained = x.Stats.Item1, Players = x.Stats.Item2 })
            .ToArray();
        return new CityRivalryDto { WeekStartsAt = from, Cities = rows };
    }
}

public sealed class TournamentService : ITournamentService
{
    private readonly ApplicationDbContext _db;
    private readonly IAuditTrail _audit;
    private readonly INotificationService _notifications;
    private readonly IAchievementService _achievements;
    private readonly IMatchService _matches;
    private readonly TimeProvider _time;

    public TournamentService(ApplicationDbContext db, IAuditTrail audit, INotificationService notifications, IAchievementService achievements, IMatchService matches, TimeProvider time)
    {
        _db = db; _audit = audit; _notifications = notifications; _achievements = achievements; _matches = matches; _time = time;
    }

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    public async Task<PagedResult<TournamentListItemDto>> ListAsync(TournamentFilter filter, CancellationToken ct = default)
    {
        var page = Math.Max(1, filter.Page);
        var size = Math.Clamp(filter.PageSize, 1, 50);
        var q = _db.Tournaments.AsNoTracking().AsQueryable();
        if (!string.IsNullOrWhiteSpace(filter.Game)) q = q.Where(t => t.Game == filter.Game.Trim());
        if (!string.IsNullOrWhiteSpace(filter.Format))
        {
            if (!Enum.TryParse<TournamentFormat>(filter.Format, true, out var format)) throw new ValidationException("Unknown format");
            q = q.Where(t => t.Format == format);
        }
        var city = ProfileValues.Canonical(filter.City, ProfileValues.Cities);
        if (city is not null) q = q.Where(t => t.City == city);
        var now = Now;
        var status = (filter.Status ?? "upcoming").Trim().ToLowerInvariant();
        q = status switch
        {
            "open" => q.Where(t => t.Status == TournamentStatus.Open && t.RegistrationDeadline > now && t.RegisteredCount < t.Capacity),
            "upcoming" => q.Where(t => t.Status == TournamentStatus.Open || t.Status == TournamentStatus.InProgress),
            "completed" => q.Where(t => t.Status == TournamentStatus.Completed),
            "all" => q,
            _ => throw new ValidationException("Status must be open, upcoming, completed or all"),
        };
        q = status == "completed" ? q.OrderByDescending(t => t.StartsAt) : q.OrderBy(t => t.StartsAt);
        var result = await q.ToPageAsync(page, size, ct);
        return new PagedResult<TournamentListItemDto> { Items = result.Items.Select(t => ToListItem(t, now)).ToList(), Total = result.Total, Page = page, PageSize = size };
    }

    public async Task<TournamentDetailDto> GetAsync(Guid id, Guid? viewerId, CancellationToken ct = default)
    {
        var t = await _db.Tournaments.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw new NotFoundException("Tournament not found");
        var regs = await _db.TournamentRegistrations.AsNoTracking().Where(r => r.TournamentId == id).OrderBy(r => r.CreatedAt).Select(r => r.UserId).ToListAsync(ct);
        var refs = await PlayerRefs.LoadAsync(_db, regs, ct);
        var matches = await _matches.ListAsync(id, new PageQuery { Page = 1, PageSize = 50 }, ct);
        return new TournamentDetailDto
        {
            Id = t.Id, Title = t.Title, Game = t.Game, Format = t.Format.ToString(), Status = t.Status.ToString(), Capacity = t.Capacity,
            RegisteredCount = t.RegisteredCount, RegistrationDeadline = t.RegistrationDeadline, StartsAt = t.StartsAt, MinElo = t.MinElo,
            PrizeDescription = t.PrizeDescription, SponsorName = t.SponsorName, Rules = t.Rules, Schedule = t.Schedule, City = t.City,
            RegistrationOpen = t.RegistrationOpen(Now),
            IsRegistered = viewerId is null ? null : regs.Contains(viewerId.Value),
            Players = regs.Select(refs.Get).Where(p => p.Handle is not null).ToArray(),
            Matches = matches.Items.ToArray(),
        };
    }

    public async Task<TournamentDetailDto> RegisterAsync(Guid id, Guid userId, CancellationToken ct = default)
    {
        var user = await _db.Users.AsNoTracking().IgnoreAutoIncludes().FirstOrDefaultAsync(u => u.Id == userId && u.DeletedAt == null, ct)
                   ?? throw new UnauthorizedException("Sign in to continue");
        if (string.IsNullOrWhiteSpace(user.Handle)) throw new BusinessRuleException("Pick a handle before you register");
        var t = await _db.Tournaments.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw new NotFoundException("Tournament not found");
        if (await _db.TournamentRegistrations.AnyAsync(r => r.TournamentId == id && r.UserId == userId, ct))
            throw new ConflictException("You are already registered for this tournament");
        if (t.Status != TournamentStatus.Open || Now >= t.RegistrationDeadline) throw new BusinessRuleException("Registration is closed");
        if (t.MinElo is not null)
        {
            var elo = await _db.PlayerRatings.Where(r => r.UserId == userId && r.Game == t.Game).Select(r => (int?)r.Elo).FirstOrDefaultAsync(ct) ?? Elo.StartingRating;
            if (elo < t.MinElo) throw new BusinessRuleException($"This tournament needs {t.MinElo} ELO in {t.Game}. You have {elo}.");
        }

        var now = Now;
        var strategy = _db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            await using var tx = await _db.Database.BeginTransactionAsync(ct);
            // Atomic seat claim: the cap holds even when many people register at once.
            var claimed = await _db.Tournaments
                .Where(x => x.Id == id && x.Status == TournamentStatus.Open && x.RegistrationDeadline > now && x.RegisteredCount < x.Capacity)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.RegisteredCount, x => x.RegisteredCount + 1), ct);
            if (claimed == 0) throw new BusinessRuleException("This tournament is full");
            _db.TournamentRegistrations.Add(new TournamentRegistration { TournamentId = id, UserId = userId, CreatedAt = now });
            try
            {
                await _db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException)
            {
                _db.ChangeTracker.Clear();
                throw new ConflictException("You are already registered for this tournament");
            }
            await tx.CommitAsync(ct);
        });

        await _notifications.NotifyAsync(userId, "TournamentRegistered", $"You're in: {t.Title}", $"Starts {t.StartsAt:ddd d MMM, HH:mm} UTC. We'll remind you the day before.", $"/compete/{t.Id}", ct: ct);
        await _achievements.EvaluateAsync(userId, ct);
        return await GetAsync(id, userId, ct);
    }

    public async Task WithdrawAsync(Guid id, Guid userId, CancellationToken ct = default)
    {
        var t = await _db.Tournaments.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw new NotFoundException("Tournament not found");
        if (t.Status != TournamentStatus.Open || Now >= t.RegistrationDeadline) throw new BusinessRuleException("Registration is closed, so you can't withdraw now");
        var strategy = _db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            await using var tx = await _db.Database.BeginTransactionAsync(ct);
            var removed = await _db.TournamentRegistrations.Where(r => r.TournamentId == id && r.UserId == userId).ExecuteDeleteAsync(ct);
            if (removed == 0) throw new NotFoundException("You are not registered for this tournament");
            await _db.Tournaments.Where(x => x.Id == id && x.RegisteredCount > 0)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.RegisteredCount, x => x.RegisteredCount - 1), ct);
            await tx.CommitAsync(ct);
        });
    }

    public async Task<MyTournamentDto[]> ForUserAsync(Guid userId, CancellationToken ct = default)
    {
        var now = Now;
        var rows = await _db.TournamentRegistrations.AsNoTracking().Where(r => r.UserId == userId)
            .Join(_db.Tournaments.AsNoTracking(), r => r.TournamentId, t => t.Id, (r, t) => new { r.CreatedAt, T = t })
            .OrderBy(x => x.T.StartsAt).ToListAsync(ct);
        return rows.Select(x => new MyTournamentDto { Tournament = ToListItem(x.T, now), RegisteredAt = x.CreatedAt }).ToArray();
    }

    public async Task<TournamentDetailDto> CreateAsync(SaveTournamentRequest request, AdminActor actor, CancellationToken ct = default)
    {
        Validate(request, creating: true);
        var t = new Tournament { CreatedByUserId = actor.UserId ?? Guid.Empty };
        Apply(t, request);
        _db.Tournaments.Add(t);
        _audit.Record(actor.UserId, "tournament.create", "Tournament", t.Id.ToString(), new { t.Title, t.Game, Format = t.Format.ToString(), t.Capacity }, actor.Ip);
        await _db.SaveChangesAsync(ct);
        return await GetAsync(t.Id, null, ct);
    }

    public async Task<TournamentDetailDto> UpdateAsync(Guid id, SaveTournamentRequest request, AdminActor actor, CancellationToken ct = default)
    {
        Validate(request, creating: false);
        var t = await _db.Tournaments.FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw new NotFoundException("Tournament not found");
        if (request.Capacity < t.RegisteredCount) throw new BusinessRuleException($"Capacity cannot be below the {t.RegisteredCount} players already registered");
        var before = new { t.Title, t.Game, Format = t.Format.ToString(), t.Capacity, Status = t.Status.ToString(), t.RegistrationDeadline, t.StartsAt };
        Apply(t, request);
        if (request.Status is not null) t.Status = Enum.Parse<TournamentStatus>(request.Status, true);
        _audit.Record(actor.UserId, "tournament.update", "Tournament", t.Id.ToString(),
            new { before, after = new { t.Title, t.Game, Format = t.Format.ToString(), t.Capacity, Status = t.Status.ToString(), t.RegistrationDeadline, t.StartsAt } }, actor.Ip);
        await _db.SaveChangesAsync(ct);
        return await GetAsync(t.Id, null, ct);
    }

    private void Validate(SaveTournamentRequest r, bool creating)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(r.Title) || r.Title.Trim().Length is < 3 or > 120) errors.Add("Title must be 3 to 120 characters");
        if (string.IsNullOrWhiteSpace(r.Game) || r.Game.Trim().Length > 40) errors.Add("Game is required (40 characters or fewer)");
        if (!Enum.TryParse<TournamentFormat>(r.Format, true, out var f) || !Enum.IsDefined(f)) errors.Add("Format must be SingleElimination, DoubleElimination, RoundRobin, Swiss or League");
        if (r.Capacity is < 2 or > 1024) errors.Add("Capacity must be between 2 and 1024");
        if (r.RegistrationDeadline.Kind == DateTimeKind.Unspecified && r.RegistrationDeadline == default) errors.Add("Registration deadline is required");
        if (r.StartsAt == default) errors.Add("Start time is required");
        if (r.RegistrationDeadline > r.StartsAt) errors.Add("Registration must close before the tournament starts");
        if (creating && r.RegistrationDeadline <= Now) errors.Add("Registration deadline must be in the future");
        if (r.MinElo is < 0 or > 4000) errors.Add("Minimum ELO must be between 0 and 4000");
        if (r.PrizeDescription?.Length > 500) errors.Add("Prize description must be 500 characters or fewer");
        if (r.SponsorName?.Length > 120) errors.Add("Sponsor must be 120 characters or fewer");
        if (r.Rules?.Length > 8000) errors.Add("Rules must be 8000 characters or fewer");
        if (r.Schedule?.Length > 4000) errors.Add("Schedule must be 4000 characters or fewer");
        if (!string.IsNullOrWhiteSpace(r.City) && ProfileValues.Canonical(r.City, ProfileValues.Cities) is null) errors.Add("City must be Lagos, Abuja, Port Harcourt, Ibadan or Other");
        if (r.Status is not null && !(Enum.TryParse<TournamentStatus>(r.Status, true, out var s) && Enum.IsDefined(s))) errors.Add("Status must be Open, InProgress, Completed or Cancelled");
        if (errors.Count > 0) throw new ValidationException(errors);
    }

    private static void Apply(Tournament t, SaveTournamentRequest r)
    {
        t.Title = r.Title.Trim();
        t.Game = r.Game.Trim();
        t.Format = Enum.Parse<TournamentFormat>(r.Format, true);
        t.Capacity = r.Capacity;
        t.RegistrationDeadline = DateTime.SpecifyKind(r.RegistrationDeadline.ToUniversalTime(), DateTimeKind.Utc);
        t.StartsAt = DateTime.SpecifyKind(r.StartsAt.ToUniversalTime(), DateTimeKind.Utc);
        t.MinElo = r.MinElo;
        t.PrizeDescription = Blank(r.PrizeDescription);
        t.SponsorName = Blank(r.SponsorName);
        t.Rules = Blank(r.Rules);
        t.Schedule = Blank(r.Schedule);
        t.City = ProfileValues.Canonical(r.City, ProfileValues.Cities);
    }

    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    public static TournamentListItemDto ToListItem(Tournament t, DateTime now) => new()
    {
        Id = t.Id, Title = t.Title, Game = t.Game, Format = t.Format.ToString(), Status = t.Status.ToString(), Capacity = t.Capacity,
        RegisteredCount = t.RegisteredCount, RegistrationDeadline = t.RegistrationDeadline, StartsAt = t.StartsAt, MinElo = t.MinElo,
        PrizeDescription = t.PrizeDescription, SponsorName = t.SponsorName, City = t.City, RegistrationOpen = t.RegistrationOpen(now),
    };
}

public sealed class MatchService : IMatchService
{
    private readonly ApplicationDbContext _db;
    private readonly IAuditTrail _audit;
    private readonly IDomainEvents _events;
    private readonly TimeProvider _time;

    public MatchService(ApplicationDbContext db, IAuditTrail audit, IDomainEvents events, TimeProvider time)
    {
        _db = db; _audit = audit; _events = events; _time = time;
    }

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    public async Task<MatchSummaryDto> RecordAsync(RecordMatchRequest request, AdminActor actor, CancellationToken ct = default)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(request.PlayerAHandle) || string.IsNullOrWhiteSpace(request.PlayerBHandle)) errors.Add("Both players are required");
        if (string.IsNullOrWhiteSpace(request.WinnerHandle)) errors.Add("Winner is required");
        if (request.ScoreA is < 0 or > 999 || request.ScoreB is < 0 or > 999) errors.Add("Scores must be between 0 and 999");
        if (!string.IsNullOrWhiteSpace(request.EvidenceUrl) && (request.EvidenceUrl.Length > 500
            || !Uri.TryCreate(request.EvidenceUrl.Trim(), UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https")))
            errors.Add("Evidence link must be a full http(s) URL");
        if (request.PlayedAt is { } played && played.ToUniversalTime() > Now.AddMinutes(5)) errors.Add("Match time cannot be in the future");
        if (errors.Count > 0) throw new ValidationException(errors);

        var a = await FindPlayerAsync(request.PlayerAHandle, ct);
        var b = await FindPlayerAsync(request.PlayerBHandle, ct);
        if (a.Id == b.Id) throw new ValidationException("Pick two different players");
        var winnerHandle = request.WinnerHandle.Trim().TrimStart('@').ToLowerInvariant();
        var winner = winnerHandle == a.HandleNormalized ? a : winnerHandle == b.HandleNormalized ? b : throw new ValidationException("Winner must be one of the two players");
        var loser = winner.Id == a.Id ? b : a;

        string game;
        if (request.TournamentId is { } tid)
        {
            var t = await _db.Tournaments.AsNoTracking().FirstOrDefaultAsync(x => x.Id == tid, ct) ?? throw new NotFoundException("Tournament not found");
            if (t.Status == TournamentStatus.Cancelled) throw new BusinessRuleException("This tournament was cancelled");
            var registered = await _db.TournamentRegistrations.CountAsync(r => r.TournamentId == tid && (r.UserId == a.Id || r.UserId == b.Id), ct);
            if (registered != 2) throw new BusinessRuleException("Both players must be registered for this tournament");
            game = t.Game;
        }
        else
        {
            if (string.IsNullOrWhiteSpace(request.Game) || request.Game.Trim().Length > 40) throw new ValidationException("Game is required");
            game = request.Game.Trim();
        }

        var match = new Match
        {
            TournamentId = request.TournamentId, Game = game, PlayerAId = a.Id, PlayerBId = b.Id, WinnerId = winner.Id,
            ScoreA = request.ScoreA, ScoreB = request.ScoreB, EvidenceUrl = string.IsNullOrWhiteSpace(request.EvidenceUrl) ? null : request.EvidenceUrl.Trim(),
            RecordedByUserId = actor.UserId, PlayedAt = request.PlayedAt?.ToUniversalTime() ?? Now, CreatedAt = Now,
        };

        int winnerDelta = 0, loserDelta = 0;
        await InRatingsTransactionAsync(async () =>
        {
            var wr = await RatingAsync(winner.Id, game, ct);
            var lr = await RatingAsync(loser.Id, game, ct);
            (winnerDelta, loserDelta) = Elo.Apply(wr.Elo, lr.Elo);
            _db.Matches.Add(match);
            AddHistory(winner, match, wr, winnerDelta);
            AddHistory(loser, match, lr, loserDelta);
            wr.Elo += winnerDelta; wr.Wins++; wr.UpdatedAt = Now;
            lr.Elo += loserDelta; lr.Losses++; lr.UpdatedAt = Now;
            _audit.Record(actor.UserId, "match.record", "Match", match.Id.ToString(), new
            {
                game, tournamentId = match.TournamentId, playerA = a.Handle, playerB = b.Handle, winner = winner.Handle,
                match.ScoreA, match.ScoreB, match.EvidenceUrl, winnerDelta, loserDelta,
            }, actor.Ip);
        }, ct);

        await _events.PublishAsync(new MatchConfirmed(match.Id, game, winner.Id, loser.Id, winnerDelta, loserDelta, match.TournamentId, false), ct);
        return (await SummariesAsync(new[] { match.Id }, ct))[0];
    }

    public async Task<MatchSummaryDto> ReverseAsync(Guid matchId, ReverseMatchRequest request, AdminActor actor, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.Reason) || request.Reason.Trim().Length > 400) throw new ValidationException("Give a reason (400 characters or fewer)");
        var original = await _db.Matches.AsNoTracking().FirstOrDefaultAsync(m => m.Id == matchId, ct) ?? throw new NotFoundException("Match not found");
        if (original.IsReversal) throw new BusinessRuleException("A reversal cannot be reversed. Record the correct result instead.");

        var reversal = new Match
        {
            TournamentId = original.TournamentId, Game = original.Game, PlayerAId = original.PlayerAId, PlayerBId = original.PlayerBId,
            WinnerId = original.WinnerId, ScoreA = original.ScoreA, ScoreB = original.ScoreB, RecordedByUserId = actor.UserId,
            ReversesMatchId = original.Id, Note = request.Reason.Trim(), PlayedAt = original.PlayedAt, CreatedAt = Now,
        };
        var loserId = original.WinnerId == original.PlayerAId ? original.PlayerBId : original.PlayerAId;
        int winnerUndo = 0, loserUndo = 0;

        await InRatingsTransactionAsync(async () =>
        {
            if (await _db.Matches.AnyAsync(m => m.ReversesMatchId == matchId, ct)) throw new ConflictException("This match was already reversed");
            var deltas = await _db.EloHistory.AsNoTracking().Where(h => h.MatchId == matchId).ToDictionaryAsync(h => h.UserId, h => h.Delta, ct);
            var players = await _db.Users.IgnoreAutoIncludes().Where(u => u.Id == original.PlayerAId || u.Id == original.PlayerBId).ToDictionaryAsync(u => u.Id, ct);
            var wr = await RatingAsync(original.WinnerId, original.Game, ct);
            var lr = await RatingAsync(loserId, original.Game, ct);
            winnerUndo = -deltas.GetValueOrDefault(original.WinnerId);
            loserUndo = -deltas.GetValueOrDefault(loserId);
            _db.Matches.Add(reversal);
            AddHistory(players[original.WinnerId], reversal, wr, winnerUndo);
            AddHistory(players[loserId], reversal, lr, loserUndo);
            wr.Elo += winnerUndo; wr.Wins = Math.Max(0, wr.Wins - 1); wr.UpdatedAt = Now;
            lr.Elo += loserUndo; lr.Losses = Math.Max(0, lr.Losses - 1); lr.UpdatedAt = Now;
            _audit.Record(actor.UserId, "match.reverse", "Match", original.Id.ToString(), new { reversalId = reversal.Id, reason = reversal.Note, winnerUndo, loserUndo }, actor.Ip);
        }, ct);

        await _events.PublishAsync(new MatchConfirmed(reversal.Id, original.Game, original.WinnerId, loserId, winnerUndo, loserUndo, original.TournamentId, true), ct);
        return (await SummariesAsync(new[] { reversal.Id }, ct))[0];
    }

    public async Task<PagedResult<MatchSummaryDto>> ListAsync(Guid? tournamentId, PageQuery page, CancellationToken ct = default)
    {
        var (p, size) = page.Normalised(100);
        var q = _db.Matches.AsNoTracking().AsQueryable();
        if (tournamentId is not null) q = q.Where(m => m.TournamentId == tournamentId);
        var total = await q.CountAsync(ct);
        var ids = await q.OrderByDescending(m => m.CreatedAt).Skip((p - 1) * size).Take(size).Select(m => m.Id).ToListAsync(ct);
        return new PagedResult<MatchSummaryDto> { Items = (await SummariesAsync(ids, ct)).ToList(), Total = total, Page = p, PageSize = size };
    }

    public async Task<MatchSummaryDto[]> ForUserAsync(Guid userId, int take, CancellationToken ct = default)
    {
        var ids = await _db.Matches.AsNoTracking().Where(m => m.PlayerAId == userId || m.PlayerBId == userId)
            .OrderByDescending(m => m.CreatedAt).Take(Math.Clamp(take, 1, 50)).Select(m => m.Id).ToListAsync(ct);
        return await SummariesAsync(ids, ct);
    }

    private async Task<MatchSummaryDto[]> SummariesAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct)
    {
        if (ids.Count == 0) return Array.Empty<MatchSummaryDto>();
        var matches = await _db.Matches.AsNoTracking().Where(m => ids.Contains(m.Id)).ToListAsync(ct);
        var deltas = await _db.EloHistory.AsNoTracking().Where(h => ids.Contains(h.MatchId)).Select(h => new { h.MatchId, h.UserId, h.Delta }).ToListAsync(ct);
        var reversed = await _db.Matches.AsNoTracking().Where(m => m.ReversesMatchId != null && ids.Contains(m.ReversesMatchId.Value)).Select(m => m.ReversesMatchId!.Value).ToListAsync(ct);
        var refs = await PlayerRefs.LoadAsync(_db, matches.SelectMany(m => new[] { m.PlayerAId, m.PlayerBId }), ct);
        var byId = matches.ToDictionary(m => m.Id);
        return ids.Where(byId.ContainsKey).Select(id =>
        {
            var m = byId[id];
            return new MatchSummaryDto
            {
                Id = m.Id, TournamentId = m.TournamentId, Game = m.Game, PlayerA = refs.Get(m.PlayerAId), PlayerB = refs.Get(m.PlayerBId),
                WinnerHandle = refs.Get(m.WinnerId).Handle, ScoreA = m.ScoreA, ScoreB = m.ScoreB,
                DeltaA = deltas.FirstOrDefault(d => d.MatchId == m.Id && d.UserId == m.PlayerAId)?.Delta ?? 0,
                DeltaB = deltas.FirstOrDefault(d => d.MatchId == m.Id && d.UserId == m.PlayerBId)?.Delta ?? 0,
                EvidenceUrl = m.EvidenceUrl, IsReversal = m.IsReversal, ReversesMatchId = m.ReversesMatchId, Reversed = reversed.Contains(m.Id),
                Note = m.Note, PlayedAt = m.PlayedAt,
            };
        }).ToArray();
    }

    private async Task<Domain.Identity.User> FindPlayerAsync(string handle, CancellationToken ct)
    {
        var normalized = handle.Trim().TrimStart('@').ToLowerInvariant();
        return await _db.Users.IgnoreAutoIncludes().FirstOrDefaultAsync(u => u.HandleNormalized == normalized && u.DeletedAt == null, ct)
               ?? throw new NotFoundException($"No player with handle @{handle.Trim().TrimStart('@')}");
    }

    private async Task<PlayerRating> RatingAsync(Guid userId, string game, CancellationToken ct)
    {
        var rating = await _db.PlayerRatings.FirstOrDefaultAsync(r => r.UserId == userId && r.Game == game, ct);
        if (rating is not null) return rating;
        rating = new PlayerRating { UserId = userId, Game = game, Elo = Elo.StartingRating, UpdatedAt = Now };
        _db.PlayerRatings.Add(rating);
        return rating;
    }

    private void AddHistory(Domain.Identity.User user, Match match, PlayerRating rating, int delta)
        => _db.EloHistory.Add(new EloHistory
        {
            UserId = user.Id, Game = match.Game, MatchId = match.Id, Before = rating.Elo, After = rating.Elo + delta, Delta = delta,
            City = user.City, Region = user.Region, CreatedAt = Now,
        });

    /// <summary>
    /// Both ratings, the match, the history rows and the audit row are saved in one transaction.
    /// An application lock serialises rating updates so two results for the same player cannot interleave.
    /// </summary>
    private async Task InRatingsTransactionAsync(Func<Task> work, CancellationToken ct)
    {
        var strategy = _db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            await using var tx = await _db.Database.BeginTransactionAsync(ct);
            await _db.Database.ExecuteSqlRawAsync("EXEC sp_getapplock @Resource = 'kv-ratings', @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 15000", ct);
            await work();
            await _db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        });
    }
}

/// <summary>MatchConfirmed → in-app notification, email and a realtime push to both players; achievements re-checked.</summary>
public sealed class MatchConfirmedHandler : IDomainEventHandler<MatchConfirmed>
{
    private readonly INotificationService _notifications;
    private readonly IRealtimePublisher _realtime;
    private readonly IAchievementService _achievements;

    public MatchConfirmedHandler(INotificationService notifications, IRealtimePublisher realtime, IAchievementService achievements)
    {
        _notifications = notifications; _realtime = realtime; _achievements = achievements;
    }

    public async Task HandleAsync(MatchConfirmed e, CancellationToken ct = default)
    {
        string Signed(int d) => d >= 0 ? $"+{d}" : d.ToString();
        var link = "/dashboard/rank";
        if (e.IsReversal)
        {
            await _notifications.NotifyAsync(e.WinnerId, "MatchReversed", $"Result corrected ({e.Game})", $"A recorded result was reversed by an admin. ELO {Signed(e.WinnerDelta)}.", link, email: true, ct);
            await _notifications.NotifyAsync(e.LoserId, "MatchReversed", $"Result corrected ({e.Game})", $"A recorded result was reversed by an admin. ELO {Signed(e.LoserDelta)}.", link, email: true, ct);
        }
        else
        {
            await _notifications.NotifyAsync(e.WinnerId, "MatchConfirmed", $"Win confirmed ({e.Game})", $"Your result is in. ELO {Signed(e.WinnerDelta)}.", link, email: true, ct);
            await _notifications.NotifyAsync(e.LoserId, "MatchConfirmed", $"Result confirmed ({e.Game})", $"Your result is in. ELO {Signed(e.LoserDelta)}. Run it back.", link, email: true, ct);
        }
        foreach (var (user, delta) in new[] { (e.WinnerId, e.WinnerDelta), (e.LoserId, e.LoserDelta) })
        {
            await _realtime.ToUserAsync(user, IRealtimePublisher.MatchConfirmed, new { matchId = e.MatchId, game = e.Game, delta, isReversal = e.IsReversal, tournamentId = e.TournamentId }, ct);
            await _achievements.EvaluateAsync(user, ct);
        }
    }
}
