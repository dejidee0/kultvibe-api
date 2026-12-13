using KultVibe.Application.Common;

namespace KultVibe.Application.Admin;

/// <summary>Owner-editable security knobs (Admin → Security). Stored in AppSettings; no redeploy needed.</summary>
public sealed class SecuritySettingsDto
{
    /// <summary>Most SMS codes the whole platform may send per UTC day. Reaching it pauses SMS and alerts admins.</summary>
    public int SmsDailyCap { get; init; }
    public int SmsSentToday { get; init; }
    /// <summary>Alert when this many failed sign-ins happen inside the window.</summary>
    public int FailedLoginThreshold { get; init; }
    public int Unauthorized401Threshold { get; init; }
    public int Forbidden403Threshold { get; init; }
    public int TooMany429Threshold { get; init; }
    public int WindowMinutes { get; init; }
}

public sealed class UpdateSecuritySettingsRequest
{
    public int? SmsDailyCap { get; init; }
    public int? FailedLoginThreshold { get; init; }
    public int? Unauthorized401Threshold { get; init; }
    public int? Forbidden403Threshold { get; init; }
    public int? TooMany429Threshold { get; init; }
    public int? WindowMinutes { get; init; }
}

public interface ISecuritySettings
{
    Task<SecuritySettingsDto> GetAsync(CancellationToken ct = default);
    Task<SecuritySettingsDto> UpdateAsync(UpdateSecuritySettingsRequest request, AdminActor actor, CancellationToken ct = default);
}

/// <summary>The global daily SMS budget. False means: do not send, the cap is reached (admins were alerted).</summary>
public interface ISmsBudget
{
    Task<bool> TryUseAsync(CancellationToken ct = default);
}
