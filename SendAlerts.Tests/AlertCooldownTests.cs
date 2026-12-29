using System.Diagnostics;
using SendAlerts.Services;

namespace SendAlerts.Tests;

public class AlertCooldownTests
{
    /// <summary>
    /// Moves a reservation into the past, so no test has to wait for a cooldown to expire
    /// </summary>
    private static void Age(AlertCooldown.Reservation? reservation, int seconds)
        => typeof(AlertCooldown.Reservation).GetProperty(nameof(AlertCooldown.Reservation.Timestamp))!
            .SetValue(reservation, Stopwatch.GetTimestamp() - seconds * Stopwatch.Frequency);

    [Theory]
    [InlineData(29, true)]
    [InlineData(31, false)]
    public void TryEnter_AfterThirtySeconds_DependsOnCooldownLength(int cooldownSeconds, bool expected)
    {
        var cooldown = new AlertCooldown();
        cooldown.TryEnter(cooldownSeconds, out _, out var first);
        Age(first, 30);

        Assert.Equal(expected, cooldown.TryEnter(cooldownSeconds, out var remaining, out _));
        Assert.InRange(remaining, TimeSpan.Zero, TimeSpan.FromSeconds(1));

        // A successful entry starts a new full window
        if (expected) Assert.False(cooldown.TryEnter(cooldownSeconds, out _, out _));
    }

    [Fact]
    public void Release_FailedAttempt_RestoresOriginalStartOfPreviousWindow()
    {
        var cooldown = new AlertCooldown();
        cooldown.TryEnter(60, out _, out var succeeded);
        Age(succeeded, 100);
        Assert.True(cooldown.TryEnter(60, out _, out var failed));

        cooldown.Release(failed);

        // 100 s have passed since the last success, not since the failed attempt
        Assert.False(cooldown.TryEnter(300, out var remaining, out _));
        Assert.InRange(remaining, TimeSpan.FromSeconds(190), TimeSpan.FromSeconds(200));
        Assert.True(cooldown.TryEnter(60, out _, out _));
    }

    [Fact]
    public void TryEnter_DuringCooldown_ReturnsFalseWithRemainingTime()
    {
        var cooldown = new AlertCooldown();

        Assert.True(cooldown.TryEnter(600, out var firstRemaining, out var first));
        Assert.Equal(TimeSpan.Zero, firstRemaining);
        Assert.NotNull(first);

        Assert.False(cooldown.TryEnter(600, out var remaining, out var second));
        Assert.Null(second);
        Assert.InRange(remaining, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(600));
    }

    [Fact]
    public void TryEnter_ZeroCooldown_NeverBlocks()
    {
        var cooldown = new AlertCooldown();

        Assert.True(cooldown.TryEnter(0, out _, out _));
        Assert.True(cooldown.TryEnter(0, out _, out _));
    }

    [Fact]
    public void Release_CurrentReservation_AllowsRetry()
    {
        var cooldown = new AlertCooldown();
        cooldown.TryEnter(600, out _, out var reservation);

        cooldown.Release(reservation);

        Assert.True(cooldown.TryEnter(600, out _, out _));
    }

    [Fact]
    public void Release_SupersededReservation_KeepsNewerWindow()
    {
        var cooldown = new AlertCooldown();
        cooldown.TryEnter(0, out _, out var older);
        cooldown.TryEnter(0, out _, out _);

        cooldown.Release(older);

        Assert.False(cooldown.TryEnter(600, out _, out _));
    }

    [Fact]
    public void Release_FailedAttempt_RestoresPreviousWindow()
    {
        var cooldown = new AlertCooldown();
        cooldown.TryEnter(0, out _, out _);
        cooldown.TryEnter(0, out _, out var failed);

        // The first attempt succeeded, so its window must survive, also when the failure is released twice
        cooldown.Release(failed);
        cooldown.Release(failed);

        Assert.False(cooldown.TryEnter(600, out _, out _));
    }

    [Fact]
    public void Release_Null_KeepsWindow()
    {
        var cooldown = new AlertCooldown();
        cooldown.TryEnter(600, out _, out _);

        cooldown.Release(null);

        Assert.False(cooldown.TryEnter(600, out _, out _));
    }

    [Fact]
    public void TryEnter_ParallelCallers_ExactlyOneWinsPerWindow()
    {
        const int threadCount = 8;
        const int rounds = 200;
        var cooldowns = Enumerable.Range(0, rounds).Select(_ => new AlertCooldown()).ToArray();
        var winners = new int[rounds];
        using var barrier = new Barrier(threadCount);

        var threads = Enumerable.Range(0, threadCount).Select(_ => new Thread(() =>
        {
            for (var round = 0; round < rounds; round++)
            {
                barrier.SignalAndWait();
                if (cooldowns[round].TryEnter(600, out var _, out var _))
                    Interlocked.Increment(ref winners[round]);
            }
        })).ToArray();
        foreach (var thread in threads) thread.Start();
        foreach (var thread in threads) thread.Join();

        Assert.All(winners, count => Assert.Equal(1, count));
    }
}
