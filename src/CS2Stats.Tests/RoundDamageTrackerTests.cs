using CS2Stats.Plugin;

namespace CS2Stats.Tests;

public class RoundDamageTrackerTests
{
    private readonly RoundDamageTracker _tracker = new();

    [Fact]
    public void NonLethalHits_AreCounted()
    {
        _tracker.Hurt(1, 5, 30, 70);
        _tracker.Hurt(1, 6, 25, 75);
        Assert.Equal(55, _tracker.DealtBy(1));
    }

    [Fact]
    public void LethalHit_CountsOnlyTheHealthLeft()
    {
        _tracker.Hurt(1, 5, 60, 40);
        _tracker.Hurt(2, 5, 448, 0);
        Assert.Equal(60, _tracker.DealtBy(1));
        Assert.Equal(40, _tracker.DealtBy(2));
    }

    [Fact]
    public void UncreditedDamage_StillLowersTheVictimHealth()
    {
        _tracker.Hurt(null, 5, 80, 20);
        _tracker.Hurt(1, 5, 100, 0);
        Assert.Equal(20, _tracker.DealtBy(1));
    }

    [Fact]
    public void Reset_ForgetsTheRound()
    {
        _tracker.Hurt(1, 5, 100, 0);
        _tracker.Reset();
        Assert.Equal(0, _tracker.DealtBy(1));
        _tracker.Hurt(1, 5, 100, 0);
        Assert.Equal(100, _tracker.DealtBy(1));
    }
}
