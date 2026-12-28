using System;
using System.Diagnostics;

namespace SendAlerts.Services;

/// <summary>
/// Thread-safe cooldown shared by the alert actions.
/// Uses a monotonic timestamp, so wall clock changes (DST, NTP) cannot suppress alerts.
/// </summary>
internal sealed class AlertCooldown
{
    private readonly object _lock = new();
    private Reservation? _current;

    /// <summary>
    /// Reserve the cooldown window. Returns false while a previous reservation is still active.
    /// </summary>
    public bool TryEnter(int cooldownSeconds, out TimeSpan remaining, out Reservation? reservation)
    {
        lock (_lock)
        {
            if (_current != null)
            {
                remaining = TimeSpan.FromSeconds(cooldownSeconds) - Stopwatch.GetElapsedTime(_current.Timestamp);
                if (remaining > TimeSpan.Zero)
                {
                    reservation = null;
                    return false;
                }
            }

            remaining = TimeSpan.Zero;
            reservation = new Reservation(Stopwatch.GetTimestamp(), _current?.Timestamp);
            _current = reservation;
            return true;
        }
    }

    /// <summary>
    /// Give the window back after a failed attempt so a retry is not skipped.
    /// Does nothing if another call has reserved the window since.
    /// </summary>
    public void Release(Reservation? reservation)
    {
        lock (_lock)
        {
            if (reservation != null && ReferenceEquals(_current, reservation))
            {
                _current = reservation.PreviousTimestamp is { } previous ? new Reservation(previous, null) : null;
            }
        }
    }

    internal sealed record Reservation(long Timestamp, long? PreviousTimestamp);
}
