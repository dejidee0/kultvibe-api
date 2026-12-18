using KultVibe.Domain.Compete;
using KultVibe.Domain.Exceptions;

namespace KultVibe.Api.Tests.Unit;

/// <summary>Prompt 6 A1: every allowed and every forbidden lifecycle move.</summary>
public class TournamentLifecycleTests
{
    public static IEnumerable<object[]> AllPairs()
        => from a in Enum.GetValues<TournamentStage>() from b in Enum.GetValues<TournamentStage>() select new object[] { a, b };

    private static readonly HashSet<(TournamentStage, TournamentStage)> Allowed = new()
    {
        (TournamentStage.Draft, TournamentStage.Published), (TournamentStage.Published, TournamentStage.RegistrationClosed),
        (TournamentStage.RegistrationClosed, TournamentStage.CheckIn), (TournamentStage.CheckIn, TournamentStage.Live),
        (TournamentStage.Live, TournamentStage.Completed),
        (TournamentStage.Draft, TournamentStage.Cancelled), (TournamentStage.Published, TournamentStage.Cancelled),
        (TournamentStage.RegistrationClosed, TournamentStage.Cancelled), (TournamentStage.CheckIn, TournamentStage.Cancelled),
        (TournamentStage.Live, TournamentStage.Cancelled),
    };

    [Theory]
    [MemberData(nameof(AllPairs))]
    public void Only_the_documented_moves_are_allowed(TournamentStage from, TournamentStage to)
    {
        var t = new Tournament { Status = TournamentLifecycle.StatusOf(from) };
        var now = new DateTime(2026, 12, 18, 12, 0, 0, DateTimeKind.Utc);
        if (Allowed.Contains((from, to)))
        {
            TournamentLifecycle.Move(t, to, now);
            Assert.Equal(to, t.Stage);
            if (to == TournamentStage.Live) Assert.Equal(now, t.LiveAt);
            if (to == TournamentStage.Cancelled) { Assert.Equal(now, t.CancelledAt); Assert.False(t.IsFeatured); }
        }
        else
        {
            var error = Assert.Throws<BusinessRuleException>(() => TournamentLifecycle.Move(t, to, now));
            Assert.Contains("cannot go from", error.Message);
            Assert.Equal(from, t.Stage);
        }
    }

    [Fact]
    public void Stored_status_names_map_to_stages_both_ways()
    {
        Assert.Equal(TournamentStage.Published, TournamentLifecycle.StageOf(TournamentStatus.Open));
        Assert.Equal(TournamentStage.Live, TournamentLifecycle.StageOf(TournamentStatus.InProgress));
        foreach (var stage in Enum.GetValues<TournamentStage>()) Assert.Equal(stage, TournamentLifecycle.StageOf(TournamentLifecycle.StatusOf(stage)));
    }
}
