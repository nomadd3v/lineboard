using System.Net.WebSockets;
using System.Text;
using LineBoard.Core.Enums;
using LineBoard.Core.Licensing;
using LineBoard.Core.Models;
using LineBoard.Core.Services;
using LineBoard.Core.Settings;

namespace LineBoard.Core.Relay;

/// <summary>
/// The browser board's view of a Windows KDS: a mirror of the last snapshot, exposed through the
/// same service interfaces the board's KdsViewModel already consumes (IOrderService,
/// ISettingsService, ILicenseService, IPrinterListenerService). That is what lets the browser
/// reuse MainView, every skin and every template unchanged.
///
/// Mutations do not change the truth here: each becomes a BoardCommand sent to the KDS. A few are
/// applied to the mirror at once as well (optimistically) so a tap shows immediately; the next
/// snapshot from the KDS is authoritative and overwrites them either way.
/// </summary>
public sealed class RemoteBoard
{
    private readonly object _lock = new();
    private readonly Dictionary<Guid, KdsOrder> _byId = new();
    private List<KdsOrder> _active = [];
    private List<KdsOrder> _deleted = [];
    private List<(string Name, int Count)> _allDay = [];
    private string _settingsJson = "";
    private RelayLicense? _lastLicense;
    private TimeSpan? _skew;

    /// <summary>Optional board-zoom override for this browser (?zoom=0.7), since the browser's
    /// screen is rarely the kiosk's. Null = use the KDS's own BOARD ZOOM.</summary>
    private readonly double? _zoomOverride;

    public RemoteBoard(double? zoomOverride = null)
    {
        _zoomOverride = zoomOverride is >= 0.5 and <= 2.0 ? zoomOverride : null;
        Orders   = new RemoteOrderService(this);
        Settings = new RemoteSettingsService();
        License  = new RemoteLicenseService();
        Listener = new RemoteListenerStatus();
        if (_zoomOverride is { } z) Settings.Current.UiScale = z;
    }

    public RemoteOrderService Orders { get; }
    public RemoteSettingsService Settings { get; }
    public RemoteLicenseService License { get; }
    public RemoteListenerStatus Listener { get; }

    /// <summary>Where commands go. Set by RemoteBoardClient while connected; null = offline (dropped).</summary>
    public Func<BoardCommand, bool>? Sender { get; set; }

    /// <summary>Orders changed (structure or item state). Raised on the receiving thread.</summary>
    public event Action? Changed;
    /// <summary>The KDS's settings changed (or this is the first snapshot of a connection).</summary>
    public event Action? SettingsChanged;
    public event Action? LicenseChanged;
    /// <summary>Connected / disconnected / listener health changed - the fault banner should re-read.</summary>
    public event Action? HealthChanged;

    public bool IsConnected => Listener.Connected;

    internal bool Send(BoardCommand cmd)
    {
        var sender = Sender;
        if (sender is null)
        {
            DiagnosticsLog.Info("relay", $"offline - dropped '{cmd.Op}'");
            return false;
        }
        return sender(cmd);
    }

    /// <summary>A connection opened or closed. Skew is per connection, and the first snapshot of
    /// every connection re-applies settings, theme and licence.</summary>
    public void SetConnected(bool connected)
    {
        lock (_lock)
        {
            _skew = null;
            if (connected) { _settingsJson = ""; _lastLicense = null; }
        }
        Listener.Connected = connected;
        HealthChanged?.Invoke();
    }

    /// <summary>Fold one snapshot into the mirror and raise what changed.</summary>
    public void ApplySnapshot(BoardSnapshot snap)
    {
        bool settingsChanged, licenseChanged, healthChanged;
        lock (_lock)
        {
            // Clock skew, once per connection (or when it drifts by more than 2s). Recomputing it
            // every snapshot would jitter CreatedAt by network latency, and the timer-pop gate
            // could then fire twice across one boundary.
            var skewNow = DateTime.UtcNow - snap.ServerNowUtc;
            if (_skew is null || (snap.ServerNowUtc != default && (skewNow - _skew.Value).Duration() > TimeSpan.FromSeconds(2)))
                _skew = snap.ServerNowUtc == default ? TimeSpan.Zero : skewNow;
            var skew = _skew.Value;

            var nextActive = new List<KdsOrder>(snap.Orders.Count);
            var seen = new HashSet<Guid>();
            foreach (var incoming in snap.Orders)
            {
                Shift(incoming, skew);
                seen.Add(incoming.Id);
                if (_byId.TryGetValue(incoming.Id, out var existing))
                {
                    CopyInto(existing, incoming);
                    nextActive.Add(existing);
                }
                else
                {
                    _byId[incoming.Id] = incoming;
                    nextActive.Add(incoming);
                }
            }
            foreach (var gone in _byId.Keys.Where(k => !seen.Contains(k)).ToList())
                _byId.Remove(gone);
            _active = nextActive;

            foreach (var d in snap.Deleted) Shift(d, skew);
            _deleted = snap.Deleted;
            _allDay = snap.AllDay.Select(a => (a.Name, a.Count)).ToList();

            var settingsJson = BoardRelayJson.Serialize(snap.Settings);
            settingsChanged = settingsJson != _settingsJson;
            if (settingsChanged)
            {
                _settingsJson = settingsJson;
                if (_zoomOverride is { } z) snap.Settings.UiScale = z;
                Settings.Current = snap.Settings;
            }

            licenseChanged = _lastLicense is null
                || _lastLicense.State != snap.License.State || _lastLicense.Watermark != snap.License.Watermark
                || _lastLicense.Blocked != snap.License.Blocked || _lastLicense.Expires != snap.License.Expires;
            _lastLicense = snap.License;
            if (licenseChanged) License.Set(snap.License);

            healthChanged = Listener.Apply(snap.Health);
        }

        // Settings first: a new skin must be in place before the cards are rebuilt under it.
        if (settingsChanged) SettingsChanged?.Invoke();
        if (licenseChanged)  LicenseChanged?.Invoke();
        if (healthChanged)   HealthChanged?.Invoke();
        Changed?.Invoke();
    }

    // Move the KDS's timestamps onto this browser's clock, so Elapsed (which reads UtcNow) agrees.
    private static void Shift(KdsOrder o, TimeSpan skew)
    {
        if (skew == TimeSpan.Zero) return;
        o.CreatedAt += skew;
        if (o.BumpedAt is { } b) o.BumpedAt = b + skew;
        if (o.FireAtUtc is { } f) o.FireAtUtc = f + skew;
    }

    // In place, because each rendered card holds its KdsOrder (and each item line its OrderItem)
    // by reference: replacing the object would leave the card painting the stale one.
    private static void CopyInto(KdsOrder t, KdsOrder s)
    {
        t.OrderNumber = s.OrderNumber; t.ServerName = s.ServerName; t.Destination = s.Destination;
        t.Status = s.Status; t.Priority = s.Priority; t.CreatedAt = s.CreatedAt; t.BumpedAt = s.BumpedAt;
        t.CookTimeMinutes = s.CookTimeMinutes; t.RoundNumber = s.RoundNumber; t.FireAtUtc = s.FireAtUtc;
        t.IsTicketComplete = s.IsTicketComplete; t.IsRemake = s.IsRemake;
        t.OrderTypeLabel = s.OrderTypeLabel; t.IsPaid = s.IsPaid; t.IsHeld = s.IsHeld;
        t.IsFired = s.IsFired; t.IsVoided = s.IsVoided; t.FromDbFeed = s.FromDbFeed; t.PosOrderId = s.PosOrderId;

        if (t.Items.Count != s.Items.Count) { t.Items = s.Items; return; }   // the card rebuilds its lines
        for (int i = 0; i < s.Items.Count; i++)
        {
            var ti = t.Items[i]; var si = s.Items[i];
            ti.Name = si.Name; ti.Quantity = si.Quantity; ti.Modifiers = si.Modifiers; ti.SeatLabel = si.SeatLabel;
            ti.IsVoided = si.IsVoided; ti.IsHeld = si.IsHeld; ti.IsPrinted = si.IsPrinted; ti.PosItemId = si.PosItemId;
            ti.IsBumped = si.IsBumped; ti.CompletionStage = si.CompletionStage;
            ti.ModifierCompletionStages = si.ModifierCompletionStages;
        }
    }

    // ── Read side for RemoteOrderService ──
    internal IReadOnlyList<KdsOrder> Active  { get { lock (_lock) return _active.ToList().AsReadOnly(); } }
    internal IReadOnlyList<KdsOrder> Deleted { get { lock (_lock) return _deleted.ToList().AsReadOnly(); } }
    internal IReadOnlyList<(string Name, int Count)> AllDay { get { lock (_lock) return _allDay.AsReadOnly(); } }
    internal KdsOrder? Find(Guid id) { lock (_lock) return _byId.GetValueOrDefault(id); }

    // ── Optimistic mirror edits (the next snapshot is authoritative) ──
    internal void LocalRemove(Guid id, bool toTrash)
    {
        lock (_lock)
        {
            if (!_byId.Remove(id, out var o)) return;
            _active = _active.Where(x => x.Id != id).ToList();
            if (toTrash) { o.Status = OrderStatus.Cancelled; _deleted = [.. _deleted, o]; }
        }
    }

    internal void LocalEdit(Guid id, Action<KdsOrder> edit)
    {
        lock (_lock) { if (_byId.TryGetValue(id, out var o)) edit(o); }
    }

    internal void LocalTrash(Func<List<KdsOrder>, List<KdsOrder>> edit)
    {
        lock (_lock) _deleted = edit(_deleted);
    }
}

/// <summary>IOrderService over a remote KDS. Reads come from the mirror; writes become commands.</summary>
public sealed class RemoteOrderService : IOrderService
{
    private readonly RemoteBoard _board;
    internal RemoteOrderService(RemoteBoard board) => _board = board;

    public IReadOnlyList<KdsOrder> GetActiveOrders() => _board.Active;   // the KDS runs auto-bump
    public KdsOrder? GetOrder(Guid id) => _board.Find(id);
    public IReadOnlyList<KdsOrder> GetDeletedOrders() => _board.Deleted;
    public IReadOnlyList<(string Name, int Count)> GetAllDayItems() => _board.AllDay;

    public void BumpOrder(Guid id)
    {
        if (_board.Send(new BoardCommand { Op = BoardOps.Bump, OrderId = id })) _board.LocalRemove(id, toTrash: false);
    }

    public void RecallLastBumped() => _board.Send(new BoardCommand { Op = BoardOps.Recall });

    public void UpdateStatus(Guid id, OrderStatus status)
    {
        if (_board.Send(new BoardCommand { Op = BoardOps.Status, OrderId = id, Status = status }))
            _board.LocalEdit(id, o => o.Status = status);
    }

    public void DeleteOrder(Guid id)
    {
        if (_board.Send(new BoardCommand { Op = BoardOps.Delete, OrderId = id })) _board.LocalRemove(id, toTrash: true);
    }

    public void RestoreDeleted(Guid id)
    {
        if (_board.Send(new BoardCommand { Op = BoardOps.Restore, OrderId = id }))
            _board.LocalTrash(d => d.Where(o => o.Id != id).ToList());
    }

    public void ClearDeleted()
    {
        if (_board.Send(new BoardCommand { Op = BoardOps.ClearDeleted })) _board.LocalTrash(_ => []);
    }

    public void BumpItem(Guid orderId, int itemIndex)
    {
        if (!_board.Send(new BoardCommand { Op = BoardOps.BumpItem, OrderId = orderId, ItemIndex = itemIndex })) return;
        bool wasOpen = false, finished = false;
        _board.LocalEdit(orderId, o =>
        {
            if (itemIndex < 0 || itemIndex >= o.Items.Count) return;
            wasOpen = !o.Items[itemIndex].IsBumped;
            o.Items[itemIndex].IsBumped = true;
            if (o.Items[itemIndex].CompletionStage == 0) o.Items[itemIndex].CompletionStage = 1;
            finished = OrderService.AllItemsDone(o);
        });
        // ITEM-BY-ITEM BUMP: the KDS completes the ticket on its side (same rule, the KDS's own
        // settings mirrored here); drop the card now rather than on the next snapshot.
        if (wasOpen && finished && _board.Settings.Current.ItemByItemBump)
            _board.LocalRemove(orderId, toTrash: false);
    }

    public bool AdvanceItemCompletion(Guid orderId, int itemIndex, bool isExpoStation)
    {
        if (!_board.Send(new BoardCommand { Op = BoardOps.AdvanceItem, OrderId = orderId, ItemIndex = itemIndex })) return false;
        bool changed = false;
        _board.LocalEdit(orderId, o =>
        {
            if (itemIndex < 0 || itemIndex >= o.Items.Count) return;
            var item = o.Items[itemIndex];
            int next = OrderService.AdvanceStage(item.CompletionStage, isExpoStation);
            if (next == item.CompletionStage) return;
            item.CompletionStage = next;
            item.IsBumped = next > 0;
            changed = true;
        });
        return changed;
    }

    public bool AdvanceModifierCompletion(Guid orderId, int itemIndex, int modifierIndex, bool isExpoStation)
    {
        if (!_board.Send(new BoardCommand
            { Op = BoardOps.AdvanceModifier, OrderId = orderId, ItemIndex = itemIndex, ModifierIndex = modifierIndex }))
            return false;
        bool changed = false;
        _board.LocalEdit(orderId, o =>
        {
            var item = o.Items.ElementAtOrDefault(itemIndex);
            if (item is null || modifierIndex < 0 || modifierIndex >= item.ModifierList.Length) return;
            var stages = item.ModifierCompletionStages.ToList();
            while (stages.Count <= modifierIndex) stages.Add(0);
            int next = OrderService.AdvanceStage(stages[modifierIndex], isExpoStation);
            if (next == stages[modifierIndex]) return;
            stages[modifierIndex] = next;
            item.ModifierCompletionStages = stages;
            changed = true;
        });
        return changed;
    }

    // A browser board has no ticket source of its own and nothing to persist.
    public void AddOrder(KdsOrder order) => DiagnosticsLog.Info("relay", "AddOrder ignored on a browser board");
    public void ReconcileFeed(IReadOnlyList<KdsOrder> feedOrders) { }
    public void Checkpoint() { }
    public int RestoreSnapshot() => 0;
}

/// <summary>The KDS's settings, as last received. Read-only: the Settings button is disabled.</summary>
public sealed class RemoteSettingsService : ISettingsService
{
    public KdsSettings Current { get; internal set; } = new();
    public bool IsReadOnly => true;
    public void Save() { }
    public void Reload() { }
}

/// <summary>Licensed-by-server: the browser shows exactly the KDS's licence state.</summary>
public sealed class RemoteLicenseService : ILicenseService
{
    // Until the first snapshot: no watermark and no lock - "waiting for the KDS" is not "unlicensed".
    public LicenseInfo Current { get; private set; } = new(LicenseState.Unlicensed, null, null, "", false);
    public LicenseInfo Refresh() => Current;

    internal void Set(RelayLicense l)
    {
        var state = Enum.TryParse<LicenseState>(l.State, out var s) ? s : LicenseState.Invalid;
        Current = new LicenseInfo(state, l.Customer, l.Expires, l.Watermark, l.Blocked);
    }
}

/// <summary>
/// Stands in for the printer listener so the board's existing fault banner tells the truth in a
/// browser: it reports the KDS's listener health, and "lost the KDS" while disconnected.
/// </summary>
public sealed class RemoteListenerStatus : IPrinterListenerService
{
#pragma warning disable CS0067   // never raised: the chime belongs to the KDS, not the browser mirror
    public event Action? OnOrderArrived;
#pragma warning restore CS0067
    private RelayHealth _health = new();
    internal bool Connected { get; set; }

    public bool IsStartRequested => true;
    public bool IsListening => Connected && _health.ListenerOk;
    public string? LastError => !Connected
        ? "browser board lost the KDS - reconnecting"
        : _health.ListenerOk ? null : _health.ListenerError ?? "on the KDS";
    public DateTime? LastTicketUtc => null;
    public int DroppedTickets => 0;
    public void Start() { }
    public void Stop() { }
    public void Restart() { }

    internal bool Apply(RelayHealth h)
    {
        bool changed = h.ListenerOk != _health.ListenerOk || h.ListenerError != _health.ListenerError;
        _health = h;
        return changed;
    }
}

/// <summary>
/// Keeps a browser board connected to its KDS: connect, receive snapshots, send commands,
/// reconnect forever with a short back-off. Commands are NEVER queued or resent across a
/// reconnect - item and modifier taps are toggles, so a resend would undo the tap.
/// </summary>
public sealed class RemoteBoardClient
{
    private readonly Uri _uri;
    private readonly RemoteBoard _board;
    private readonly SemaphoreSlim _sendLock = new(1, 1);

    public RemoteBoardClient(Uri uri, RemoteBoard board)
    {
        _uri = uri;
        _board = board;
    }

    /// <summary>ws(s)://host:port/board/ws for the page this board was loaded from.</summary>
    public static Uri SocketUriFor(Uri page)
    {
        var b = new UriBuilder(page)
        {
            Scheme = page.Scheme == Uri.UriSchemeHttps ? "wss" : "ws",
            Path = "/board/ws",
            Query = "",
            Fragment = "",
        };
        return b.Uri;
    }

    /// <summary>
    /// The board PIN session ended (the PIN changed, or the board was turned off and on): the
    /// browser host reloads the page, which lands on the PIN screen. Called once; the loop stops.
    /// </summary>
    public Action? SignedOut { get; set; }

    /// <summary>
    /// Asked after a couple of failed connects, because a browser cannot see WHY a WebSocket was
    /// refused: true = still signed in (the KDS is just unreachable), false = signed out (401),
    /// null = could not tell. The browser host answers it with a GET of /board/session.
    /// </summary>
    public Func<Task<bool?>>? SessionCheck { get; set; }

    /// <summary>Extra socket options (tests send the session cookie; a browser sends it itself).</summary>
    public Action<ClientWebSocketOptions>? ConfigureSocket { get; set; }

    public async Task RunAsync(CancellationToken ct)
    {
        int failures = 0;
        while (!ct.IsCancellationRequested)
        {
            using var socket = new ClientWebSocket();
            bool signedOut = false;
            try
            {
                ConfigureSocket?.Invoke(socket.Options);
                await socket.ConnectAsync(_uri, ct);
                failures = 0;
                _board.Sender = cmd => { _ = SendAsync(socket, cmd); return true; };
                _board.SetConnected(true);
                await ReceiveLoop(socket, ct);
                signedOut = (int?)socket.CloseStatus == BoardRelay.SignInAgainCloseCode;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex) { failures++; DiagnosticsLog.Info("relay", $"connection lost: {ex.Message}"); }
            finally
            {
                _board.Sender = null;   // anything tapped while offline is dropped, never replayed
                _board.SetConnected(false);
            }

            if (!signedOut && failures >= 2 && SessionCheck is { } check)
            {
                bool? ok = null;
                try { ok = await check(); } catch { /* unreachable: keep retrying */ }
                signedOut = ok == false;
            }
            if (signedOut)
            {
                DiagnosticsLog.Info("relay", "board session ended; back to the PIN screen");
                SignedOut?.Invoke();
                return;
            }

            try { await Task.Delay(TimeSpan.FromSeconds(2), ct); } catch (OperationCanceledException) { break; }
        }
    }

    private async Task ReceiveLoop(ClientWebSocket socket, CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        using var message = new MemoryStream();
        while (socket.State == WebSocketState.Open && !ct.IsCancellationRequested)
        {
            var result = await socket.ReceiveAsync(buffer, ct);
            if (result.MessageType == WebSocketMessageType.Close) return;
            message.Write(buffer, 0, result.Count);
            if (!result.EndOfMessage) continue;

            var json = Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
            message.SetLength(0);
            BoardSnapshot? snap = null;
            try { snap = BoardRelayJson.DeserializeSnapshot(json); }
            catch (Exception ex) { DiagnosticsLog.Info("relay", $"bad snapshot: {ex.Message}"); }
            if (snap is null) continue;
            if (snap.Version != BoardRelayJson.ProtocolVersion)
                DiagnosticsLog.Info("relay", $"protocol {snap.Version} != {BoardRelayJson.ProtocolVersion}; the KDS and this board were built apart");
            _board.ApplySnapshot(snap);
        }
    }

    private async Task SendAsync(ClientWebSocket socket, BoardCommand cmd)
    {
        try
        {
            var bytes = Encoding.UTF8.GetBytes(BoardRelayJson.Serialize(cmd));
            await _sendLock.WaitAsync();
            try
            {
                if (socket.State == WebSocketState.Open)
                    await socket.SendAsync(bytes, WebSocketMessageType.Text, true, CancellationToken.None);
            }
            finally { _sendLock.Release(); }
        }
        catch (Exception ex) { DiagnosticsLog.Info("relay", $"send '{cmd.Op}' failed: {ex.Message}"); }
    }
}
