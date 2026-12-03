using KultVibe.Domain.Identity;

namespace KultVibe.Application.Identity;

/// <summary>Persistence for the Identity module. Only Identity code uses these tables.</summary>
public interface IIdentityRepository
{
    Task<User?> FindUserByEmailAsync(string normalizedEmail, CancellationToken ct = default);
    Task<User?> FindUserByIdAsync(Guid id, CancellationToken ct = default);
    Task<bool> HandleTakenAsync(string handleNormalized, Guid? exceptUserId, CancellationToken ct = default);
    Task<bool> AnyAdminAsync(CancellationToken ct = default);
    /// <summary>Whether another live account already verified this number.</summary>
    Task<bool> PhoneTakenAsync(string phone234, Guid exceptUserId, CancellationToken ct = default);
    void AddUser(User user);

    void AddOtp(OtpCode code);
    Task<OtpCode?> FindLatestOtpAsync(Guid userId, OtpPurpose purpose, CancellationToken ct = default);
    /// <summary>Marks every unconsumed code of this purpose as consumed (a new one replaces them).</summary>
    Task InvalidateOtpsAsync(Guid userId, OtpPurpose purpose, DateTime now, CancellationToken ct = default);

    void AddRefreshToken(RefreshToken token);
    Task<RefreshToken?> FindRefreshTokenAsync(string tokenHash, CancellationToken ct = default);
    Task RevokeFamilyAsync(Guid familyId, string reason, DateTime now, CancellationToken ct = default);
    Task RevokeAllForUserAsync(Guid userId, string reason, DateTime now, CancellationToken ct = default);

    Task<ExternalLogin?> FindExternalLoginAsync(ExternalProvider provider, string providerUserId, CancellationToken ct = default);
    void AddExternalLogin(ExternalLogin login);

    void AddOAuthFlow(OAuthFlow flow);
    Task<OAuthFlow?> FindOAuthFlowByStateAsync(string stateHash, CancellationToken ct = default);
    Task<OAuthFlow?> FindOAuthFlowByExchangeCodeAsync(string exchangeCodeHash, CancellationToken ct = default);

    /// <summary>Saves; a unique-index race on email or handle surfaces as ConflictException.</summary>
    Task SaveChangesAsync(CancellationToken ct = default);
}

public interface IPasswordService
{
    string Hash(User user, string password);
    /// <returns>Whether it matched, and whether the stored hash should be upgraded.</returns>
    (bool Valid, bool NeedsRehash) Verify(User user, string hash, string password);
    /// <summary>Does the same work as a real check against a throwaway hash, so unknown emails take as long as wrong passwords.</summary>
    void VerifyAgainstDummy(string password);
}

public interface IAccessTokenIssuer
{
    (string Token, DateTime ExpiresAt) Issue(User user);
}

/// <summary>Random secrets and the hashes stored in place of them.</summary>
public interface ISecretGenerator
{
    /// <summary>Uniformly random 6-digit code, zero-padded.</summary>
    string NewOtp();
    /// <summary>256-bit URL-safe random token.</summary>
    string NewToken();
    /// <summary>Keyed hash of an OTP, bound to the user and purpose so a hash cannot be replayed elsewhere.</summary>
    string HashOtp(string code, Guid userId, OtpPurpose purpose);
    /// <summary>SHA-256 of a high-entropy token (refresh tokens, OAuth state, exchange codes).</summary>
    string HashToken(string token);
    bool FixedTimeEquals(string a, string b);
}

/// <summary>In-process sliding counters for per-email throttles that must behave the same for unknown emails.</summary>
public interface IAttemptThrottle
{
    /// <summary>Records an attempt and returns false when <paramref name="limit"/> is already reached inside <paramref name="window"/>.</summary>
    bool TryRecord(string key, int limit, TimeSpan window);
    void Reset(string key);
}

public interface IAuthEmailSender
{
    Task SendOtpAsync(string toEmail, string? handle, string code, OtpPurpose purpose, CancellationToken ct = default);
}

/// <summary>Feature switches for accounts. Bound from "Features".</summary>
public sealed class AccountFeatures
{
    public const string SectionName = "Features";

    /// <summary>Off by default: every /api/auth and /api/users endpoint answers 404 until the owner opens accounts.</summary>
    public bool AccountsOpen { get; set; }
    public bool OAuthGoogle { get; set; }
    public bool OAuthDiscord { get; set; }
    /// <summary>Off in production until the Termii sender ID is approved. While off, "verified" means email verified.</summary>
    public bool PhoneVerification { get; set; }
}
