using SendAlerts.Services;

namespace SendAlerts.Tests;

public class RestartBackoffTests
{
    // A monotonic clock does not start at zero
    private static readonly TimeSpan Start = TimeSpan.FromHours(5);

    private static TimeSpan At(double seconds) => Start + TimeSpan.FromSeconds(seconds);

    [Fact]
    public void ShouldLaunch_FirstCheckNotRunning_LaunchesImmediately()
    {
        var backoff = new RestartBackoff();

        Assert.True(backoff.ShouldLaunch(isRunning: false, At(0)));
        Assert.Equal(1, backoff.ConsecutiveLaunches);
    }

    [Fact]
    public void ShouldLaunch_TargetNeverStarts_FollowsSchedule()
    {
        var backoff = new RestartBackoff();
        var launches = new List<int>();

        for (var second = 0; second <= 1000; second++)
        {
            if (backoff.ShouldLaunch(isRunning: false, At(second)))
                launches.Add(second);
        }

        // Delays: 10 s, 30 s, 60 s, then 5 min each
        Assert.Equal([0, 10, 40, 100, 400, 700, 1000], launches);
        Assert.Equal(7, backoff.ConsecutiveLaunches);
    }

    [Fact]
    public void ShouldLaunch_Running_NeverLaunches()
    {
        var backoff = new RestartBackoff();

        for (var second = 0; second <= 200; second++)
            Assert.False(backoff.ShouldLaunch(isRunning: true, At(second)));

        Assert.Equal(0, backoff.ConsecutiveLaunches);
    }

    [Theory]
    [InlineData(59.9, false)]
    [InlineData(60, true)]
    public void ShouldLaunch_AfterRun_ResetsOnlyWhenStable(double runSeconds, bool expectReset)
    {
        var backoff = new RestartBackoff();
        backoff.ShouldLaunch(isRunning: false, At(0));
        backoff.ShouldLaunch(isRunning: false, At(10));
        backoff.ShouldLaunch(isRunning: false, At(40));
        backoff.ShouldLaunch(isRunning: false, At(100)); // next launch at 400
        Assert.Equal(4, backoff.ConsecutiveLaunches);

        backoff.ShouldLaunch(isRunning: true, At(101));
        backoff.ShouldLaunch(isRunning: true, At(101 + runSeconds));

        Assert.Equal(expectReset ? 0 : 4, backoff.ConsecutiveLaunches);
        // A crash after a stable run is restarted at once, a crash loop keeps waiting
        Assert.Equal(expectReset, backoff.ShouldLaunch(isRunning: false, At(170)));
    }

    [Fact]
    public void ShouldLaunch_AfterReset_ScheduleStartsFromFirstDelay()
    {
        var backoff = new RestartBackoff();
        backoff.ShouldLaunch(isRunning: false, At(0));
        backoff.ShouldLaunch(isRunning: false, At(10));
        backoff.ShouldLaunch(isRunning: true, At(11));
        backoff.ShouldLaunch(isRunning: true, At(71));

        Assert.True(backoff.ShouldLaunch(isRunning: false, At(72)));
        Assert.False(backoff.ShouldLaunch(isRunning: false, At(81)));
        Assert.True(backoff.ShouldLaunch(isRunning: false, At(82)));
    }

    [Fact]
    public void ShouldLaunch_CrashLoopSeenRunningBetweenLaunches_DoesNotAddUpRunTimes()
    {
        var backoff = new RestartBackoff();
        backoff.ShouldLaunch(isRunning: false, At(0));

        // Two 40 s runs with a crash in between are not one stable 60 s run
        backoff.ShouldLaunch(isRunning: true, At(1));
        backoff.ShouldLaunch(isRunning: true, At(41));
        Assert.True(backoff.ShouldLaunch(isRunning: false, At(42)));
        backoff.ShouldLaunch(isRunning: true, At(43));
        backoff.ShouldLaunch(isRunning: true, At(83));

        Assert.Equal(2, backoff.ConsecutiveLaunches);
    }
}
