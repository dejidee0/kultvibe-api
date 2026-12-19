using KultVibe.Domain.Compete;
using KultVibe.Domain.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace KultVibe.Infrastructure.Persistence;

/// <summary>
/// E: sample data for staging only: 40 fake players across every rank tier, 2 organisations and 3
/// tournaments in different states. Guarded by the environment name: it runs only when the environment is
/// exactly "Staging", and it refuses outright in Production. Idempotent (a marker organisation).
/// The fake players have no password and use the reserved .invalid email domain, so nobody can sign in as them
/// and no email can ever reach a real inbox. Sample prize figures live here, never in production data.
/// </summary>
public static class StagingSeeder
{
    public const string EnvironmentName = "Staging";
    public const string MarkerSlug = "staging-lagos-gaming";
    public const int Players = 40;
    private const string Game = "EA FC";

    private static readonly string[] Names =
    {
        "adaeze", "tunde", "chioma", "emeka", "folake", "ibrahim", "kemi", "musa", "ngozi", "segun",
        "aisha", "bayo", "chidi", "dami", "efe", "funmi", "gbenga", "hauwa", "ifeanyi", "jide",
        "kelechi", "lola", "maryam", "nnamdi", "obinna", "patience", "quadri", "rukayat", "sola", "tobi",
        "uche", "victor", "wale", "xavier", "yemi", "zainab", "amaka", "bolaji", "chuka", "dayo",
    };

    private static readonly string[] Cities = { "Lagos", "Abuja", "Port Harcourt", "Ibadan", "Other" };

    /// <summary>True when the seed ran (or had already run) for this environment.</summary>
    public static async Task<bool> RunAsync(ApplicationDbContext db, string environmentName, TimeProvider time, ILogger logger, CancellationToken ct = default)
    {
        if (string.Equals(environmentName, "Production", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The staging seed never runs in Production.");
        if (!string.Equals(environmentName, EnvironmentName, StringComparison.OrdinalIgnoreCase)) return false;
        if (await db.Organisations.AnyAsync(o => o.Slug == MarkerSlug, ct)) return true;

        var now = time.GetUtcNow().UtcDateTime;
        var tiers = RankThreshold.Defaults.OrderBy(t => t.MinElo).ToArray();
        var users = new List<User>();
        for (var i = 0; i < Players; i++)
        {
            var handle = $"stg_{Names[i]}";
            var u = new User
            {
                Email = $"{handle}@staging.kultvibe.invalid", Handle = handle, HandleNormalized = handle, City = Cities[i % Cities.Length], MainGame = Game, Games = Game,
                EmailVerifiedAt = now.AddDays(-30), OnboardedAt = now.AddDays(-30), AcceptedTermsAt = now.AddDays(-30), TermsVersion = "staging",
                Source = "staging-seed", CreatedAt = now.AddDays(-30 + i % 20), UpdatedAt = now,
            };
            users.Add(u);
            // Five players per tier, spread inside the tier's band.
            var tier = tiers[i % tiers.Length];
            var top = i % tiers.Length + 1 < tiers.Length ? tiers[i % tiers.Length + 1].MinElo : tier.MinElo + 300;
            var floor = Math.Max(tier.MinElo, 800);
            var elo = floor + (top - floor) * (i / tiers.Length) / 5;
            db.PlayerRatings.Add(new PlayerRating { UserId = u.Id, Game = Game, Elo = elo, Wins = 10 + i % 15, Losses = 5 + i % 9, UpdatedAt = now });
        }
        db.Users.AddRange(users);

        var lagos = new Organisation
        {
            Name = "Staging Lagos Gaming", NameNormalized = "staging lagos gaming", Slug = MarkerSlug, Status = OrganisationStatus.Approved, OwnerUserId = users[0].Id,
            ContactEmail = "lagos@staging.kultvibe.invalid", City = "Lagos", Bio = "Sample organisation for staging.", ReviewedAt = now.AddDays(-20), CreatedAt = now.AddDays(-25), UpdatedAt = now,
        };
        var abuja = new Organisation
        {
            Name = "Staging Abuja Arena", NameNormalized = "staging abuja arena", Slug = "staging-abuja-arena", Status = OrganisationStatus.Pending, OwnerUserId = users[1].Id,
            ContactEmail = "abuja@staging.kultvibe.invalid", City = "Abuja", Bio = "Sample application waiting for review.", CreatedAt = now.AddDays(-2), UpdatedAt = now,
        };
        db.Organisations.AddRange(lagos, abuja);
        db.OrganisationMembers.AddRange(
            new OrganisationMember { OrganisationId = lagos.Id, UserId = users[0].Id, Role = OrgMemberRole.Owner, AddedAt = now.AddDays(-25) },
            new OrganisationMember { OrganisationId = lagos.Id, UserId = users[2].Id, Role = OrgMemberRole.TournamentAdmin, AddedAt = now.AddDays(-20) },
            new OrganisationMember { OrganisationId = abuja.Id, UserId = users[1].Id, Role = OrgMemberRole.Owner, AddedAt = now.AddDays(-2) });

        // 1. Registration open (featured, sample ₦5,000,000 prize), 12 registered.
        var open = Tournament(lagos, users[0], "Staging Founders Cup", now.AddDays(5), now.AddDays(6), TournamentStatus.Open, 32, "Trophy and ₦5,000,000", featured: true);
        Register(db, open, users.Skip(4).Take(12), now.AddDays(-1), checkedIn: false);

        // 2. Live, single elimination, 8 entries, round 1 under way.
        var live = Tournament(lagos, users[0], "Staging Weekend Clash", now.AddHours(-3), now.AddHours(-1), TournamentStatus.InProgress, 8, "₦1,200,000 prize pool");
        live.LiveAt = now.AddHours(-1);
        var liveEntries = Register(db, live, users.Skip(16).Take(8), now.AddDays(-2), checkedIn: true);
        Draw(db, live, liveEntries, now, finishFirst: 2);

        // 3. Completed, double elimination, 8 entries, champion crowned.
        var done = Tournament(lagos, users[0], "Staging Harmattan Invitational", now.AddDays(-9), now.AddDays(-8), TournamentStatus.Completed, 8, "₦750,000 and a trophy");
        done.Format = TournamentFormat.DoubleElimination;
        done.LiveAt = now.AddDays(-8);
        done.CompletedAt = now.AddDays(-8).AddHours(5);
        var doneEntries = Register(db, done, users.Skip(24).Take(8), now.AddDays(-10), checkedIn: true);
        var engine = Draw(db, done, doneEntries, now.AddDays(-8), finishFirst: int.MaxValue);
        done.ChampionEntryId = engine.ChampionEntryId;
        foreach (var (place, entryId) in engine.Placements())
        {
            var entry = doneEntries.Single(e => e.Id == entryId);
            entry.FinalPlace = place;
            if (place == 1) entry.Status = EntryStatus.Champion;
            db.TournamentPlacements.Add(new TournamentPlacement { TournamentId = done.Id, Place = place, UserId = entry.CaptainUserId, AwardedAt = done.CompletedAt!.Value });
        }

        db.Tournaments.AddRange(open, live, done);
        await db.SaveChangesAsync(ct);
        logger.LogInformation("Staging seed: {Players} players, 2 organisations, 3 tournaments", Players);
        return true;
    }

    private static Tournament Tournament(Organisation org, User creator, string title, DateTime deadline, DateTime starts, TournamentStatus status, int capacity, string prize, bool featured = false) => new()
    {
        Title = title, Game = Game, Format = TournamentFormat.SingleElimination, Status = status, Capacity = capacity, RegistrationDeadline = deadline, StartsAt = starts,
        CheckInAt = starts.AddMinutes(-30), OrganisationId = org.Id, CreatedByUserId = creator.Id, PrizeDescription = prize, City = org.City, Platform = "Console",
        Rules = "Staging sample rules: best of one, report within 30 minutes.", IsFeatured = featured, PublishedAt = deadline.AddDays(-7),
    };

    private static List<TournamentEntry> Register(ApplicationDbContext db, Tournament t, IEnumerable<User> players, DateTime at, bool checkedIn)
    {
        var entries = new List<TournamentEntry>();
        foreach (var p in players)
        {
            db.TournamentRegistrations.Add(new TournamentRegistration { TournamentId = t.Id, UserId = p.Id, CreatedAt = at, ReminderSentAt = checkedIn ? at : null });
            entries.Add(new TournamentEntry
            {
                TournamentId = t.Id, UserId = p.Id, CaptainUserId = p.Id, DisplayName = p.Handle!, CreatedAt = at,
                Status = checkedIn ? EntryStatus.CheckedIn : EntryStatus.Registered, CheckedInAt = checkedIn ? at : null,
            });
        }
        t.RegisteredCount = entries.Count;
        db.TournamentEntries.AddRange(entries);
        return entries;
    }

    /// <summary>Draws the bracket by ELO (seed fixed for reproducibility) and plays the first <paramref name="finishFirst"/> matches (side A wins).</summary>
    private static BracketEngine Draw(ApplicationDbContext db, Tournament t, List<TournamentEntry> entries, DateTime now, int finishFirst)
    {
        var ratings = db.ChangeTracker.Entries<PlayerRating>().Select(e => e.Entity).ToDictionary(r => r.UserId, r => r.Elo);
        foreach (var e in entries) e.SeedElo = ratings.GetValueOrDefault(e.CaptainUserId, Elo.StartingRating);
        t.BracketSeed = 20261218;
        var order = Seeding.Order(entries.Select(e => (e.Id, e.SeedElo)), t.BracketSeed.Value);
        for (var i = 0; i < order.Count; i++)
        {
            var e = entries.Single(x => x.Id == order[i]);
            e.Seed = i + 1;
            e.Status = EntryStatus.Active;
        }
        var options = BracketOptions.For(t);
        var matches = BracketGenerator.Generate(t.Id, t.Format, order, options);
        var engine = new BracketEngine(t.Format, options, matches, entries.ToDictionary(e => e.Id, e => e.Seed ?? 0), now);
        engine.Start();
        for (var played = 0; played < finishFirst; played++)
        {
            var next = engine.Matches.Where(m => m.Status == MatchStatus.Ready).OrderBy(m => m.Section).ThenBy(m => m.Round).ThenBy(m => m.Position).FirstOrDefault();
            if (next is null) break;
            engine.Finish(next.Id, next.EntryAId, MatchStatus.Confirmed, 2, 1);
            next.ResultAppliedAt = now;
        }
        foreach (var k in engine.Events.OfType<EntryKnockedOut>())
        {
            var e = entries.Single(x => x.Id == k.EntryId);
            if (e.Status == EntryStatus.Active) e.Status = EntryStatus.Eliminated;
        }
        db.TournamentMatches.AddRange(matches);
        return engine;
    }
}
