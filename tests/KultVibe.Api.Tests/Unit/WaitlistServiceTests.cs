using KultVibe.Api.Tests.Infrastructure;
using KultVibe.Application.DTOs.Waitlist;
using KultVibe.Application.Interfaces;
using KultVibe.Application.Services;
using KultVibe.Application.Validators;
using KultVibe.Domain.Entities;
using KultVibe.Domain.Enums;
using KultVibe.Domain.Exceptions;
using KultVibe.Shared.Wrappers;
using Microsoft.Extensions.Logging.Abstractions;

namespace KultVibe.Api.Tests.Unit;

public class WaitlistServiceTests
{
    private readonly InMemoryWaitlistRepository _repo = new();
    private readonly FakeEmailService _email = new();
    private WaitlistService Service => new(_repo, _email, new WaitlistSignupRequestValidator(), NullLogger<WaitlistService>.Instance);

    [Fact]
    public async Task Signup_normalises_email_defaults_to_gamer_and_sends_confirmation()
    {
        var result = await Service.SignupAsync(new WaitlistSignupRequest { FullName = " Ada Obi ", Email = " Ada@Example.COM " });

        var saved = Assert.Single(_repo.Entries);
        Assert.Equal("ada@example.com", saved.Email);
        Assert.Equal("Ada Obi", saved.FullName);
        Assert.Equal(UserType.Gamer, saved.UserType);
        Assert.True(saved.ConfirmationEmailSent);
        Assert.Equal(new[] { "ada@example.com" }, _email.Sent);
        Assert.Equal("ada@example.com", result.Email);
    }

    [Fact]
    public async Task Signup_stores_interests_canonically_and_without_duplicates()
    {
        await Service.SignupAsync(new WaitlistSignupRequest
        {
            FullName = "Ada", Email = "ada@example.com", UserType = "creator", Interests = new[] { "music", "Tech", "MUSIC" }
        });
        var saved = Assert.Single(_repo.Entries);
        Assert.Equal(UserType.Creator, saved.UserType);
        Assert.Equal("Music,Tech", saved.Interests);
    }

    [Fact]
    public async Task Duplicate_email_throws_conflict()
    {
        await Service.SignupAsync(new WaitlistSignupRequest { FullName = "Ada", Email = "ada@example.com" });
        var ex = await Assert.ThrowsAsync<ConflictException>(() =>
            Service.SignupAsync(new WaitlistSignupRequest { FullName = "Ada", Email = "ADA@example.com" }));
        Assert.Equal("This email is already on the waitlist", ex.Message);
    }

    [Fact]
    public async Task Invalid_request_throws_validation_with_messages()
    {
        var ex = await Assert.ThrowsAsync<ValidationException>(() =>
            Service.SignupAsync(new WaitlistSignupRequest { FullName = "Ada", Email = "nope" }));
        Assert.Contains("Please enter a valid email address", ex.Errors);
        Assert.Empty(_repo.Entries);
    }

    [Fact]
    public async Task Email_failure_does_not_fail_the_signup()
    {
        _email.Fail = true;
        await Service.SignupAsync(new WaitlistSignupRequest { FullName = "Ada", Email = "ada@example.com" });
        var saved = Assert.Single(_repo.Entries);
        Assert.False(saved.ConfirmationEmailSent);
    }

    [Fact]
    public async Task Count_reflects_saved_entries()
    {
        await Service.SignupAsync(new WaitlistSignupRequest { FullName = "Ada", Email = "a@example.com" });
        await Service.SignupAsync(new WaitlistSignupRequest { FullName = "Bo", Email = "b@example.com" });
        Assert.Equal(2, (await Service.GetCountAsync()).Count);
    }

    private sealed class InMemoryWaitlistRepository : IWaitlistRepository
    {
        public List<WaitlistEntry> Entries { get; } = new();

        public Task<WaitlistEntry?> GetByIdAsync(Guid id, CancellationToken ct = default) => Task.FromResult(Entries.FirstOrDefault(e => e.Id == id));
        public Task AddAsync(WaitlistEntry entry, CancellationToken ct = default) { Entries.Add(entry); return Task.CompletedTask; }
        public Task UpdateAsync(WaitlistEntry entry, CancellationToken ct = default) => Task.CompletedTask;
        public Task DeleteAsync(WaitlistEntry entry, CancellationToken ct = default) { Entries.Remove(entry); return Task.CompletedTask; }
        public Task<int> CountAsync(CancellationToken ct = default) => Task.FromResult(Entries.Count);
        public Task<IReadOnlyList<WaitlistSummaryRow>> GetSummaryRowsAsync(CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<WaitlistSummaryRow>>(Entries.Select(e => new WaitlistSummaryRow
            {
                UserType = e.UserType, PrimaryGame = e.PrimaryGame, Interests = e.Interests, PrimaryVertical = e.PrimaryVertical
            }).ToList());
        public Task<PagedResult<WaitlistEntry>> GetPagedAsync(int page, int pageSize, CancellationToken ct = default)
            => Task.FromResult(new PagedResult<WaitlistEntry> { Items = Entries.ToList(), Total = Entries.Count, Page = page, PageSize = pageSize });
        public Task<bool> ExistsByEmailAsync(string email, CancellationToken ct = default) => Task.FromResult(Entries.Any(e => e.Email == email));
        public Task<bool> IsMemberReferralCodeAsync(string code, CancellationToken ct = default) => Task.FromResult(Entries.Any(e => e.OwnReferralCode == code));
        public Task<bool> ReferralCodeInUseAsync(string code, CancellationToken ct = default) => IsMemberReferralCodeAsync(code, ct);
    }
}
