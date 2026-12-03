namespace KultVibe.Domain.Admin;

/// <summary>Every admin action, append-only.</summary>
public class AuditLog
{
    public long Id { get; set; }
    /// <summary>Null when the action came through the Phase 1 Basic credentials.</summary>
    public Guid? ActorUserId { get; set; }
    public string Action { get; set; } = string.Empty;
    public string EntityType { get; set; } = string.Empty;
    public string? EntityId { get; set; }
    /// <summary>Short JSON summary. Never secrets, codes or full phone numbers.</summary>
    public string? Details { get; set; }
    public string? Ip { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>Owner-editable settings that must not live in code.</summary>
public class AppSetting
{
    public const string FoundingMembersLimit = "FoundingMembers:Limit";
    public const int FoundingMembersDefaultLimit = 1000;

    public string Key { get; set; } = string.Empty;
    public string Value { get; set; } = string.Empty;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public Guid? UpdatedByUserId { get; set; }
}

/// <summary>One AI call (Phase 2 ships the table only; no AI feature calls it yet).</summary>
public class AiUsage
{
    public long Id { get; set; }
    public string Feature { get; set; } = string.Empty;
    public Guid? UserId { get; set; }
    public string? Model { get; set; }
    public int InputTokens { get; set; }
    public int OutputTokens { get; set; }
    public decimal CostUsd { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>Monthly budget and kill switch per AI feature.</summary>
public class AiBudget
{
    public string Feature { get; set; } = string.Empty;
    public decimal MonthlyLimitUsd { get; set; }
    /// <summary>Kill switch: false stops the feature immediately.</summary>
    public bool Enabled { get; set; }
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public Guid? UpdatedByUserId { get; set; }
}

/// <summary>A delivery report from the SMS provider, stored once per (message, status).</summary>
public class SmsDeliveryEvent
{
    public long Id { get; set; }
    public string Provider { get; set; } = "termii";
    public string MessageId { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public Guid? OtpCodeId { get; set; }
    public DateTime ReceivedAt { get; set; } = DateTime.UtcNow;
}
