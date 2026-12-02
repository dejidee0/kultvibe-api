using KultVibe.Application.Identity;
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
        services.Configure<OAuthOptions>(configuration.GetSection(OAuthOptions.SectionName));
        services.AddSingleton<JwtKeyMaterial>();
        services.AddSingleton<IAccessTokenIssuer, AccessTokenIssuer>();
        services.AddSingleton<IPasswordService, PasswordService>();
        services.AddSingleton<ISecretGenerator, SecretGenerator>();
        services.AddSingleton<IAttemptThrottle, InMemoryAttemptThrottle>();
        services.AddScoped<IIdentityRepository, IdentityRepository>();
        services.AddHttpClient<IAuthEmailSender, BrevoAuthEmailSender>();
        services.AddHttpClient<GoogleOAuthClient>(c => c.Timeout = TimeSpan.FromSeconds(15));
        services.AddHttpClient<DiscordOAuthClient>(c => c.Timeout = TimeSpan.FromSeconds(15));
        services.AddScoped<IOAuthProviderClient>(sp => sp.GetRequiredService<GoogleOAuthClient>());
        services.AddScoped<IOAuthProviderClient>(sp => sp.GetRequiredService<DiscordOAuthClient>());

        return services;
    }
}
