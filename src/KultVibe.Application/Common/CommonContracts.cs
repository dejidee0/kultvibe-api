namespace KultVibe.Application.Common;

/// <summary>Handles one kind of domain event in-process, after the change that raised it is saved.</summary>
public interface IDomainEventHandler<in TEvent>
{
    Task HandleAsync(TEvent domainEvent, CancellationToken ct = default);
}

public interface IDomainEvents
{
    /// <summary>Runs every handler; a failing handler is logged and never undoes the saved change.</summary>
    Task PublishAsync<TEvent>(TEvent domainEvent, CancellationToken ct = default);
}

/// <summary>Pushes to a signed-in user's SignalR group (user:{id}), or to a scoped group (TDD section 6).</summary>
public interface IRealtimePublisher
{
    public const string NotificationReceived = "NotificationReceived";
    public const string MatchConfirmed = "MatchConfirmed";
    // Prompt 6: tournament engine events.
    public const string BracketUpdated = "BracketUpdated";
    public const string MatchReady = "MatchReady";
    public const string TournamentStatusChanged = "TournamentStatusChanged";
    public const string MatchResultSubmitted = "MatchResultSubmitted";
    public const string DisputeRaised = "DisputeRaised";
    public const string SlaWarning = "SlaWarning";
    public const string DisputeResolved = "DisputeResolved";

    Task ToUserAsync(Guid userId, string method, object payload, CancellationToken ct = default);

    /// <summary>Groups are joined through hub methods that authorise every join on the server.</summary>
    Task ToGroupAsync(string group, string method, object payload, CancellationToken ct = default) => Task.CompletedTask;
}

/// <summary>SignalR group names (TDD section 6).</summary>
public static class RealtimeGroups
{
    public static string User(Guid id) => $"user:{id:D}";
    public static string Tournament(Guid id) => $"tournament:{id:D}";
    public static string Match(Guid id) => $"match:{id:D}";
    public const string Referees = "referees";
    public static string Dispute(Guid id) => $"dispute:{id:D}";
}

/// <summary>Adds an audit row to the current unit of work; it is saved with the action it records.</summary>
public interface IAuditTrail
{
    void Record(Guid? actorUserId, string action, string entityType, string? entityId, object? details = null, string? ip = null);
}

/// <summary>Plain transactional emails (match results, tournament reminders).</summary>
public interface INotificationEmailSender
{
    Task SendAsync(string toEmail, string? toName, string subject, string title, string body, string? link, CancellationToken ct = default);

    /// <summary>J9 layout: headline, tournament and round, the two sides, a note and the match-room button.</summary>
    Task SendMatchAsync(string toEmail, string? toName, string subject, MatchEmailCard card, string? link, CancellationToken ct = default)
        => SendAsync(toEmail, toName, subject, card.Headline, $"{card.Context}. {card.SideA} vs {card.SideB}. {card.Note}", link, ct);
}

/// <summary>Content for the J9 match email (match ready, results, disputes and rulings).</summary>
public sealed record MatchEmailCard(string Headline, string Context, string SideA, string SideB, string Note, string Button = "Open match room");

public sealed record SmsSendResult(bool Accepted, string? MessageId);

/// <summary>Sends one SMS. Implementations never log the message text or the full number.</summary>
public interface ISmsSender
{
    Task<SmsSendResult> SendAsync(string phone234, string message, CancellationToken ct = default);
}

/// <summary>
/// Security alerts by email to every admin (through Brevo). Each kind is sent at most once per hour;
/// every alert is also written to the audit log.
/// </summary>
public interface ISecurityAlerts
{
    public const string OtpCapReached = "otp-cap";
    public const string RoleChange = "role-change";
    public const string AdminSignIn = "admin-sign-in";
    public const string WebhookSignature = "webhook-signature";
    public const string Spike = "spike";

    /// <param name="dedupeKey">Alerts with the same kind and key inside an hour are sent once.</param>
    Task RaiseAsync(string kind, string subject, string detail, string? dedupeKey = null, CancellationToken ct = default);
}

/// <summary>Who is calling an admin endpoint, for the audit log.</summary>
public sealed record AdminActor(Guid? UserId, string? Ip);

public sealed class PageQuery
{
    public int Page { get; init; } = 1;
    public int PageSize { get; init; } = 20;

    public (int Page, int PageSize) Normalised(int max = 50)
        => (Math.Max(1, Page), Math.Clamp(PageSize, 1, max));
}
