using KultVibe.Application.Identity;
using KultVibe.Domain.Exceptions;
using KultVibe.Domain.Identity;
using KultVibe.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace KultVibe.Infrastructure.Identity;

public sealed class IdentityRepository : IIdentityRepository
{
    private readonly ApplicationDbContext _db;

    public IdentityRepository(ApplicationDbContext db) => _db = db;

    public Task<User?> FindUserByEmailAsync(string normalizedEmail, CancellationToken ct = default)
        => _db.Users.FirstOrDefaultAsync(u => u.Email == normalizedEmail, ct);

    public Task<User?> FindUserByIdAsync(Guid id, CancellationToken ct = default)
        => _db.Users.FirstOrDefaultAsync(u => u.Id == id, ct);

    public Task<bool> HandleTakenAsync(string handleNormalized, Guid? exceptUserId, CancellationToken ct = default)
        => _db.Users.AnyAsync(u => u.HandleNormalized == handleNormalized && (exceptUserId == null || u.Id != exceptUserId), ct);

    public Task<bool> AnyAdminAsync(CancellationToken ct = default)
        => _db.UserRoles.AnyAsync(r => r.Role == Role.Admin, ct);

    public Task<bool> PhoneTakenAsync(string phone234, string phoneIndex, Guid exceptUserId, CancellationToken ct = default)
        => _db.Users.AnyAsync(u => (u.PhoneHash == phoneIndex || u.Phone == phone234) && u.Id != exceptUserId && u.DeletedAt == null, ct);

    public void AddUser(User user) => _db.Users.Add(user);

    public void AddOtp(OtpCode code) => _db.OtpCodes.Add(code);

    public Task<OtpCode?> FindLatestOtpAsync(Guid userId, OtpPurpose purpose, CancellationToken ct = default)
        => _db.OtpCodes.Where(o => o.UserId == userId && o.Purpose == purpose)
            .OrderByDescending(o => o.CreatedAt).FirstOrDefaultAsync(ct);

    public Task InvalidateOtpsAsync(Guid userId, OtpPurpose purpose, DateTime now, CancellationToken ct = default)
        => _db.OtpCodes.Where(o => o.UserId == userId && o.Purpose == purpose && o.ConsumedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(o => o.ConsumedAt, now), ct);

    public void AddRefreshToken(RefreshToken token) => _db.RefreshTokens.Add(token);

    public Task<RefreshToken?> FindRefreshTokenAsync(string tokenHash, CancellationToken ct = default)
        => _db.RefreshTokens.FirstOrDefaultAsync(t => t.TokenHash == tokenHash, ct);

    // Bulk updates run immediately, independent of tracked changes.
    public Task RevokeFamilyAsync(Guid familyId, string reason, DateTime now, CancellationToken ct = default)
        => _db.RefreshTokens.Where(t => t.FamilyId == familyId && t.RevokedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.RevokedAt, now).SetProperty(t => t.RevokedReason, reason), ct);

    public Task RevokeAllForUserAsync(Guid userId, string reason, DateTime now, CancellationToken ct = default)
        => _db.RefreshTokens.Where(t => t.UserId == userId && t.RevokedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.RevokedAt, now).SetProperty(t => t.RevokedReason, reason), ct);

    public Task<ExternalLogin?> FindExternalLoginAsync(ExternalProvider provider, string providerKey, string rawProviderUserId, CancellationToken ct = default)
        => _db.ExternalLogins.FirstOrDefaultAsync(e => e.Provider == provider && (e.ProviderUserId == providerKey || e.ProviderUserId == rawProviderUserId), ct);

    public void AddExternalLogin(ExternalLogin login) => _db.ExternalLogins.Add(login);

    public void AddOAuthFlow(OAuthFlow flow) => _db.OAuthFlows.Add(flow);

    public Task<OAuthFlow?> FindOAuthFlowByStateAsync(string stateHash, CancellationToken ct = default)
        => _db.OAuthFlows.FirstOrDefaultAsync(f => f.StateHash == stateHash, ct);

    public Task<OAuthFlow?> FindOAuthFlowByExchangeCodeAsync(string exchangeCodeHash, CancellationToken ct = default)
        => _db.OAuthFlows.FirstOrDefaultAsync(f => f.ExchangeCodeHash == exchangeCodeHash, ct);

    public Task<UserMfa?> FindMfaAsync(Guid userId, CancellationToken ct = default)
        => _db.UserMfa.FirstOrDefaultAsync(m => m.UserId == userId, ct);

    public void AddMfa(UserMfa mfa) => _db.UserMfa.Add(mfa);

    public Task<int> CountUnusedRecoveryCodesAsync(Guid userId, CancellationToken ct = default)
        => _db.MfaRecoveryCodes.CountAsync(c => c.UserId == userId && c.UsedAt == null, ct);

    public Task<MfaRecoveryCode?> FindUnusedRecoveryCodeAsync(Guid userId, string codeHash, CancellationToken ct = default)
        => _db.MfaRecoveryCodes.FirstOrDefaultAsync(c => c.UserId == userId && c.CodeHash == codeHash && c.UsedAt == null, ct);

    public Task DeleteRecoveryCodesAsync(Guid userId, CancellationToken ct = default)
        => _db.MfaRecoveryCodes.Where(c => c.UserId == userId).ExecuteDeleteAsync(ct);

    public void AddRecoveryCode(MfaRecoveryCode code) => _db.MfaRecoveryCodes.Add(code);

    public async Task SaveChangesAsync(CancellationToken ct = default)
    {
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException ex) when (ex.Entries.Any(e => e.Entity is RefreshToken))
        {
            // Another request rotated this refresh token first. Drop our pending changes so the
            // caller can revoke the family with a clean context.
            _db.ChangeTracker.Clear();
            throw new RefreshTokenConcurrencyException();
        }
        catch (DbUpdateException ex) when (ex.InnerException is SqlException { Number: 2601 or 2627 } sql)
        {
            _db.ChangeTracker.Clear();
            throw new ConflictException(sql.Message.Contains("HandleNormalized", StringComparison.OrdinalIgnoreCase)
                ? "This handle is taken"
                : "That request conflicts with an existing account. Please try again.");
        }
    }
}
