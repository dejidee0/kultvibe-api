using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using KultVibe.Api.Tests.Infrastructure;
using KultVibe.Application.Identity;
using KultVibe.Domain.Identity;
using KultVibe.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace KultVibe.Api.Tests.Security;

/// <summary>
/// Clients can never set roles, Founding fields, ELO, balances, verification or admin flags through a
/// request body. Two layers: no request DTO even has such a property (reflection), and attempts to
/// smuggle them in JSON change nothing (integration).
/// </summary>
public class MassAssignmentTests : IClassFixture<KultVibeApiFactory>
{
    private readonly KultVibeApiFactory _f;
    public MassAssignmentTests(KultVibeApiFactory factory) => _f = factory;

    /// <summary>Property names no client-bound DTO may have.</summary>
    private static readonly string[] Forbidden =
    {
        "Role", "Roles", "IsAdmin", "Admin", "IsFoundingMember", "FoundingNumber", "FoundingAssignedAt", "Elo", "Rating", "Ratings",
        "Balance", "Balances", "Wallet", "EmailVerified", "EmailVerifiedAt", "PhoneVerified", "PhoneVerifiedAt", "PasswordHash",
        "UserId", "Id", "IsPrivileged", "TokensValidAfter", "DeletedAt", "ReferralCodeOwner", "MfaEnabled",
    };

    /// <summary>Bodies that legitimately carry one of the names above, each reviewed: who may send it and what the server allows.</summary>
    private static readonly Dictionary<Type, string> AdminOnly = new()
    {
        [typeof(KultVibe.Application.Admin.RoleRequest)] = "POST /api/admin/users/{id}/roles: granting roles is the admin's job",
        [typeof(KultVibe.Application.Compete.OrgMemberRequest)] =
            "POST /api/orgs/{slug}/members: organisation owner only; Role is the organisation role and the server accepts only TournamentAdmin or Caster (never Owner, never a platform role)",
    };

    [Fact]
    public void No_request_body_type_exposes_privileged_fields()
    {
        var bodies = typeof(Program).Assembly.GetTypes()
            .Where(t => typeof(ControllerBase).IsAssignableFrom(t))
            .SelectMany(t => t.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly))
            .SelectMany(m => m.GetParameters())
            .Where(p => p.GetCustomAttribute<FromBodyAttribute>() is not null || p.GetCustomAttribute<FromQueryAttribute>() is not null)
            .Select(p => p.ParameterType)
            .Where(t => t.IsClass && t != typeof(string))
            .Distinct().ToList();
        Assert.NotEmpty(bodies);

        var offenders = bodies.Where(t => !AdminOnly.ContainsKey(t))
            .SelectMany(t => t.GetProperties().Where(p => p.CanWrite && Forbidden.Contains(p.Name, StringComparer.OrdinalIgnoreCase)).Select(p => $"{t.Name}.{p.Name}"))
            .ToList();
        Assert.True(offenders.Count == 0, "Privileged fields on request DTOs:\n" + string.Join("\n", offenders));
    }

    [Fact]
    public async Task Smuggled_fields_in_register_and_profile_updates_change_nothing()
    {
        var email = AuthHelpers.NewEmail();
        var client = _f.CreateHttpsClient();
        var smuggled = new
        {
            email, password = AuthHelpers.Password, acceptTerms = true,
            roles = new[] { "Admin" }, role = "Admin", isAdmin = true, isFoundingMember = true, foundingNumber = 1, elo = 3000,
            balance = 1_000_000, emailVerified = true, emailVerifiedAt = DateTime.UtcNow, phoneVerified = true, id = Guid.Empty,
        };
        Assert.Equal(HttpStatusCode.Accepted, (await client.RegisterAsync(email, extra: smuggled)).StatusCode);

        using (var scope = _f.Services.CreateScope())
        {
            var user = await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Users.AsNoTracking().SingleAsync(u => u.Email == email);
            Assert.Empty(user.Roles);
            Assert.False(user.IsEmailVerified);
            Assert.Null(user.FoundingNumber);
        }

        var code = _f.AuthEmail.LatestCode(email)!;
        var session = await (await client.PostAsJsonAsync("/api/auth/verify-otp", new { email, code })).BodyAsync<AuthResponse>();
        var token = session.Data!.AccessToken;
        var patch = await client.SendWithTokenAsync(HttpMethod.Patch, "/api/users/me", token, new
        {
            handle = Phase2Helpers.NewHandle(), completeOnboarding = true,
            roles = new[] { "Admin" }, isAdmin = true, isFoundingMember = true, foundingNumber = 7, elo = 2500, balance = 5, phoneVerified = true, deletedAt = (DateTime?)null,
        });
        Assert.Equal(HttpStatusCode.OK, patch.StatusCode);
        var me = (await patch.BodyAsync<UserDto>()).Data!;
        Assert.Empty(me.Roles);
        Assert.False(me.PhoneVerified);
        Assert.NotEqual(7, me.FoundingNumber);

        // Admin endpoints are still closed to this account.
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetWithTokenAsync("/api/admin/users", token)).StatusCode);
        using var scope2 = _f.Services.CreateScope();
        var rating = await scope2.ServiceProvider.GetRequiredService<ApplicationDbContext>().PlayerRatings.AsNoTracking().Where(r => r.UserId == me.Id).ToListAsync();
        Assert.All(rating, r => Assert.NotEqual(2500, r.Elo));
    }

    [Fact]
    public async Task Account_type_cannot_be_changed_after_onboarding()
    {
        var player = await _f.CreatePlayerAsync();
        var change = await _f.Send(HttpMethod.Patch, "/api/users/me", player.Token, new { userType = "Brand", companyName = "Acme" });
        Assert.Equal(HttpStatusCode.BadRequest, change.StatusCode);
        Assert.Contains(AuthService.AccountTypeLockedMessage, (await change.BodyAsync<object>()).Errors!);
        // Re-sending the same type is harmless.
        Assert.Equal(HttpStatusCode.OK, (await _f.Send(HttpMethod.Patch, "/api/users/me", player.Token, new { userType = "Gamer" })).StatusCode);
    }
}
