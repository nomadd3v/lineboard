using LineBoard.Core.Models;

namespace LineBoard.Core.Services;

/// <summary>
/// Demo <see cref="IPosFeedService"/>: no external system is contacted. While enabled it drips the
/// synthetic <see cref="TestTickets"/> scenarios onto the board every <c>PollSeconds</c>, so the
/// whole pipeline (parser -> order service -> board) can be seen running with no POS and no printer.
/// A real POS adapter replaces this class in DI; see docs/ARCHITECTURE.md.
/// </summary>
public sealed class SamplePosFeed : IPosFeedService
{
    private const int MaxOnBoard = 8;

    private readonly IOrderService _orders;
    private readonly ISettingsService _settings;
    private CancellationTokenSource _cts = new();
    private Task? _loop;
    private int _next;

    public SamplePosFeed(IOrderService orders, ISettingsService settings)
    {
        _orders = orders;
        _settings = settings;
    }

    public bool IsRunning { get; private set; }
    public string? LastError { get; private set; }
    public DateTime? LastPollUtc { get; private set; }

    public void Start()
    {
        if (!_settings.Current.PosFeed.Enabled) return;
        if (_loop is { IsCompleted: false }) return;
        _cts = new CancellationTokenSource();
        IsRunning = true;
        _loop = Task.Run(() => RunAsync(_cts.Token));
    }

    public void Stop()
    {
        IsRunning = false;
        _cts.Cancel();
    }

    public void Restart()
    {
        Stop();
        try { _loop?.Wait(TimeSpan.FromSeconds(2)); } catch { /* cancellation surfaces here */ }
        _loop = null;
        Start();
    }

    private async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await PollOnceAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
            catch (Exception ex) { LastError = ex.Message; DiagnosticsLog.Error("posfeed", ex); }

            try { await Task.Delay(TimeSpan.FromSeconds(Math.Max(1, _settings.Current.PosFeed.PollSeconds)), ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
        IsRunning = false;
    }

    /// <summary>Emit one synthetic ticket (up to <see cref="MaxOnBoard"/> on the board at a time).</summary>
    public Task PollOnceAsync(CancellationToken cancellationToken = default)
    {
        if (_orders.GetActiveOrders().Count < MaxOnBoard)
        {
            var scenarios = TestTickets.All;
            var s = scenarios[_next++ % scenarios.Count];
            var order = EscPosParser.Parse(s.Data);
            if (order is not null)
            {
                order.OrderNumber = $"S-{1000 + _next}";
                _orders.AddOrder(order);
            }
        }
        LastError = null;
        LastPollUtc = DateTime.UtcNow;
        return Task.CompletedTask;
    }
}
