using System.Collections.Concurrent;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using KultVibe.Application.Identity;
using KultVibe.Domain.Identity;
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

    public (string Token, DateTime ExpiresAt) Issue(User user)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        var expires = now.AddMinutes(_options.AccessTokenExpiryMinutes);
        var claims = new List<Claim>
        {
            new(JwtRegisteredClaimNames.Sub, user.Id.ToString()),
            new(JwtRegisteredClaimNames.Email, user.Email),
            new(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString("N")),
            new("user_type", user.UserType.ToString()),
        };
        if (user.Handle is not null) claims.Add(new Claim("handle", user.Handle));
        claims.AddRange(user.Roles.Select(r => new Claim(ClaimTypes.Role, r.Role.ToString())));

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

    public bool FixedTimeEquals(string a, string b)
        => CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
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
