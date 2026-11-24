namespace LineBoard.Core.Services;

/// <summary>
/// Optional POS back channel. An adapter polls its source and reconciles the result onto the
/// board (<see cref="IOrderService.ReconcileFeed"/>), enriching cards with what the ESC/POS printer
/// stream cannot carry (order type, paid/held/fired state, voids pulled after print). Off unless
/// <c>KdsSettings.PosFeed.Enabled</c>. The repository ships only <see cref="SamplePosFeed"/>.
/// </summary>
public interface IPosFeedService
{
    /// <summary>True once the poll loop is running.</summary>
    bool IsRunning { get; }

    /// <summary>Last connection/query error, if any. Null while healthy.</summary>
    string? LastError { get; }

    /// <summary>When the last successful poll completed (UTC). Null before the first.</summary>
    DateTime? LastPollUtc { get; }

    void Start();
    void Stop();

    /// <summary>Run one read/reconcile cycle now. Used by diagnostics and deployment smoke tests.</summary>
    Task PollOnceAsync(CancellationToken cancellationToken = default);

    /// <summary>Stop and restart (e.g. after the connection settings change).</summary>
    void Restart();
}
