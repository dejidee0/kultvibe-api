using System.Security.Cryptography;
using System.Text;
using KultVibe.Domain.Enums;
using KultVibe.Domain.Exceptions;
using KultVibe.Domain.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace KultVibe.Application.Identity;

/// <summary>Google and Discord client settings. Bound from "OAuth".</summary>
public sealed class OAuthOptions
{
    public const string SectionName = "OAuth";

    /// <summary>Public base URL of this API, used to build the provider callback URL.</summary>
    public string ApiBaseUrl { get; set; } = string.Empty;
    /// <summary>Public base URL of the frontend; the callback sends the browser back here.</summary>
    public string FrontendBaseUrl { get; set; } = string.Empty;
    public OAuthClient Google { get; set; } = new();
    public OAuthClient Discord { get; set; } = new();
}

public sealed class OAuthClient
{
    public string ClientId { get; set; } = string.Empty;
    public string ClientSecret { get; set; } = string.Empty;
}

/// <summary>What a provider tells us about the person after a successful code exchange.</summary>
public sealed record ExternalIdentity(string ProviderUserId, string? Email, bool EmailVerified, string? DisplayName);

/// <summary>One OAuth provider (authorization code flow with PKCE).</summary>
public interface IOAuthProviderClient
{
    ExternalProvider Provider { get; }
    string BuildAuthorizeUrl(OAuthClient client, string redirectUri, string state, string codeChallenge);
    Task<ExternalIdentity> ExchangeCodeAsync(OAuthClient client, string redirectUri, string code, string codeVerifier, CancellationToken ct = default);
}

public interface IOAuthService
{
    Task<string> StartAsync(string provider, string? returnTo, CancellationToken ct = default);
    Task<string> CallbackAsync(string provider, string? code, string? state, string? error, CancellationToken ct = default);
    Task<AuthSession> ExchangeAsync(OAuthExchangeRequest request, string? ip, CancellationToken ct = default);
    bool IsEnabled(string provider);
}

/// <summary>
/// Google and Discord sign-in (TDD section 9): state + PKCE, and no token in any URL. The callback
/// redirects to /login with a one-minute, single-use code that the frontend exchanges by POST.
/// </summary>
public sealed class OAuthService : IOAuthService
{
    private readonly IIdentityRepository _repo;
    private readonly KultVibe.Application.Admin.IAccountLifecycle _lifecycle;
    private readonly ISecretGenerator _secrets;
    private readonly IAuthService _auth;
    private readonly IEnumerable<IOAuthProviderClient> _clients;
    private readonly AccountFeatures _features;
    private readonly OAuthOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger<OAuthService> _logger;

    public OAuthService(IIdentityRepository repo, ISecretGenerator secrets, IAuthService auth, IEnumerable<IOAuthProviderClient> clients,
        IOptions<AccountFeatures> features, IOptions<OAuthOptions> options, TimeProvider time, ILogger<OAuthService> logger,
        KultVibe.Application.Admin.IAccountLifecycle lifecycle, IFieldProtector fields)
    {
        _lifecycle = lifecycle; _fields = fields;
        _repo = repo; _secrets = secrets; _auth = auth; _clients = clients;
        _features = features.Value; _options = options.Value; _time = time; _logger = logger;
    }

    private readonly IFieldProtector _fields;
    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    public bool IsEnabled(string provider) => TryResolve(provider, out _, out _, out _);

    public async Task<string> StartAsync(string provider, string? returnTo, CancellationToken ct = default)
    {
        if (!TryResolve(provider, out var kind, out var settings, out var client))
            throw new NotFoundException("This sign-in option is not available");

        var state = _secrets.NewToken();
        var verifier = _secrets.NewToken();
        _repo.AddOAuthFlow(new OAuthFlow
        {
            Provider = kind,
            StateHash = _secrets.HashToken(state),
            CodeVerifier = verifier,
            ReturnTo = SafeReturnTo(returnTo),
            ExpiresAt = Now + OAuthFlow.StateLifetime,
        });
        await _repo.SaveChangesAsync(ct);
        return client.BuildAuthorizeUrl(settings, CallbackUrl(kind), state, CodeChallenge(verifier));
    }

    public async Task<string> CallbackAsync(string provider, string? code, string? state, string? error, CancellationToken ct = default)
    {
        if (!TryResolve(provider, out var kind, out var settings, out var client))
            throw new NotFoundException("This sign-in option is not available");
        if (!string.IsNullOrEmpty(error) || string.IsNullOrEmpty(code) || string.IsNullOrEmpty(state)) return FailureRedirect();

        var flow = await _repo.FindOAuthFlowByStateAsync(_secrets.HashToken(state), ct);
        if (flow is null || flow.Provider != kind || flow.UserId is not null || Now >= flow.ExpiresAt) return FailureRedirect();
        flow.ExpiresAt = Now; // the state is single-use

        ExternalIdentity identity;
        try
        {
            identity = await client.ExchangeCodeAsync(settings, CallbackUrl(kind), code, flow.CodeVerifier, ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "{Provider} code exchange failed", kind);
            await _repo.SaveChangesAsync(ct);
            return FailureRedirect();
        }

        var user = await ResolveUserAsync(kind, identity, ct);
        if (user is null)
        {
            await _repo.SaveChangesAsync(ct);
            return FailureRedirect();
        }

        var exchangeCode = _secrets.NewToken();
        flow.UserId = user.Id;
        flow.ExchangeCodeHash = _secrets.HashToken(exchangeCode);
        flow.ExchangeExpiresAt = Now + OAuthFlow.ExchangeLifetime;
        await _repo.SaveChangesAsync(ct);
        await _lifecycle.OnVerifiedAsync(user.Id, ct);

        return $"{FrontendBase}/login?oauth_code={Uri.EscapeDataString(exchangeCode)}&returnTo={Uri.EscapeDataString(flow.ReturnTo)}";
    }

    public async Task<AuthSession> ExchangeAsync(OAuthExchangeRequest request, string? ip, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.Code)) throw new UnauthorizedException(AuthService.SessionExpiredMessage);
        var flow = await _repo.FindOAuthFlowByExchangeCodeAsync(_secrets.HashToken(request.Code), ct);
        if (flow is null || flow.ConsumedAt is not null || flow.UserId is null || flow.ExchangeExpiresAt is null || Now >= flow.ExchangeExpiresAt)
            throw new UnauthorizedException(AuthService.SessionExpiredMessage);

        flow.ConsumedAt = Now;
        var user = await _repo.FindUserByIdAsync(flow.UserId.Value, ct);
        if (user is null || user.DeletedAt is not null) throw new UnauthorizedException(AuthService.SessionExpiredMessage);
        return await _auth.CreateSessionAsync(user, null, ip, ct);
    }

    private async Task<User?> ResolveUserAsync(ExternalProvider kind, ExternalIdentity identity, CancellationToken ct)
    {
        // Provider ids are stored encrypted and looked up by blind index (E1); legacy rows are upgraded here.
        var key = _fields.OAuthKey(kind, identity.ProviderUserId);
        var link = await _repo.FindExternalLoginAsync(kind, key, identity.ProviderUserId, ct);
        if (link is not null)
        {
            if (link.ProviderUserIdEncrypted is null)
            {
                link.ProviderUserIdEncrypted = _fields.Protect(ProtectedFields.OAuthId, identity.ProviderUserId);
                link.ProviderUserId = key;
            }
            var linked = await _repo.FindUserByIdAsync(link.UserId, ct);
            return linked is { DeletedAt: null } ? linked : null;
        }

        // Only a provider-verified email may create or link an account.
        if (string.IsNullOrWhiteSpace(identity.Email) || !identity.EmailVerified) return null;
        var email = AuthService.NormalizeEmail(identity.Email);
        var user = await _repo.FindUserByEmailAsync(email, ct);
        if (user is { DeletedAt: not null }) return null;
        if (user is null)
        {
            user = new User { Email = email, UserType = UserType.Gamer, EmailVerifiedAt = Now };
            _repo.AddUser(user);
        }
        else
        {
            user.EmailVerifiedAt ??= Now;
        }
        _repo.AddExternalLogin(new ExternalLogin
        {
            UserId = user.Id, Provider = kind, ProviderUserId = key, Email = email,
            ProviderUserIdEncrypted = _fields.Protect(ProtectedFields.OAuthId, identity.ProviderUserId),
        });
        return user;
    }

    private bool TryResolve(string provider, out ExternalProvider kind, out OAuthClient settings, out IOAuthProviderClient client)
    {
        settings = new OAuthClient();
        client = null!;
        if (!Enum.TryParse(provider, ignoreCase: true, out kind) || !Enum.IsDefined(kind) || _features.ConfiguredMode == AccountsMode.Closed) return false;
        var enabled = kind == ExternalProvider.Google ? _features.OAuthGoogle : _features.OAuthDiscord;
        settings = kind == ExternalProvider.Google ? _options.Google : _options.Discord;
        var k = kind;
        client = _clients.FirstOrDefault(c => c.Provider == k)!;
        return enabled && client is not null && !string.IsNullOrWhiteSpace(settings.ClientId) && !string.IsNullOrWhiteSpace(settings.ClientSecret)
               && !string.IsNullOrWhiteSpace(_options.ApiBaseUrl) && !string.IsNullOrWhiteSpace(_options.FrontendBaseUrl);
    }

    private string FrontendBase => _options.FrontendBaseUrl.TrimEnd('/');
    private string CallbackUrl(ExternalProvider kind) => $"{_options.ApiBaseUrl.TrimEnd('/')}/api/auth/oauth/{kind.ToString().ToLowerInvariant()}/callback";
    private string FailureRedirect() => $"{FrontendBase}/login?oauth_error=1";

    /// <summary>Only same-site relative paths, so the flow cannot be turned into an open redirect.</summary>
    public static string SafeReturnTo(string? returnTo)
        => !string.IsNullOrEmpty(returnTo) && returnTo.StartsWith('/') && !returnTo.StartsWith("//") && !returnTo.Contains('\\') && returnTo.Length <= 200
            ? returnTo : "/dashboard";

    public static string CodeChallenge(string verifier)
        => Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
