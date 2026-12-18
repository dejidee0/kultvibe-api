using KultVibe.Domain.Exceptions;

namespace KultVibe.Domain.Compete;

/// <summary>The lifecycle stages the API and screens show (CMP-05 to CMP-10).</summary>
public enum TournamentStage
{
    Draft = 1,
    /// <summary>Registration open.</summary>
    Published = 2,
    RegistrationClosed = 3,
    CheckIn = 4,
    Live = 5,
    Completed = 6,
    Cancelled = 7,
}

/// <summary>
/// Tournament state machine: Draft → Published → RegistrationClosed → CheckIn → Live → Completed,
/// and Cancelled from any stage before Completed. Every other move is refused.
/// </summary>
public static class TournamentLifecycle
{
    private static readonly IReadOnlyDictionary<TournamentStage, TournamentStage[]> Allowed = new Dictionary<TournamentStage, TournamentStage[]>
    {
        [TournamentStage.Draft] = new[] { TournamentStage.Published, TournamentStage.Cancelled },
        [TournamentStage.Published] = new[] { TournamentStage.RegistrationClosed, TournamentStage.Cancelled },
        [TournamentStage.RegistrationClosed] = new[] { TournamentStage.CheckIn, TournamentStage.Cancelled },
        [TournamentStage.CheckIn] = new[] { TournamentStage.Live, TournamentStage.Cancelled },
        [TournamentStage.Live] = new[] { TournamentStage.Completed, TournamentStage.Cancelled },
        [TournamentStage.Completed] = Array.Empty<TournamentStage>(),
        [TournamentStage.Cancelled] = Array.Empty<TournamentStage>(),
    };

    public static IReadOnlyCollection<TournamentStage> AllowedFrom(TournamentStage from) => Allowed[from];

    public static bool CanMove(TournamentStage from, TournamentStage to) => Allowed[from].Contains(to);

    public static TournamentStage StageOf(TournamentStatus status) => status switch
    {
        TournamentStatus.Draft => TournamentStage.Draft,
        TournamentStatus.Open => TournamentStage.Published,
        TournamentStatus.RegistrationClosed => TournamentStage.RegistrationClosed,
        TournamentStatus.CheckIn => TournamentStage.CheckIn,
        TournamentStatus.InProgress => TournamentStage.Live,
        TournamentStatus.Completed => TournamentStage.Completed,
        TournamentStatus.Cancelled => TournamentStage.Cancelled,
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, null),
    };

    public static TournamentStatus StatusOf(TournamentStage stage) => stage switch
    {
        TournamentStage.Draft => TournamentStatus.Draft,
        TournamentStage.Published => TournamentStatus.Open,
        TournamentStage.RegistrationClosed => TournamentStatus.RegistrationClosed,
        TournamentStage.CheckIn => TournamentStatus.CheckIn,
        TournamentStage.Live => TournamentStatus.InProgress,
        TournamentStage.Completed => TournamentStatus.Completed,
        TournamentStage.Cancelled => TournamentStatus.Cancelled,
        _ => throw new ArgumentOutOfRangeException(nameof(stage), stage, null),
    };

    /// <summary>Moves the tournament or throws a business-rule error naming both stages.</summary>
    public static void Move(Tournament t, TournamentStage to, DateTime now)
    {
        var from = t.Stage;
        if (!CanMove(from, to)) throw new BusinessRuleException($"A tournament cannot go from {Label(from)} to {Label(to)}");
        t.Status = StatusOf(to);
        switch (to)
        {
            case TournamentStage.Published: t.PublishedAt ??= now; break;
            case TournamentStage.Live: t.LiveAt = now; break;
            case TournamentStage.Completed: t.CompletedAt = now; t.IsFeatured = false; break;
            case TournamentStage.Cancelled: t.CancelledAt = now; t.IsFeatured = false; break;
        }
    }

    public static string Label(TournamentStage stage) => stage switch
    {
        TournamentStage.Draft => "Draft",
        TournamentStage.Published => "Registration open",
        TournamentStage.RegistrationClosed => "Registration closed",
        TournamentStage.CheckIn => "Check-in",
        TournamentStage.Live => "Live",
        TournamentStage.Completed => "Completed",
        TournamentStage.Cancelled => "Cancelled",
        _ => stage.ToString(),
    };

    /// <summary>Stages where the public can see the tournament (everything but Draft).</summary>
    public static bool IsPublic(TournamentStatus status) => status != TournamentStatus.Draft;

    /// <summary>Statuses shown as "upcoming or running" in lists.</summary>
    public static readonly TournamentStatus[] Active =
    {
        TournamentStatus.Open, TournamentStatus.RegistrationClosed, TournamentStatus.CheckIn, TournamentStatus.InProgress,
    };
}
