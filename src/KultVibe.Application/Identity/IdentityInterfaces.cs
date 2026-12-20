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
    /// <param name="phoneIndex">Blind index of the number; rows from before encryption are matched on the plain value.</param>
    Task<bool> PhoneTakenAsync(string phone234, string phoneIndex, Guid exceptUserId, CancellationToken ct = default);
    void AddUser(User user);

    void AddOtp(OtpCode code);
    Task<OtpCode?> FindLatestOtpAsync(Guid userId, OtpPurpose purpose, CancellationToken ct = default);
    /// <summary>Marks every unconsumed code of this purpose as consumed (a new one replaces them).</summary>
    Task InvalidateOtpsAsync(Guid userId, OtpPurpose purpose, DateTime now, CancellationToken ct = default);

    void AddRefreshToken(RefreshToken token);
    Task<RefreshToken?> FindRefreshTokenAsync(string tokenHash, CancellationToken ct = default);
    Task RevokeFamilyAsync(Guid familyId, string reason, DateTime now, CancellationToken ct = default);
    Task RevokeAllForUserAsync(Guid userId, string reason, DateTime now, CancellationToken ct = default);

    /// <param name="providerKey">Blind index of the provider id (see ProtectedFields.OAuthKey); legacy rows match the raw id.</param>
    Task<ExternalLogin?> FindExternalLoginAsync(ExternalProvider provider, string providerKey, string rawProviderUserId, CancellationToken ct = default);
    void AddExternalLogin(ExternalLogin login);

    void AddOAuthFlow(OAuthFlow flow);
    Task<OAuthFlow?> FindOAuthFlowByStateAsync(string stateHash, CancellationToken ct = default);
    Task<OAuthFlow?> FindOAuthFlowByExchangeCodeAsync(string exchangeCodeHash, CancellationToken ct = default);

    Task<UserMfa?> FindMfaAsync(Guid userId, CancellationToken ct = default);
    void AddMfa(UserMfa mfa);
    Task<int> CountUnusedRecoveryCodesAsync(Guid userId, CancellationToken ct = default);
    Task<MfaRecoveryCode?> FindUnusedRecoveryCodeAsync(Guid userId, string codeHash, CancellationToken ct = default);
    Task DeleteRecoveryCodesAsync(Guid userId, CancellationToken ct = default);
    void AddRecoveryCode(MfaRecoveryCode code);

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
    /// <param name="mfaVerifiedAt">When the session last passed MFA; becomes the "mfa_at" claim.</param>
    (string Token, DateTime ExpiresAt) Issue(User user, DateTime? mfaVerifiedAt = null);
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
    /// <summary>Keyed hash (HMAC-SHA256) of a short secret such as an MFA recovery code, bound to a scope.</summary>
    string HashKeyed(string scope, string value);
    bool FixedTimeEquals(string a, string b);
}

/// <summary>
/// The per-user cut-off for access tokens (Users.TokensValidAfter), cached briefly so the JWT check
/// does not hit the database on every request. Invalidate after changing it.
/// </summary>
public interface ISessionCutoff
{
    Task<DateTime?> GetAsync(Guid userId, CancellationToken ct = default);
    void Invalidate(Guid userId);
}

/// <summary>
/// Sign-in lockout (Prompt 5): after 5 failures an account (and separately an IP) must wait, doubling from
/// 30 seconds up to 15 minutes. Failures are forgotten 15 minutes after the last one. Keyed by the typed
/// email, so unknown emails behave exactly like real ones.
/// </summary>
public interface ILoginLockout
{
    /// <summary>How long the caller must still wait, or null.</summary>
    TimeSpan? RetryAfter(string email, string? ip);
    /// <summary>Counts a failure; returns the account's consecutive failure count.</summary>
    int RecordFailure(string email, string? ip);
    void RecordSuccess(string email);
}

/// <summary>Encrypts sensitive fields at rest (ASP.NET Core Data Protection). Each purpose has its own key.</summary>
public interface IFieldProtector
{
    string Protect(string purpose, string plaintext);
    /// <summary>Null for null input or data that cannot be decrypted (wrong key ring); never throws.</summary>
    string? Unprotect(string purpose, string? ciphertext);
    /// <summary>Deterministic keyed hash (HMAC-SHA256, 64 hex characters) for equality lookups on encrypted values.</summary>
    string BlindIndex(string purpose, string value);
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

    /// <summary>
    /// Closed, Preview or Open (Prompt 4). Replaces <see cref="AccountsOpen"/>; when empty the old boolean decides.
    /// An admin can override it at runtime (AppSettings "Accounts:Mode"), so switching needs no redeploy.
    /// </summary>
    public string? AccountsMode { get; set; }
    /// <summary>Legacy switch, read only when AccountsMode is not set.</summary>
    public bool AccountsOpen { get; set; }
    public bool OAuthGoogle { get; set; }
    public bool OAuthDiscord { get; set; }
    /// <summary>Off in production until the Termii sender ID is approved. While off, "verified" means email verified.</summary>
    public bool PhoneVerification { get; set; }

    /// <summary>The mode from configuration alone (no admin override).</summary>
    public AccountsMode ConfiguredMode =>
        Enum.TryParse<AccountsMode>(AccountsMode, ignoreCase: true, out var mode) && Enum.IsDefined(mode)
            ? mode
            : AccountsOpen ? Identity.AccountsMode.Open : Identity.AccountsMode.Closed;
}

public enum AccountsMode
{
    /// <summary>Every account endpoint answers 404.</summary>
    Closed = 0,
    /// <summary>Only allow-listed emails (and admins) can register, verify and sign in.</summary>
    Preview = 1,
    Open = 2,
}

/// <summary>Bound from "Accounts". The seed allow-list; once an admin edits the list it lives in AppSettings.</summary>
public sealed class AccountsOptions
{
    public const string SectionName = "Accounts";
    /// <summary>Emails separated by commas, semicolons or whitespace.</summary>
    public string? PreviewAllowList { get; set; }
}

public sealed class AccountsSettingsDto
{
    public string Mode { get; init; } = nameof(AccountsMode.Closed);
    /// <summary>Where the mode comes from: "admin" (AppSettings) or "config".</summary>
    public string ModeSource { get; init; } = "config";
    public string[] PreviewAllowList { get; init; } = Array.Empty<string>();
}

public sealed class UpdateAccountsSettingsRequest
{
    /// <summary>Closed, Preview or Open. Null leaves the mode as it is.</summary>
    public string? Mode { get; init; }
    /// <summary>The full list; null leaves it as it is.</summary>
    public string[]? PreviewAllowList { get; init; }
}

/// <summary>Public, cacheable runtime switches the web app reads instead of build-time flags.</summary>
public sealed class PublicConfigDto
{
    public string AccountsMode { get; init; } = nameof(Identity.AccountsMode.Closed);
    public bool PhoneVerification { get; init; }
    public bool OAuthGoogle { get; init; }
    public bool OAuthDiscord { get; init; }
    /// <summary>Forms must send a Cloudflare Turnstile token (X-Turnstile-Token header).</summary>
    public bool Turnstile { get; init; }
    /// <summary>Tournament formats organisers may pick (Features:Formats:*). Single elimination is always on.</summary>
    public string[] EnabledFormats { get; init; } = [];
    /// <summary>
    /// Public stat block → the count it must reach before the real number is shown (Admin → Display).
    /// Below it the page shows qualitative copy. Real figures are never inflated.
    /// </summary>
    public Dictionary<string, int> StatThresholds { get; init; } = new();
}

/// <summary>Who may use accounts right now (Closed / Preview allow-list / Open).</summary>
public interface IAccountsAccess
{
    /// <summary>The one reply everyone outside the allow-list gets, identical to Closed: no hint a list exists.</summary>
    public const string NotOpenMessage = "Accounts are not open yet. Join the waitlist to hear first.";

    Task<AccountsMode> GetModeAsync(CancellationToken ct = default);
    /// <summary>Open: everyone. Preview: allow-listed emails and existing admins. Closed: nobody.</summary>
    Task<bool> IsAllowedAsync(string email, CancellationToken ct = default);
    Task<AccountsSettingsDto> GetSettingsAsync(CancellationToken ct = default);
    Task<AccountsSettingsDto> UpdateSettingsAsync(UpdateAccountsSettingsRequest request, Common.AdminActor actor, CancellationToken ct = default);
}

public static class AccountsAccessExtensions
{
    public static async Task EnsureAllowedAsync(this IAccountsAccess? access, string email, CancellationToken ct = default)
    {
        if (access is null) return;
        if (!await access.IsAllowedAsync(email, ct)) throw new Domain.Exceptions.NotFoundException(IAccountsAccess.NotOpenMessage);
    }
}
