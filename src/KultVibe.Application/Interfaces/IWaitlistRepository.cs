using KultVibe.Domain.Entities;
using KultVibe.Application.DTOs.Waitlist;
using KultVibe.Shared.Wrappers;

namespace KultVibe.Application.Interfaces;

public interface IWaitlistRepository
{
    Task<WaitlistEntry?> GetByIdAsync(Guid id, CancellationToken ct = default);
    Task AddAsync(WaitlistEntry entry, CancellationToken ct = default);
    Task UpdateAsync(WaitlistEntry entry, CancellationToken ct = default);
    Task DeleteAsync(WaitlistEntry entry, CancellationToken ct = default);
    Task<int> CountAsync(CancellationToken ct = default);
    Task<IReadOnlyList<WaitlistSummaryRow>> GetSummaryRowsAsync(CancellationToken ct = default);
    Task<PagedResult<WaitlistEntry>> GetPagedAsync(int page, int pageSize, CancellationToken ct = default);
    Task<bool> ExistsByEmailAsync(string email, CancellationToken ct = default);
    /// <summary>True when the code belongs to an account or a waitlist signer.</summary>
    Task<bool> IsMemberReferralCodeAsync(string code, CancellationToken ct = default);
    Task<bool> ReferralCodeInUseAsync(string code, CancellationToken ct = default);
}
