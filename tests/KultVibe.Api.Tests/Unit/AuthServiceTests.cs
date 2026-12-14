using KultVibe.Api.Tests.Infrastructure;
using KultVibe.Application.Identity;
using KultVibe.Domain.Exceptions;
using KultVibe.Domain.Identity;
using KultVibe.Infrastructure.Identity;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace KultVibe.Api.Tests.Unit;

/// <summary>OTP and refresh-token rotation rules, with an in-memory repository and a controllable clock.</summary>
public class AuthServiceTests
{
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero));
    private readonly InMemoryIdentityRepository _repo = new();
    private readonly FakeAuthEmailSender _email = new();
    private readonly SecretGenerator _secrets;
    private readonly AuthService _auth;

    public AuthServiceTests()
    {
        var keys = new JwtKeyMaterial(
            Options.Create(new JwtOptions { Secret = KultVibeApiFactory.TestJwtSecret }),
            Options.Create(new AccountFeatures { AccountsOpen = true }),
            NullLogger<JwtKeyMaterial>.Instance);
        _secrets = new SecretGenerator(keys);
        _auth = new AuthService(_repo, new PasswordService(),
            new AccessTokenIssuer(Options.Create(new JwtOptions { Secret = KultVibeApiFactory.TestJwtSecret }), keys, _clock),
            _secrets, new InMemoryAttemptThrottle(_clock), _email, _clock, NullLogger<AuthService>.Instance,
            new RegisterRequestValidator(), new VerifyOtpRequestValidator(), new ResendOtpRequestValidator(),
            new LoginRequestValidator(), new ForgotPasswordRequestValidator(), new ResetPasswordRequestValidator(),
            new UpdateProfileRequestValidator(), new NoopAccountLifecycle());
    }

    private async Task<(string Email, string Code)> RegisterAsync()
    {
        var email = AuthHelpers.NewEmail();
        await _auth.RegisterAsync(new RegisterRequest { Email = email, Password = AuthHelpers.Password, AcceptTerms = true }, "1.1.1.1");
        return (email, _email.LatestCode(email)!);
    }

    // ---- OTP ----

    [Fact]
    public void Otp_codes_are_six_digits_and_hashes_are_bound_to_user_and_purpose()
    {
        var codes = Enumerable.Range(0, 200).Select(_ => _secrets.NewOtp()).ToList();
        Assert.All(codes, c => Assert.Matches("^[0-9]{6}$", c));
        Assert.True(codes.Distinct().Count() > 150);

        var user = Guid.NewGuid();
        var hash = _secrets.HashOtp("123456", user, OtpPurpose.VerifyEmail);
        Assert.Equal(hash, _secrets.HashOtp("123456", user, OtpPurpose.VerifyEmail));
        Assert.NotEqual(hash, _secrets.HashOtp("123456", Guid.NewGuid(), OtpPurpose.VerifyEmail));
        Assert.NotEqual(hash, _secrets.HashOtp("123456", user, OtpPurpose.ResetPassword));
        Assert.DoesNotContain("123456", hash);
    }

    [Fact]
    public async Task Otp_is_stored_hashed_never_in_plain_text()
    {
        var (_, code) = await RegisterAsync();
        var stored = Assert.Single(_repo.Otps);
        Assert.NotEqual(code, stored.CodeHash);
        Assert.Equal(_clock.GetUtcNow().UtcDateTime + TimeSpan.FromMinutes(10), stored.ExpiresAt);
    }

    [Fact]
    public async Task Otp_verifies_once_then_is_consumed()
    {
        var (email, code) = await RegisterAsync();
        var session = await _auth.VerifyEmailAsync(new VerifyOtpRequest { Email = email, Code = code }, null);
        Assert.True(session.Response.User.EmailVerified);
        Assert.NotNull(_repo.Otps.Single().ConsumedAt);
        await Assert.ThrowsAsync<ValidationException>(() => _auth.VerifyEmailAsync(new VerifyOtpRequest { Email = email, Code = code }, null));
    }

    [Fact]
    public async Task Otp_allows_five_attempts()
    {
        var (email, code) = await RegisterAsync();
        var wrong = code == "000000" ? "999999" : "000000";
        for (var i = 0; i < OtpCode.MaxAttempts; i++)
            await Assert.ThrowsAsync<ValidationException>(() => _auth.VerifyEmailAsync(new VerifyOtpRequest { Email = email, Code = wrong }, null));
        Assert.Equal(OtpCode.MaxAttempts, _repo.Otps.Single().Attempts);
        await Assert.ThrowsAsync<ValidationException>(() => _auth.VerifyEmailAsync(new VerifyOtpRequest { Email = email, Code = code }, null));
    }

    [Fact]
    public async Task Otp_expires_after_ten_minutes()
    {
        var (email, code) = await RegisterAsync();
        _clock.Advance(TimeSpan.FromMinutes(9) + TimeSpan.FromSeconds(59));
        Assert.True(_repo.Otps.Single().IsUsable(_clock.GetUtcNow().UtcDateTime));
        _clock.Advance(TimeSpan.FromSeconds(1));
        await Assert.ThrowsAsync<ValidationException>(() => _auth.VerifyEmailAsync(new VerifyOtpRequest { Email = email, Code = code }, null));
    }

    [Fact]
    public async Task A_new_code_invalidates_the_previous_one()
    {
        var (email, first) = await RegisterAsync();
        _clock.Advance(TimeSpan.FromSeconds(61));
        await _auth.ResendVerificationAsync(new ResendOtpRequest { Email = email });
        var second = _email.LatestCode(email)!;
        Assert.Equal(2, _repo.Otps.Count);
        Assert.NotNull(_repo.Otps.OrderBy(o => o.CreatedAt).First().ConsumedAt);
        if (first != second)
            await Assert.ThrowsAsync<ValidationException>(() => _auth.VerifyEmailAsync(new VerifyOtpRequest { Email = email, Code = first }, null));
        await _auth.VerifyEmailAsync(new VerifyOtpRequest { Email = email, Code = second }, null);
    }

    [Fact]
    public async Task At_most_five_codes_per_hour_per_email()
    {
        var (email, _) = await RegisterAsync();
        for (var i = 0; i < 8; i++)
        {
            _clock.Advance(TimeSpan.FromSeconds(61));
            await _auth.ResendVerificationAsync(new ResendOtpRequest { Email = email });
        }
        Assert.Equal(5, _email.Count(email));
    }

    // ---- refresh token rotation ----

    [Fact]
    public async Task Refresh_rotates_within_the_family_and_marks_the_old_token()
    {
        var (email, code) = await RegisterAsync();
        var first = await _auth.VerifyEmailAsync(new VerifyOtpRequest { Email = email, Code = code }, null);
        var second = await _auth.RefreshAsync(first.RefreshToken, null);

        Assert.NotEqual(first.RefreshToken, second.RefreshToken);
        var old = _repo.Tokens.Single(t => t.TokenHash == _secrets.HashToken(first.RefreshToken));
        var current = _repo.Tokens.Single(t => t.TokenHash == _secrets.HashToken(second.RefreshToken));
        Assert.Equal("rotated", old.RevokedReason);
        Assert.Equal(current.Id, old.ReplacedByTokenId);
        Assert.Equal(old.FamilyId, current.FamilyId);
        Assert.Null(current.RevokedAt);
        Assert.DoesNotContain(_repo.Tokens, t => t.TokenHash == first.RefreshToken);
    }

    [Fact]
    public async Task Reusing_a_rotated_token_revokes_every_token_in_the_family()
    {
        var (email, code) = await RegisterAsync();
        var first = await _auth.VerifyEmailAsync(new VerifyOtpRequest { Email = email, Code = code }, null);
        var second = await _auth.RefreshAsync(first.RefreshToken, null);

        await Assert.ThrowsAsync<UnauthorizedException>(() => _auth.RefreshAsync(first.RefreshToken, null));
        Assert.All(_repo.Tokens, t => Assert.NotNull(t.RevokedAt));
        await Assert.ThrowsAsync<UnauthorizedException>(() => _auth.RefreshAsync(second.RefreshToken, null));
    }

    [Fact]
    public async Task Reuse_in_one_family_does_not_touch_another_session()
    {
        var (email, code) = await RegisterAsync();
        var phone = await _auth.VerifyEmailAsync(new VerifyOtpRequest { Email = email, Code = code }, null);
        var laptop = await _auth.LoginAsync(new LoginRequest { Email = email, Password = AuthHelpers.Password }, null);

        await _auth.RefreshAsync(phone.RefreshToken, null);
        await Assert.ThrowsAsync<UnauthorizedException>(() => _auth.RefreshAsync(phone.RefreshToken, null));

        var stillOk = await _auth.RefreshAsync(laptop.RefreshToken, null);
        Assert.False(string.IsNullOrEmpty(stillOk.Response.AccessToken));
    }

    [Fact]
    public async Task Expired_and_unknown_refresh_tokens_are_rejected()
    {
        var (email, code) = await RegisterAsync();
        var session = await _auth.VerifyEmailAsync(new VerifyOtpRequest { Email = email, Code = code }, null);
        await Assert.ThrowsAsync<UnauthorizedException>(() => _auth.RefreshAsync("not-a-token", null));
        await Assert.ThrowsAsync<UnauthorizedException>(() => _auth.RefreshAsync(null, null));
        _clock.Advance(RefreshToken.Lifetime + TimeSpan.FromSeconds(1));
        await Assert.ThrowsAsync<UnauthorizedException>(() => _auth.RefreshAsync(session.RefreshToken, null));
    }

    [Fact]
    public async Task Concurrent_rotation_is_treated_as_reuse()
    {
        var (email, code) = await RegisterAsync();
        var session = await _auth.VerifyEmailAsync(new VerifyOtpRequest { Email = email, Code = code }, null);
        _repo.SimulateConcurrentRotation = true;
        await Assert.ThrowsAsync<UnauthorizedException>(() => _auth.RefreshAsync(session.RefreshToken, null));
        Assert.All(_repo.Tokens, t => Assert.NotNull(t.RevokedAt));
    }

    [Fact]
    public async Task Logout_revokes_the_family()
    {
        var (email, code) = await RegisterAsync();
        var session = await _auth.VerifyEmailAsync(new VerifyOtpRequest { Email = email, Code = code }, null);
        await _auth.LogoutAsync(session.RefreshToken);
        await Assert.ThrowsAsync<UnauthorizedException>(() => _auth.RefreshAsync(session.RefreshToken, null));
    }

    [Theory]
    [InlineData("/dashboard", "/dashboard")]
    [InlineData("/onboarding?step=2", "/onboarding?step=2")]
    [InlineData("//evil.example", "/dashboard")]
    [InlineData("https://evil.example", "/dashboard")]
    [InlineData("/\\evil.example", "/dashboard")]
    [InlineData(null, "/dashboard")]
    public void Oauth_return_to_only_allows_same_site_paths(string? input, string expected)
        => Assert.Equal(expected, OAuthService.SafeReturnTo(input));

    [Fact]
    public void Pkce_challenge_is_unpadded_base64url_sha256_of_the_verifier()
    {
        const string verifier = "a-verifier-made-of-url-safe-characters_0123456789";
        var expected = Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(verifier)))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var challenge = OAuthService.CodeChallenge(verifier);
        Assert.Equal(expected, challenge);
        Assert.Equal(43, challenge.Length);
        Assert.DoesNotContain('=', challenge);
    }
}

/// <summary>Minimal in-memory IIdentityRepository for unit tests.</summary>
internal sealed class InMemoryIdentityRepository : IIdentityRepository
{
    public List<User> Users { get; } = new();
    public List<OtpCode> Otps { get; } = new();
    public List<RefreshToken> Tokens { get; } = new();
    public List<ExternalLogin> Logins { get; } = new();
    public List<OAuthFlow> Flows { get; } = new();
    public bool SimulateConcurrentRotation { get; set; }

    public Task<User?> FindUserByEmailAsync(string e, CancellationToken ct = default) => Task.FromResult(Users.FirstOrDefault(u => u.Email == e));
    public Task<User?> FindUserByIdAsync(Guid id, CancellationToken ct = default) => Task.FromResult(Users.FirstOrDefault(u => u.Id == id));
    public Task<bool> HandleTakenAsync(string h, Guid? except, CancellationToken ct = default) => Task.FromResult(Users.Any(u => u.HandleNormalized == h && u.Id != except));
    public Task<bool> AnyAdminAsync(CancellationToken ct = default) => Task.FromResult(Users.Any(u => u.HasRole(Role.Admin)));
    public Task<bool> PhoneTakenAsync(string phone234, string phoneIndex, Guid exceptUserId, CancellationToken ct = default)
        => Task.FromResult(Users.Any(u => (u.PhoneHash == phoneIndex || u.Phone == phone234) && u.Id != exceptUserId && u.DeletedAt == null));
    public void AddUser(User user) => Users.Add(user);
    public void AddOtp(OtpCode code) => Otps.Add(code);
    public Task<OtpCode?> FindLatestOtpAsync(Guid userId, OtpPurpose p, CancellationToken ct = default)
        => Task.FromResult(Otps.Where(o => o.UserId == userId && o.Purpose == p).OrderByDescending(o => o.CreatedAt).ThenByDescending(o => Otps.IndexOf(o)).FirstOrDefault());
    public Task InvalidateOtpsAsync(Guid userId, OtpPurpose p, DateTime now, CancellationToken ct = default)
    {
        foreach (var o in Otps.Where(o => o.UserId == userId && o.Purpose == p && o.ConsumedAt == null)) o.ConsumedAt = now;
        return Task.CompletedTask;
    }
    public void AddRefreshToken(RefreshToken token) => Tokens.Add(token);
    public Task<RefreshToken?> FindRefreshTokenAsync(string hash, CancellationToken ct = default) => Task.FromResult(Tokens.FirstOrDefault(t => t.TokenHash == hash));
    public Task RevokeFamilyAsync(Guid familyId, string reason, DateTime now, CancellationToken ct = default)
    {
        foreach (var t in Tokens.Where(t => t.FamilyId == familyId && t.RevokedAt == null)) { t.RevokedAt = now; t.RevokedReason = reason; }
        return Task.CompletedTask;
    }
    public Task RevokeAllForUserAsync(Guid userId, string reason, DateTime now, CancellationToken ct = default)
    {
        foreach (var t in Tokens.Where(t => t.UserId == userId && t.RevokedAt == null)) { t.RevokedAt = now; t.RevokedReason = reason; }
        return Task.CompletedTask;
    }
    public Task<ExternalLogin?> FindExternalLoginAsync(ExternalProvider p, string key, string id, CancellationToken ct = default) => Task.FromResult(Logins.FirstOrDefault(l => l.Provider == p && (l.ProviderUserId == key || l.ProviderUserId == id)));
    public void AddExternalLogin(ExternalLogin login) => Logins.Add(login);
    public void AddOAuthFlow(OAuthFlow flow) => Flows.Add(flow);
    public Task<OAuthFlow?> FindOAuthFlowByStateAsync(string h, CancellationToken ct = default) => Task.FromResult(Flows.FirstOrDefault(f => f.StateHash == h));
    public Task<OAuthFlow?> FindOAuthFlowByExchangeCodeAsync(string h, CancellationToken ct = default) => Task.FromResult(Flows.FirstOrDefault(f => f.ExchangeCodeHash == h));

    public List<UserMfa> Mfa { get; } = new();
    public List<MfaRecoveryCode> RecoveryCodes { get; } = new();
    public Task<UserMfa?> FindMfaAsync(Guid userId, CancellationToken ct = default) => Task.FromResult(Mfa.FirstOrDefault(m => m.UserId == userId));
    public void AddMfa(UserMfa mfa) => Mfa.Add(mfa);
    public Task<int> CountUnusedRecoveryCodesAsync(Guid userId, CancellationToken ct = default) => Task.FromResult(RecoveryCodes.Count(c => c.UserId == userId && c.UsedAt == null));
    public Task<MfaRecoveryCode?> FindUnusedRecoveryCodeAsync(Guid userId, string hash, CancellationToken ct = default)
        => Task.FromResult(RecoveryCodes.FirstOrDefault(c => c.UserId == userId && c.CodeHash == hash && c.UsedAt == null));
    public Task DeleteRecoveryCodesAsync(Guid userId, CancellationToken ct = default) { RecoveryCodes.RemoveAll(c => c.UserId == userId); return Task.CompletedTask; }
    public void AddRecoveryCode(MfaRecoveryCode code) => RecoveryCodes.Add(code);

    public Task SaveChangesAsync(CancellationToken ct = default)
    {
        if (SimulateConcurrentRotation && Tokens.Any(t => t.RevokedReason == "rotated"))
        {
            // Another request won: undo our rotation like the database would, then report the conflict.
            SimulateConcurrentRotation = false;
            foreach (var t in Tokens.Where(t => t.RevokedReason == "rotated")) { t.RevokedAt = null; t.RevokedReason = null; t.ReplacedByTokenId = null; }
            throw new RefreshTokenConcurrencyException();
        }
        return Task.CompletedTask;
    }
}

/// <summary>Founding and referral bookkeeping needs the database; covered by the integration tests.</summary>
public sealed class NoopAccountLifecycle : KultVibe.Application.Admin.IAccountLifecycle
{
    public Task ApplySignupRefAsync(User user, string? referralCode, string? source, CancellationToken ct = default) => Task.CompletedTask;
    public Task OnVerifiedAsync(Guid userId, CancellationToken ct = default) => Task.CompletedTask;
}
