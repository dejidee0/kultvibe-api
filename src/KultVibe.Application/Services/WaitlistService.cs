using FluentValidation;
using KultVibe.Application.DTOs.Waitlist;
using KultVibe.Application.Interfaces;
using KultVibe.Domain.Common;
using KultVibe.Domain.Entities;
using KultVibe.Domain.Enums;
using KultVibe.Domain.Exceptions;
using KultVibe.Domain.Profiles;
using KultVibe.Shared.Wrappers;
using Microsoft.Extensions.Logging;
using ValidationException = KultVibe.Domain.Exceptions.ValidationException;

namespace KultVibe.Application.Services;

public sealed class WaitlistService : IWaitlistService
{
    private readonly IWaitlistRepository _repository;
    private readonly IEmailService _emailService;
    private readonly IValidator<WaitlistSignupRequest> _validator;
    private readonly ILogger<WaitlistService> _logger;

    public WaitlistService(
        IWaitlistRepository repository,
        IEmailService emailService,
        IValidator<WaitlistSignupRequest> validator,
        ILogger<WaitlistService> logger)
    {
        _repository = repository;
        _emailService = emailService;
        _validator = validator;
        _logger = logger;
    }

    public async Task<WaitlistSignupResponse> SignupAsync(WaitlistSignupRequest request, CancellationToken ct = default)
    {
        var validationResult = await _validator.ValidateAsync(request, ct);
        if (!validationResult.IsValid)
        {
            throw new ValidationException(validationResult.Errors.Select(e => e.ErrorMessage).ToList());
        }

        var normalizedEmail = request.Email.Trim().ToLowerInvariant();

        if (await _repository.ExistsByEmailAsync(normalizedEmail, ct))
        {
            throw new ConflictException("This email is already on the waitlist");
        }

        var userType = request.UserType is null
            ? UserType.Gamer
            : Enum.Parse<UserType>(request.UserType.Trim(), ignoreCase: true);
        var interests = (request.Interests ?? Array.Empty<string>())
            .Select(value => WaitlistInterests.AllowedValues.First(allowed =>
                string.Equals(allowed, value.Trim(), StringComparison.OrdinalIgnoreCase)))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var referral = string.IsNullOrWhiteSpace(request.ReferralCode) ? null : request.ReferralCode.Trim();
        var isMemberCode = referral is not null && await _repository.IsMemberReferralCodeAsync(ReferralCodes.Normalise(referral), ct);
        string ownCode;
        do { ownCode = ReferralCodes.Generate(); } while (await _repository.ReferralCodeInUseAsync(ownCode, ct));

        var entry = new WaitlistEntry
        {
            Source = ReferralCodes.DeriveSource(request.Source, referral, isMemberCode),
            OwnReferralCode = ownCode,
            FullName = request.FullName.Trim(),
            Email = normalizedEmail,
            GamerTag = string.IsNullOrWhiteSpace(request.GamerTag) ? null : request.GamerTag.Trim(),
            UserType = userType,
            PrimaryGame = string.IsNullOrWhiteSpace(request.PrimaryGame) ? null : request.PrimaryGame.Trim(),
            CompanyName = string.IsNullOrWhiteSpace(request.CompanyName) ? null : request.CompanyName.Trim(),
            Interests = interests.Length == 0 ? null : string.Join(",", interests),
            PrimaryVertical = request.PrimaryVertical is null
                ? null
                : Enum.Parse<Vertical>(request.PrimaryVertical.Trim(), ignoreCase: true),
            ReferralCode = referral is null ? null : isMemberCode ? ReferralCodes.Normalise(referral) : referral
        };

        await _repository.AddAsync(entry, ct);

        // Confirmation email must not block or fail the signup itself - Brevo being down
        // shouldn't turn a successful waitlist join into a 500.
        try
        {
            await _emailService.SendWaitlistConfirmationAsync(entry.Email, entry.FullName, ct);
            entry.ConfirmationEmailSent = true;
            await _repository.UpdateAsync(entry, ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to send waitlist confirmation email to {Email}", entry.Email);
        }

        return new WaitlistSignupResponse
        {
            Id = entry.Id,
            Email = entry.Email,
            Message = "You're on the list! Check your email for confirmation.",
            ReferralCode = entry.OwnReferralCode
        };
    }

    public async Task<WaitlistCountResponse> GetCountAsync(CancellationToken ct = default)
    {
        var count = await _repository.CountAsync(ct);
        return new WaitlistCountResponse { Count = count };
    }

    public async Task<WaitlistSummaryResponse> GetSummaryAsync(CancellationToken ct = default)
    {
        var rows = await _repository.GetSummaryRowsAsync(ct);

        return new WaitlistSummaryResponse
        {
            Total = rows.Count,
            ByUserType = Enum.GetValues<UserType>().ToDictionary(
                type => type.ToString(), type => rows.Count(row => row.UserType == type)),
            ByInterest = WaitlistInterests.AllowedValues.ToDictionary(
                interest => interest,
                interest => rows.Count(row => (row.Interests?.Split(',',
                    StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    ?? Array.Empty<string>()).Contains(interest, StringComparer.OrdinalIgnoreCase))),
            TopGames = rows.Where(row => !string.IsNullOrWhiteSpace(row.PrimaryGame))
                .GroupBy(row => row.PrimaryGame!.Trim(), StringComparer.OrdinalIgnoreCase)
                .Select(group => new WaitlistGameCountDto { Game = group.Key, Count = group.Count() })
                .OrderByDescending(game => game.Count)
                .ThenBy(game => game.Game, StringComparer.OrdinalIgnoreCase)
                .Take(10)
                .ToList(),
            ByLegacyVertical = rows.Where(row => row.PrimaryVertical.HasValue)
                .GroupBy(row => row.PrimaryVertical!.Value)
                .ToDictionary(group => group.Key.ToString(), group => group.Count())
        };
    }

    public async Task<WaitlistExistsResponse> CheckExistsAsync(string email, CancellationToken ct = default)
    {
        var exists = await _repository.ExistsByEmailAsync(email.Trim().ToLowerInvariant(), ct);
        return new WaitlistExistsResponse { Exists = exists };
    }

    public async Task<PagedResult<WaitlistAdminEntryDto>> GetAdminListAsync(int page, int pageSize, CancellationToken ct = default)
    {
        var paged = await _repository.GetPagedAsync(page, pageSize, ct);

        return new PagedResult<WaitlistAdminEntryDto>
        {
            Total = paged.Total,
            Page = paged.Page,
            PageSize = paged.PageSize,
            Items = paged.Items.Select(e => new WaitlistAdminEntryDto
            {
                Id = e.Id,
                FullName = e.FullName,
                Email = e.Email,
                GamerTag = e.GamerTag,
                UserType = e.UserType.ToString(),
                PrimaryGame = e.PrimaryGame,
                CompanyName = e.CompanyName,
                Interests = e.Interests?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    ?? Array.Empty<string>(),
                PrimaryVertical = e.PrimaryVertical?.ToString(),
                ReferralCode = e.ReferralCode,
                Source = e.Source,
                OwnReferralCode = e.OwnReferralCode,
                ConfirmationEmailSent = e.ConfirmationEmailSent,
                CreatedAt = e.CreatedAt
            }).ToList()
        };
    }

    public async Task DeleteEntryAsync(Guid id, CancellationToken ct = default)
    {
        var entry = await _repository.GetByIdAsync(id, ct)
            ?? throw new NotFoundException("Waitlist entry", id);

        await _repository.DeleteAsync(entry, ct);
    }
}
