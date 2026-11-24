namespace LineBoard.Core.Services;

/// <summary>
/// The colour band a ticket is in. Ordered by urgency so a transition can be told apart from a
/// retreat: the age flash fires only when a card moves UP this list.
/// </summary>
public enum UrgencyBand { Normal = 0, Rush = 1, Warning = 2, Overdue = 3 }

/// <summary>
/// One-shot "prods" from the owner's spike (spike-strobe-timer.html): attention cues that fire ONCE at a
/// moment and then stay quiet, as opposed to a strobe. The gates here hold the per-card memory that
/// makes "once" true across the 1s refresh, a board rebuild, a snapshot restore and a recall; the
/// animations themselves live in the UI layer and only react to a token moving.
/// </summary>
public static class TicketProds
{
    public const int MinTimerPopSeconds = 5;
    public const int MaxTimerPopSeconds = 300;
    public const int TimerPopStep       = 5;
    public const int DefaultTimerPopSeconds = 30;

    public static int ClampTimerPopSeconds(int seconds)
    {
        var snapped = (int)Math.Round(seconds / (double)TimerPopStep) * TimerPopStep;
        return Math.Clamp(snapped, MinTimerPopSeconds, MaxTimerPopSeconds);
    }

    public static UrgencyBand Band(bool isRush, bool isWarning, bool isOverdue) =>
        isOverdue ? UrgencyBand.Overdue : isWarning ? UrgencyBand.Warning : isRush ? UrgencyBand.Rush : UrgencyBand.Normal;
}

/// <summary>
/// Timer pop: fires once each time a ticket's age crosses a multiple of N seconds (age > 0).
/// The spike tested <c>age % N == 0</c> on an animation frame; a 1s refresh can land on 29.98
/// then 31.02 and never see 30, so this keys on floor(age / N) changing instead. The first
/// observation only records where the card already is - a restored or recalled card that is
/// already past several boundaries does not fire a backlog.
/// </summary>
public sealed class TimerPopGate
{
    private long _lastKey = -1;
    private int  _lastInterval;

    /// <returns>True exactly once per interval boundary crossed while enabled.</returns>
    public bool Observe(double ageSeconds, int intervalSeconds)
    {
        if (intervalSeconds <= 0)            // off: forget, so re-enabling re-arms without a pop
        {
            _lastKey = -1;
            _lastInterval = 0;
            return false;
        }

        var key = ageSeconds <= 0 ? 0 : (long)Math.Floor(ageSeconds / intervalSeconds);

        if (_lastKey < 0 || _lastInterval != intervalSeconds)
        {
            _lastKey = key;                  // first sight, or N changed: baseline, no pop
            _lastInterval = intervalSeconds;
            return false;
        }

        if (key > _lastKey)
        {
            _lastKey = key;
            return true;
        }

        return false;
    }
}

/// <summary>
/// Age flash: fires once when a ticket's band moves to a MORE urgent colour (normal → warning,
/// warning → overdue, normal → rush, rush → warning...). The first observation baselines, so a
/// card constructed already past a threshold (app start, snapshot restore, recall - which makes a
/// new card) does not flash. A retreat (threshold raised in Settings) is recorded silently.
/// </summary>
public sealed class AgeFlashGate
{
    private UrgencyBand? _last;

    /// <returns>True exactly once per escalation while enabled.</returns>
    public bool Observe(UrgencyBand band, bool enabled)
    {
        if (!enabled)
        {
            _last = null;                    // off: forget, so re-enabling re-arms without a flash
            return false;
        }

        if (_last is null)
        {
            _last = band;
            return false;
        }

        var escalated = band > _last.Value;
        _last = band;
        return escalated;
    }

    /// <summary>Thresholds changed under the card: adopt the new band without flashing.</summary>
    public void Rebaseline(UrgencyBand band)
    {
        if (_last is not null) _last = band;
    }
}
