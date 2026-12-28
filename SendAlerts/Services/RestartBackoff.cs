using System;

namespace SendAlerts.Services;

/// <summary>
/// Decides when the Watchdog may (re)launch the main app, so a crash-looping app is not
/// restarted on every check. Pure logic: the caller supplies a monotonic time. Not thread-safe.
/// </summary>
public sealed class RestartBackoff
{
    /// <summary>
    /// The target must be seen running for this long before the launch count is reset.
    /// A crash-looping app also holds its mutex briefly, so one sighting is not enough.
    /// </summary>
    public static readonly TimeSpan StableRunTime = TimeSpan.FromSeconds(60);

    private static readonly TimeSpan[] Delays =
    [
        TimeSpan.FromSeconds(10),
        TimeSpan.FromSeconds(30),
        TimeSpan.FromSeconds(60),
        TimeSpan.FromMinutes(5)
    ];

    private TimeSpan? _runningSince;
    private TimeSpan _nextLaunchAllowed = TimeSpan.MinValue;

    /// <summary>
    /// Launches since the target last ran for <see cref="StableRunTime"/>
    /// </summary>
    public int ConsecutiveLaunches { get; private set; }

    /// <summary>
    /// Report one check of the target.
    /// </summary>
    /// <param name="isRunning">Whether the target is running now</param>
    /// <param name="now">Current monotonic time, never earlier than in the previous call</param>
    /// <returns>true if the target should be launched now; the launch is then already counted</returns>
    public bool ShouldLaunch(bool isRunning, TimeSpan now)
    {
        if (isRunning)
        {
            _runningSince ??= now;
            if (now - _runningSince.Value >= StableRunTime)
            {
                ConsecutiveLaunches = 0;
                _nextLaunchAllowed = TimeSpan.MinValue;
            }
            return false;
        }

        _runningSince = null;
        if (now < _nextLaunchAllowed) return false;

        _nextLaunchAllowed = now + Delays[Math.Min(ConsecutiveLaunches, Delays.Length - 1)];
        ConsecutiveLaunches++;
        return true;
    }
}
