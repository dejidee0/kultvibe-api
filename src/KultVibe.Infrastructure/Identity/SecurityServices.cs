using System.Collections.Concurrent;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using KultVibe.Application.Identity;
using KultVibe.Domain.Identity;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace KultVibe.Infrastructure.Identity;

/// <summary>Bound from "Jwt" (keys already present in appsettings.json).</summary>
public sealed class JwtOptions
{
    public const string SectionName = "Jwt";

    /// <summary>At least 32 characters. Set it in user-secrets locally and on the host in production.</summary>
    public string Secret { get; set; } = string.Empty;
    public string Issuer { get; set; } = "kultvibe-api";
    public string Audience { get; set; } = "kultvibe-web";
    public int AccessTokenExpiryMinutes { get; set; } = 15;
}

/// <summary>
/// Resolves the HMAC signing key once. With accounts open, a missing or short Jwt:Secret stops
/// startup. With accounts closed, a random per-process key is used: nothing can sign in, and
/// the API keeps serving the waitlist.
/// </summary>
public sealed class JwtKeyMaterial
{
    public const int MinSecretLength = 32;

    public SymmetricSecurityKey SigningKey { get; }
    public byte[] OtpHmacKey { get; }
    public bool IsEphemeral { get; }

    public JwtKeyMaterial(IOptions<JwtOptions> jwt, IOptions<AccountFeatures> features, ILogger<JwtKeyMaterial> logger)
    {
        var secret = jwt.Value.Secret ?? string.Empty;
        byte[] root;
        if (secret.Length >= MinSecretLength)
        {
            root = Encoding.UTF8.GetBytes(secret);
        }
        else if (features.Value.ConfiguredMode != AccountsMode.Closed)
        {
            throw new InvalidOperationException(
                $"Jwt:Secret must be at least {MinSecretLength} characters unless accounts are Closed (Features:AccountsMode).");
        }
        else
        {
            logger.LogWarning("Jwt:Secret is not configured; using a random key. Accounts are closed, so no tokens are issued.");
            root = RandomNumberGenerator.GetBytes(64);
            IsEphemeral = true;
        }

        // Separate keys for signing and for OTP hashing, both derived from the one secret.
        SigningKey = new SymmetricSecurityKey(HKDF.DeriveKey(HashAlgorithmName.SHA256, root, 32, info: Encoding.UTF8.GetBytes("kultvibe-jwt-signing")));
        OtpHmacKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, root, 32, info: Encoding.UTF8.GetBytes("kultvibe-otp-hmac"));
    }
}

public sealed class AccessTokenIssuer : IAccessTokenIssuer
{
    private readonly JwtOptions _options;
    private readonly JwtKeyMaterial _keys;
    private readonly TimeProvider _time;
    private readonly JsonWebTokenHandler _handler = new();

    public AccessTokenIssuer(IOptions<JwtOptions> options, JwtKeyMaterial keys, TimeProvider time)
    {
        _options = options.Value; _keys = keys; _time = time;
    }

    public const string MfaClaim = "mfa_at";

    public (string Token, DateTime ExpiresAt) Issue(User user, DateTime? mfaVerifiedAt = null)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        // Admins and referees never get more than 15 minutes, whatever the configuration says.
        var minutes = user.IsPrivileged ? Math.Min(_options.AccessTokenExpiryMinutes, 15) : _options.AccessTokenExpiryMinutes;
        var expires = now.AddMinutes(minutes);
        var claims = new List<Claim>
        {
            new(JwtRegisteredClaimNames.Sub, user.Id.ToString()),
            new(JwtRegisteredClaimNames.Email, user.Email),
            new(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString("N")),
            new("user_type", user.UserType.ToString()),
        };
        if (user.Handle is not null) claims.Add(new Claim("handle", user.Handle));
        claims.AddRange(user.Roles.Select(r => new Claim(ClaimTypes.Role, r.Role.ToString())));
        if (mfaVerifiedAt is DateTime mfa)
            claims.Add(new Claim(MfaClaim, new DateTimeOffset(DateTime.SpecifyKind(mfa, DateTimeKind.Utc)).ToUnixTimeSeconds().ToString(), ClaimValueTypes.Integer64));

        var token = _handler.CreateToken(new SecurityTokenDescriptor
        {
            Subject = new ClaimsIdentity(claims),
            Issuer = _options.Issuer,
            Audience = _options.Audience,
            IssuedAt = now,
            NotBefore = now,
            Expires = expires,
            SigningCredentials = new SigningCredentials(_keys.SigningKey, SecurityAlgorithms.HmacSha256),
        });
        return (token, expires);
    }
}

public sealed class PasswordService : IPasswordService
{
    private static readonly User DummyUser = new() { Email = "nobody@kultvibe.invalid" };
    private readonly PasswordHasher<User> _hasher = new();
    private readonly Lazy<string> _dummyHash;

    public PasswordService() => _dummyHash = new Lazy<string>(() => _hasher.HashPassword(DummyUser, Guid.NewGuid().ToString()));

    public string Hash(User user, string password) => _hasher.HashPassword(user, password);

    public (bool Valid, bool NeedsRehash) Verify(User user, string hash, string password)
        => _hasher.VerifyHashedPassword(user, hash, password) switch
        {
            PasswordVerificationResult.Success => (true, false),
            PasswordVerificationResult.SuccessRehashNeeded => (true, true),
            _ => (false, false),
        };

    public void VerifyAgainstDummy(string password) => _hasher.VerifyHashedPassword(DummyUser, _dummyHash.Value, password);
}

public sealed class SecretGenerator : ISecretGenerator
{
    private readonly JwtKeyMaterial _keys;

    public SecretGenerator(JwtKeyMaterial keys) => _keys = keys;

    public string NewOtp() => RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");

    public string NewToken() => Base64Url(RandomNumberGenerator.GetBytes(32));

    public string HashOtp(string code, Guid userId, OtpPurpose purpose)
        => Convert.ToHexString(HMACSHA256.HashData(_keys.OtpHmacKey, Encoding.UTF8.GetBytes($"{userId:N}:{purpose}:{code}")));

    public string HashToken(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    public string HashKeyed(string scope, string value)
        => Convert.ToHexString(HMACSHA256.HashData(_keys.OtpHmacKey, Encoding.UTF8.GetBytes($"{scope}|{value}")));

    public bool FixedTimeEquals(string a, string b)
        => CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

/// <summary>Users.TokensValidAfter with a 60-second cache; changes in this process invalidate it at once.</summary>
public sealed class SessionCutoff : ISessionCutoff
{
    private readonly KultVibe.Infrastructure.Persistence.ApplicationDbContext _db;
    private readonly Microsoft.Extensions.Caching.Memory.IMemoryCache _cache;

    public SessionCutoff(KultVibe.Infrastructure.Persistence.ApplicationDbContext db, Microsoft.Extensions.Caching.Memory.IMemoryCache cache)
    {
        _db = db; _cache = cache;
    }

    private static string Key(Guid userId) => $"session-cutoff:{userId:N}";

    public async Task<DateTime?> GetAsync(Guid userId, CancellationToken ct = default)
    {
        if (Microsoft.Extensions.Caching.Memory.CacheExtensions.TryGetValue(_cache, Key(userId), out DateTime? cached)) return cached;
        var row = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.FirstOrDefaultAsync(
            _db.Users.Where(u => u.Id == userId).Select(u => new { u.TokensValidAfter, u.DeletedAt }), ct);
        // A deleted (or unknown) account has no valid tokens at all.
        DateTime? cutoff = row is null ? DateTime.MaxValue : row.DeletedAt ?? row.TokensValidAfter;
        Microsoft.Extensions.Caching.Memory.CacheExtensions.Set(_cache, Key(userId), cutoff, TimeSpan.FromSeconds(60));
        return cutoff;
    }

    public void Invalidate(Guid userId) => _cache.Remove(Key(userId));
}

/// <summary>Field encryption at rest with ASP.NET Core Data Protection (key ring configured in Program / E1).</summary>
public sealed class DataProtectionFieldProtector : IFieldProtector
{
    private readonly Microsoft.AspNetCore.DataProtection.IDataProtectionProvider _provider;
    private readonly ILogger<DataProtectionFieldProtector> _logger;
    private readonly BlindIndexKey _index;

    public DataProtectionFieldProtector(Microsoft.AspNetCore.DataProtection.IDataProtectionProvider provider, BlindIndexKey index, ILogger<DataProtectionFieldProtector> logger)
    {
        _provider = provider; _index = index; _logger = logger;
    }

    public string BlindIndex(string purpose, string value)
        => Convert.ToHexString(HMACSHA256.HashData(_index.Key, Encoding.UTF8.GetBytes($"{purpose}|{value}")));

    private Microsoft.AspNetCore.DataProtection.IDataProtector For(string purpose) => _provider.CreateProtector("KultVibe.Fields", new[] { purpose });

    public string Protect(string purpose, string plaintext) => Microsoft.AspNetCore.DataProtection.DataProtectionCommonExtensions.Protect(For(purpose), plaintext);

    public string? Unprotect(string purpose, string? ciphertext)
    {
        if (string.IsNullOrEmpty(ciphertext)) return null;
        try { return Microsoft.AspNetCore.DataProtection.DataProtectionCommonExtensions.Unprotect(For(purpose), ciphertext); }
        catch (System.Security.Cryptography.CryptographicException)
        {
            _logger.LogError("Could not decrypt a {Purpose} value: the Data Protection key ring may be missing", purpose);
            return null;
        }
    }
}

/// <summary>
/// Sliding-window counters in process memory (one API instance today; TDD moves this to Redis
/// when the API scales out). Keys are hashed so emails are not held in plain text.
/// </summary>
public sealed class InMemoryAttemptThrottle : IAttemptThrottle
{
    private readonly ConcurrentDictionary<string, Queue<DateTime>> _attempts = new();
    private readonly TimeProvider _time;
    private int _calls;

    public InMemoryAttemptThrottle(TimeProvider time) => _time = time;

    public bool TryRecord(string key, int limit, TimeSpan window)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        var queue = _attempts.GetOrAdd(Key(key), _ => new Queue<DateTime>());
        bool allowed;
        lock (queue)
        {
            while (queue.Count > 0 && now - queue.Peek() >= window) queue.Dequeue();
            allowed = queue.Count < limit;
            if (allowed) queue.Enqueue(now);
        }
        if (Interlocked.Increment(ref _calls) % 1000 == 0) Sweep(now);
        return allowed;
    }

    public void Reset(string key) => _attempts.TryRemove(Key(key), out _);

    private void Sweep(DateTime now)
    {
        foreach (var (k, q) in _attempts)
        {
            lock (q) { if (q.Count == 0 || now - q.Last() > TimeSpan.FromHours(2)) _attempts.TryRemove(k, out _); }
        }
    }

    private static string Key(string key) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
}
