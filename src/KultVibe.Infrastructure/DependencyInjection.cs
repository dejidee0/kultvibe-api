using KultVibe.Application.Admin;
using KultVibe.Application.Common;
using KultVibe.Application.Compete;
using KultVibe.Application.Identity;
using KultVibe.Application.Profiles;
using KultVibe.Domain.Compete;
using KultVibe.Infrastructure.Admin;
using KultVibe.Infrastructure.Common;
using KultVibe.Infrastructure.Compete;
using KultVibe.Infrastructure.Compete.Engine;
using KultVibe.Infrastructure.ExternalServices.Sms;
using KultVibe.Infrastructure.Profiles;
using KultVibe.Application.Interfaces;
using KultVibe.Infrastructure.Identity;
using KultVibe.Infrastructure.ExternalServices.Email;
using KultVibe.Infrastructure.Persistence;
using KultVibe.Infrastructure.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace KultVibe.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddInfrastructure(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddDbContext<ApplicationDbContext>(options =>
            options.UseSqlServer(
                configuration.GetConnectionString("DefaultConnection"),
                sql => sql.EnableRetryOnFailure(3)));

        services.AddScoped<IWaitlistRepository, WaitlistRepository>();

        services.Configure<BrevoOptions>(configuration.GetSection(BrevoOptions.SectionName));
        services.AddHttpClient<IEmailService, BrevoEmailService>();

        // Identity module
        services.AddSingleton(TimeProvider.System);
        services.Configure<JwtOptions>(configuration.GetSection(JwtOptions.SectionName));
        services.Configure<AccountFeatures>(configuration.GetSection(AccountFeatures.SectionName));
        services.Configure<AccountsOptions>(configuration.GetSection(AccountsOptions.SectionName));
        services.AddMemoryCache();
        services.AddScoped<IAccountsAccess, AccountsAccess>();
        services.Configure<OAuthOptions>(configuration.GetSection(OAuthOptions.SectionName));
        services.AddSingleton<JwtKeyMaterial>();
        services.AddSingleton<IAccessTokenIssuer, AccessTokenIssuer>();
        services.AddSingleton<IPasswordService, PasswordService>();
        services.AddSingleton<ISecretGenerator, SecretGenerator>();
        services.AddSingleton<IAttemptThrottle, InMemoryAttemptThrottle>();
        services.AddScoped<IIdentityRepository, IdentityRepository>();
        services.AddSingleton<IFieldProtector, DataProtectionFieldProtector>();
        services.AddScoped<IMfaService, MfaService>();
        services.AddScoped<ISessionCutoff, SessionCutoff>();
        services.Configure<LockoutOptions>(configuration.GetSection(LockoutOptions.SectionName));
        services.AddSingleton<ILoginLockout, InMemoryLoginLockout>();
        services.Configure<TurnstileOptions>(configuration.GetSection(TurnstileOptions.SectionName));
        services.AddHttpClient<ITurnstileVerifier, CloudflareTurnstileVerifier>(c => c.Timeout = TimeSpan.FromSeconds(10));
        services.AddHttpClient<IAuthEmailSender, BrevoAuthEmailSender>();
        services.AddHttpClient<GoogleOAuthClient>(c => c.Timeout = TimeSpan.FromSeconds(15));
        services.AddHttpClient<DiscordOAuthClient>(c => c.Timeout = TimeSpan.FromSeconds(15));
        services.AddScoped<IOAuthProviderClient>(sp => sp.GetRequiredService<GoogleOAuthClient>());
        services.AddScoped<IOAuthProviderClient>(sp => sp.GetRequiredService<DiscordOAuthClient>());

        // Profiles, Compete, Notifications, Admin and AI modules (Phase 2, Prompt 3)
        services.AddScoped<IDomainEvents, DomainEvents>();
        services.AddScoped<IAuditTrail, AuditTrail>();
        services.AddHttpClient<INotificationEmailSender, BrevoNotificationEmailSender>();
        services.AddScoped<INotificationService, NotificationService>();
        services.AddScoped<IAchievementService, AchievementService>();
        services.AddScoped<IDomainEventHandler<AchievementUnlocked>, AchievementUnlockedHandler>();
        services.AddScoped<IAccountLifecycle, AccountLifecycle>();
        services.AddScoped<IReferralService, ReferralService>();
        services.AddScoped<IRankService, RankService>();
        services.AddScoped<ILeaderboardService, LeaderboardService>();
        services.AddScoped<IMatchService, MatchService>();
        services.AddScoped<ITournamentService, TournamentService>();
        services.AddScoped<IDomainEventHandler<MatchConfirmed>, MatchConfirmedHandler>();
        services.AddScoped<ITeamService, TeamService>();
        services.AddScoped<IProfileService, ProfileService>();
        services.AddScoped<ISearchService, SearchService>();
        services.AddScoped<IAccountDataService, AccountDataService>();
        services.Configure<CloudinaryOptions>(configuration.GetSection(CloudinaryOptions.SectionName));
        services.AddHttpClient<IAvatarService, CloudinaryAvatarService>(c => c.Timeout = TimeSpan.FromSeconds(15));
        services.AddHttpClient<ISponsorLogoService, CloudinarySponsorLogoService>(c => c.Timeout = TimeSpan.FromSeconds(15));
        // Tournament engine (Prompt 6): lifecycle, brackets, match flow, disputes, organisations, referees.
        services.AddCompeteEngine();
        services.AddScoped<IAdminService, AdminService>();
        services.AddScoped<IAiBudgetGuard, AiBudgetGuard>();
        services.AddScoped<KultVibe.Infrastructure.Admin.SecuritySettingsService>();
        services.AddScoped<KultVibe.Application.Admin.ISecuritySettings>(sp => sp.GetRequiredService<KultVibe.Infrastructure.Admin.SecuritySettingsService>());
        services.AddScoped<KultVibe.Application.Admin.IDisplayThresholds, KultVibe.Infrastructure.Admin.DisplayThresholdsService>();
        services.AddScoped<KultVibe.Application.Admin.ISmsBudget, KultVibe.Infrastructure.Admin.SmsBudget>();
        services.AddSingleton<ISecurityAlerts, KultVibe.Infrastructure.Admin.SecurityAlerts>();

        // SMS (Termii). Without an API key, base URL and sender ID nothing is ever sent.
        services.Configure<TermiiOptions>(configuration.GetSection(TermiiOptions.SectionName));
        var termii = configuration.GetSection(TermiiOptions.SectionName).Get<TermiiOptions>() ?? new TermiiOptions();
        if (termii.IsConfigured) services.AddHttpClient<ISmsSender, TermiiSmsSender>();
        else services.AddSingleton<ISmsSender, DisabledSmsSender>();
        services.AddScoped<ITermiiWebhookHandler, TermiiWebhookHandler>();

        return services;
    }
}
