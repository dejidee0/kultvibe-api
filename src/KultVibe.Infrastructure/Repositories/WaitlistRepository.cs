using KultVibe.Application.Interfaces;
using KultVibe.Application.DTOs.Waitlist;
using KultVibe.Domain.Entities;
using KultVibe.Domain.Exceptions;
using KultVibe.Infrastructure.Persistence;
using KultVibe.Shared.Wrappers;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace KultVibe.Infrastructure.Repositories;

public class WaitlistRepository : IWaitlistRepository
{
    private readonly ApplicationDbContext _db;

    public WaitlistRepository(ApplicationDbContext db)
    {
        _db = db;
    }

    public Task<WaitlistEntry?> GetByIdAsync(Guid id, CancellationToken ct = default)
        => _db.WaitlistEntries.FirstOrDefaultAsync(w => w.Id == id, ct);

    public async Task AddAsync(WaitlistEntry entry, CancellationToken ct = default)
    {
        await _db.WaitlistEntries.AddAsync(entry, ct);
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            // Two identical signups raced past the ExistsByEmail check; the unique index on
            // Email rejected the second. Report it as the same 409 the pre-check would give.
            _db.Entry(entry).State = EntityState.Detached;
            throw new ConflictException(DuplicateEmailMessage);
        }
    }

    /// <summary>Same wording as WaitlistService's pre-check, so the frontend maps both the same way.</summary>
    public const string DuplicateEmailMessage = "This email is already on the waitlist";

    // SQL Server: 2601 = duplicate key in unique index, 2627 = unique constraint violation.
    private static bool IsUniqueViolation(DbUpdateException ex)
        => ex.InnerException is SqlException { Number: 2601 or 2627 };

    public async Task UpdateAsync(WaitlistEntry entry, CancellationToken ct = default)
    {
        _db.Entry(entry).State = EntityState.Modified;
        await _db.SaveChangesAsync(ct);
    }

    public async Task DeleteAsync(WaitlistEntry entry, CancellationToken ct = default)
    {
        _db.WaitlistEntries.Remove(entry);
        await _db.SaveChangesAsync(ct);
    }

    public Task<int> CountAsync(CancellationToken ct = default)
        => _db.WaitlistEntries.CountAsync(ct);

    public async Task<IReadOnlyList<WaitlistSummaryRow>> GetSummaryRowsAsync(CancellationToken ct = default)
        => await _db.WaitlistEntries.AsNoTracking()
            .Select(entry => new WaitlistSummaryRow
            {
                UserType = entry.UserType,
                PrimaryGame = entry.PrimaryGame,
                Interests = entry.Interests,
                PrimaryVertical = entry.PrimaryVertical
            })
            .ToListAsync(ct);

    public Task<bool> ExistsByEmailAsync(string email, CancellationToken ct = default)
        => _db.WaitlistEntries.AnyAsync(w => w.Email == email, ct);

    public async Task<bool> IsMemberReferralCodeAsync(string code, CancellationToken ct = default)
        => await _db.Users.AnyAsync(u => u.ReferralCode == code && u.DeletedAt == null, ct)
           || await _db.WaitlistEntries.AnyAsync(w => w.OwnReferralCode == code, ct);

    public Task<bool> ReferralCodeInUseAsync(string code, CancellationToken ct = default)
        => IsMemberReferralCodeAsync(code, ct);

    public async Task<PagedResult<WaitlistEntry>> GetPagedAsync(int page, int pageSize, CancellationToken ct = default)
    {
        page = page < 1 ? 1 : page;
        pageSize = pageSize is < 1 or > 100 ? 20 : pageSize;

        var query = _db.WaitlistEntries.AsNoTracking().OrderByDescending(w => w.CreatedAt);

        var total = await query.CountAsync(ct);
        var items = await query
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(ct);

        return new PagedResult<WaitlistEntry>
        {
            Items = items,
            Total = total,
            Page = page,
            PageSize = pageSize
        };
    }
}
