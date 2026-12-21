using KultVibe.Application.Compete;
using KultVibe.Application.Profiles;
using KultVibe.Domain.Compete;
using KultVibe.Infrastructure.Compete.Engine;
using KultVibe.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace KultVibe.Infrastructure.Compete.Engine
{
    /// <summary>Server-side checks for every SignalR group join (C). The hub never trusts the client.</summary>
    public sealed class RealtimeAccess
    {
        private readonly ApplicationDbContext _db;
        private readonly CompeteAccess _access;

        public RealtimeAccess(ApplicationDbContext db, CompeteAccess access)
        {
            _db = db; _access = access;
        }

        /// <summary>Public tournaments (anything but Draft); drafts only for the people running them.</summary>
        public async Task<bool> CanJoinTournamentAsync(Guid userId, Guid tournamentId, CancellationToken ct)
        {
            var t = await _db.Tournaments.AsNoTracking().FirstOrDefaultAsync(x => x.Id == tournamentId, ct);
            if (t is null) return false;
            return t.Status != TournamentStatus.Draft || await _access.CanManageAsync(t, userId, ct);
        }

        /// <summary>The two sides' players, the people running the tournament, the assigned referee and admins.</summary>
        public async Task<bool> CanJoinMatchAsync(Guid userId, Guid matchId, CancellationToken ct)
        {
            var m = await _db.TournamentMatches.AsNoTracking().FirstOrDefaultAsync(x => x.Id == matchId, ct);
            if (m is null) return false;
            var ids = new[] { m.EntryAId, m.EntryBId }.Where(e => e is not null).Select(e => e!.Value).ToArray();
            if ((await EngineQueries.PlayersAsync(_db, ids, ct)).Values.Any(p => p.Contains(userId))) return true;
            if (await _db.Disputes.AnyAsync(d => d.MatchId == m.Id && d.ClaimedByUserId == userId, ct)) return true;
            var t = await _db.Tournaments.AsNoTracking().FirstAsync(x => x.Id == m.TournamentId, ct);
            return await _access.CanManageAsync(t, userId, ct);
        }

        /// <summary>Referees (by database role) and admins; the hub also requires the Referee policy (fresh MFA).</summary>
        public Task<bool> CanJoinRefereesAsync(Guid userId, CancellationToken ct) => _access.IsRefereeAsync(userId, ct);

        /// <summary>Referees whose scope covers the dispute and who are not conflicted, and admins.</summary>
        public async Task<bool> CanJoinDisputeAsync(Guid userId, Guid disputeId, CancellationToken ct)
        {
            var d = await _db.Disputes.AsNoTracking().FirstOrDefaultAsync(x => x.Id == disputeId, ct);
            if (d is null || !await _access.IsRefereeAsync(userId, ct)) return false;
            if (!await _access.RefereeCoversAsync(userId, d.OrganisationId, ct)) return false;
            var m = await _db.TournamentMatches.AsNoTracking().FirstAsync(x => x.Id == d.MatchId, ct);
            return await _access.IsAdminAsync(userId, ct) || !await _access.RefereeConflictAsync(userId, m, ct);
        }
    }

    public static class CompeteEngineModule
    {
        /// <summary>Tournament engine services (Prompt 6). The clock's hosted service is registered by the API.</summary>
        public static IServiceCollection AddCompeteEngine(this IServiceCollection services)
        {
            services.AddSingleton<EngineEventQueue>();
            services.AddScoped<EngineEventPublisher>();
            services.AddScoped<CompeteAccess>();
            services.AddScoped<RealtimeAccess>();
            services.AddSingleton<IFormatFlags, FormatFlags>();
            services.AddScoped<IPayoutService, NoOpPayoutService>();
            services.AddScoped<ITournamentEngine, TournamentEngineService>();
            services.AddScoped<IMatchFlowService, MatchFlowService>();
            services.AddScoped<IDisputeService, DisputeService>();
            services.AddScoped<IRefereeAdminService, RefereeAdminService>();
            services.AddHttpClient<IOrganisationService, OrganisationService>(c => c.Timeout = TimeSpan.FromSeconds(15));
            services.AddHttpClient<IEvidenceStore, CloudinaryEvidenceStore>(c => c.Timeout = TimeSpan.FromSeconds(15));
            services.AddScoped<TournamentClock>();
            services.AddScoped<TournamentEventHandlers>();
            services.AddScoped<KultVibe.Application.Common.IDomainEventHandler<TournamentStageChanged>>(sp => sp.GetRequiredService<TournamentEventHandlers>());
            services.AddScoped<KultVibe.Application.Common.IDomainEventHandler<CheckInOpened>>(sp => sp.GetRequiredService<TournamentEventHandlers>());
            services.AddScoped<KultVibe.Application.Common.IDomainEventHandler<BracketUpdated>>(sp => sp.GetRequiredService<TournamentEventHandlers>());
            services.AddScoped<KultVibe.Application.Common.IDomainEventHandler<TournamentMatchReady>>(sp => sp.GetRequiredService<TournamentEventHandlers>());
            services.AddScoped<KultVibe.Application.Common.IDomainEventHandler<MatchResultSubmitted>>(sp => sp.GetRequiredService<TournamentEventHandlers>());
            services.AddScoped<KultVibe.Application.Common.IDomainEventHandler<MatchAutoConfirmed>>(sp => sp.GetRequiredService<TournamentEventHandlers>());
            services.AddScoped<KultVibe.Application.Common.IDomainEventHandler<DisputeOpened>>(sp => sp.GetRequiredService<TournamentEventHandlers>());
            services.AddScoped<KultVibe.Application.Common.IDomainEventHandler<DisputeResolved>>(sp => sp.GetRequiredService<TournamentEventHandlers>());
            services.AddScoped<KultVibe.Application.Common.IDomainEventHandler<WalkoverAwarded>>(sp => sp.GetRequiredService<TournamentEventHandlers>());
            services.AddScoped<KultVibe.Application.Common.IDomainEventHandler<EntryEliminated>>(sp => sp.GetRequiredService<TournamentEventHandlers>());
            services.AddScoped<KultVibe.Application.Common.IDomainEventHandler<TournamentChampion>>(sp => sp.GetRequiredService<TournamentEventHandlers>());
            services.AddScoped<KultVibe.Application.Common.IDomainEventHandler<NoShowDetected>>(sp => sp.GetRequiredService<TournamentEventHandlers>());
            services.AddScoped<KultVibe.Application.Common.IDomainEventHandler<DisputeSlaWarning>>(sp => sp.GetRequiredService<TournamentEventHandlers>());
            services.AddScoped<KultVibe.Application.Common.IDomainEventHandler<DisputeSlaMissed>>(sp => sp.GetRequiredService<TournamentEventHandlers>());
            return services;
        }
    }
}
