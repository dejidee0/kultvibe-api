using FluentValidation;
using KultVibe.Application.Identity;
using KultVibe.Application.Interfaces;
using KultVibe.Application.Services;
using KultVibe.Application.Validators;
using Microsoft.Extensions.DependencyInjection;

namespace KultVibe.Application;

public static class DependencyInjection
{
    public static IServiceCollection AddApplication(this IServiceCollection services)
    {
        services.AddValidatorsFromAssemblyContaining<WaitlistSignupRequestValidator>();
        services.AddScoped<IWaitlistService, WaitlistService>();

        // Identity module
        services.AddScoped<IAuthService, AuthService>();
        services.AddScoped<IOAuthService, OAuthService>();
        services.AddScoped<IPhoneVerificationService, PhoneVerificationService>();

        return services;
    }
}
