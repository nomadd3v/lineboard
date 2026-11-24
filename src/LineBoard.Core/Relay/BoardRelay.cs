using System.Net.WebSockets;
using System.Text;
using LineBoard.Core.Enums;
using LineBoard.Core.Licensing;
using LineBoard.Core.Services;
using LineBoard.Core.ViewModels;

namespace LineBoard.Core.Relay;

/// <summary>
/// The Windows-KDS side of the browser board. WebSettingsServer upgrades /board/ws to a WebSocket
/// and hands it here; this pushes the board to every connected browser and applies the commands
/// they send to the real OrderService.
/// </summary>
public interface IBoardRelay
{
    /// <summary>Live read of KdsSettings.BrowserBoardEnabled.</summary>
    bool Enabled { get; }

    /// <summary>
    /// How commands reach the OrderService. The desktop app points this at its UI thread and
    /// refreshes the board afterwards (the board's tick only rebuilds when ids or statuses
    /// change, so an item tap from a browser would otherwise never show on the kiosk). Default:
    /// apply inline on the socket thread (OrderService is internally locked).
    /// </summary>
    Action<Action>? Dispatch { get; set; }

    /// <summary>
    /// Serve one connected browser until it leaves, the board is turned off, or Stop().
    /// <paramref name="stillAuthorized"/> is re-checked on every poll and before every command:
    /// once it answers false (the board PIN changed) the browser is closed with
    /// <see cref="BoardRelay.SignInAgainCloseCode"/>, which sends it back to the PIN screen.
    /// </summary>
    Task RunClientAsync(WebSocket socket, CancellationToken ct, Func<bool>? stillAuthorized = null);

    int ClientCount { get; }

    void Stop();
}

public sealed class BoardRelay : IBoardRelay
{
    /// <summary>More than this many browser boards on one KDS is a misconfiguration, not a kitchen.</summary>
    public const int MaxClients = 8;

    /// <summary>Close code for "your board PIN session is no longer valid" (4000-4999 = application).</summary>
    public const int SignInAgainCloseCode = 4401;

    private const int MaxCommandBytes = 16 * 1024;
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(10);

    private readonly IOrderService _orders;
    private readonly ISettingsService _settings;
    private readonly ILicenseService? _license;
    private readonly IPrinterListenerService? _listener;

    private readonly object _gate = new();
    private readonly List<Client> _clients = [];
    private CancellationTokenSource? _loopCts;
    private Task? _loop;
    private string _lastFingerprint = "";
    private DateTime _lastSentUtc = DateTime.MinValue;

    public BoardRelay(IOrderService orders, ISettingsService settings,
        ILicenseService? license = null, IPrinterListenerService? listener = null)
    {
        _orders = orders;
        _settings = settings;
        _license = license;
        _listener = listener;
    }

    public bool Enabled => _settings.Current.BrowserBoardEnabled;
    public Action<Action>? Dispatch { get; set; }

    public int ClientCount { get { lock (_gate) return _clients.Count; } }

    private sealed class Client(WebSocket socket, Func<bool>? stillAuthorized)
    {
        public WebSocket Socket { get; } = socket;
        public Func<bool>? StillAuthorized { get; } = stillAuthorized;
        public int Revoked;   // 1 once the sign-in-again close has been started
        public bool Authorized
        {
            get
            {
                try { return StillAuthorized?.Invoke() ?? true; }
                catch { return false; }   // fail closed
            }
        }
        public SemaphoreSlim SendLock { get; } = new(1, 1);   // one SendAsync at a time per socket
    }

    public async Task RunClientAsync(WebSocket socket, CancellationToken ct, Func<bool>? stillAuthorized = null)
    {
        var client = new Client(socket, stillAuthorized);
        lock (_gate)
        {
            if (_clients.Count >= MaxClients)
            {
                client = null;
            }
            else
            {
                _clients.Add(client);
                EnsureLoop();
            }
        }
        if (client is null)
        {
            await CloseQuietly(socket, WebSocketCloseStatus.PolicyViolation, "too many browser boards");
            return;
        }

        try
        {
            // First paint: the current board, immediately - never make a new screen wait a tick.
            var json = BuildPayload(DateTime.UtcNow, out _);
            if (json is not null) await SendAsync(client, json, ct);

            var buffer = new byte[4096];
            using var message = new MemoryStream();
            while (!ct.IsCancellationRequested && socket.State == WebSocketState.Open)
            {
                var result = await socket.ReceiveAsync(buffer, ct);
                if (result.MessageType == WebSocketMessageType.Close) break;
                message.Write(buffer, 0, result.Count);
                if (message.Length > MaxCommandBytes) break;              // hostile or broken client
                if (!result.EndOfMessage) continue;

                if (!client.Authorized)
                {
                    await RevokeAsync(client);   // never act on a command from a revoked session
                    break;
                }
                if (result.MessageType == WebSocketMessageType.Text && Enabled)
                {
                    var text = Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
                    BoardCommand? cmd = null;
                    try { cmd = BoardRelayJson.DeserializeCommand(text); } catch { /* ignore junk */ }
                    if (cmd is not null) DispatchCommand(cmd);
                }
                message.SetLength(0);
            }
        }
        catch (OperationCanceledException) { }   // normal shutdown / Stop()
        catch (WebSocketException) { }          // browser tab closed / network dropped
        catch (Exception ex) { DiagnosticsLog.Info("relay", $"client error (ignored): {ex.Message}"); }
        finally
        {
            lock (_gate) _clients.Remove(client);
            await CloseQuietly(socket, WebSocketCloseStatus.NormalClosure, "bye");
        }
    }

    private void DispatchCommand(BoardCommand cmd)
    {
        void Apply()
        {
            try
            {
                bool expo = StationRoleLabels.IsExpo(_settings.Current.StationRole);
                if (!ApplyCommand(cmd, _orders, expo))
                    DiagnosticsLog.Info("relay", $"ignored command '{cmd.Op}'");
            }
            catch (Exception ex) { DiagnosticsLog.Info("relay", $"command '{cmd.Op}' failed: {ex.Message}"); }
        }

        var dispatch = Dispatch;
        if (dispatch is null) Apply(); else dispatch(Apply);
    }

    /// <summary>
    /// Apply one browser command to the real OrderService. The station role is the KDS's own
    /// (the browser is a screen of this station, not a station of its own). Returns false for an
    /// unknown op or a command missing its target. Pure, for tests.
    /// </summary>
    public static bool ApplyCommand(BoardCommand cmd, IOrderService orders, bool isExpoStation)
    {
        switch (cmd.Op)
        {
            case BoardOps.Bump when cmd.OrderId != Guid.Empty:
                orders.BumpOrder(cmd.OrderId); return true;
            case BoardOps.Recall:
                orders.RecallLastBumped(); return true;
            case BoardOps.Status when cmd.OrderId != Guid.Empty
                                   && cmd.Status is OrderStatus.New or OrderStatus.InProgress:
                orders.UpdateStatus(cmd.OrderId, cmd.Status!.Value); return true;
            case BoardOps.Delete when cmd.OrderId != Guid.Empty:
                orders.DeleteOrder(cmd.OrderId); return true;
            case BoardOps.Restore when cmd.OrderId != Guid.Empty:
                orders.RestoreDeleted(cmd.OrderId); return true;
            case BoardOps.ClearDeleted:
                orders.ClearDeleted(); return true;
            case BoardOps.BumpItem when cmd.OrderId != Guid.Empty && cmd.ItemIndex >= 0:
                orders.BumpItem(cmd.OrderId, cmd.ItemIndex); return true;
            case BoardOps.AdvanceItem when cmd.OrderId != Guid.Empty && cmd.ItemIndex >= 0:
                orders.AdvanceItemCompletion(cmd.OrderId, cmd.ItemIndex, isExpoStation); return true;
            case BoardOps.AdvanceModifier when cmd.OrderId != Guid.Empty && cmd.ItemIndex >= 0 && cmd.ModifierIndex >= 0:
                orders.AdvanceModifierCompletion(cmd.OrderId, cmd.ItemIndex, cmd.ModifierIndex, isExpoStation); return true;
            default:
                return false;
        }
    }

    /// <summary>The board as the browser should see it right now.</summary>
    public BoardSnapshot BuildSnapshot(DateTime nowUtc)
    {
        var lic = _license?.Current;
        bool listenerDown = _listener is { IsStartRequested: true, IsListening: false };
        return new BoardSnapshot
        {
            ServerNowUtc = nowUtc,
            Orders  = _orders.GetActiveOrders().ToList(),
            Deleted = _orders.GetDeletedOrders().ToList(),
            AllDay  = _orders.GetAllDayItems().Select(x => new AllDayCount { Name = x.Name, Count = x.Count }).ToList(),
            Settings = BoardRelayJson.Sanitize(_settings.Current),
            License = lic is null
                ? new RelayLicense { State = "Licensed" }   // no licence service wired (tools/tests)
                : new RelayLicense
                {
                    State = lic.State.ToString(), Customer = lic.Customer, Expires = lic.Expires,
                    Watermark = lic.Watermark, Blocked = lic.Blocked,
                },
            Health = new RelayHealth { ListenerOk = !listenerDown, ListenerError = listenerDown ? _listener!.LastError : null },
        };
    }

    // Serialize the board. The fingerprint is the same payload with the clock zeroed, so a
    // heartbeat is not mistaken for a change. Null when the board could not be read (the UI
    // thread mutates order objects while this runs; the next poll simply tries again).
    private string? BuildPayload(DateTime nowUtc, out string fingerprint)
    {
        fingerprint = "";
        try
        {
            var snap = BuildSnapshot(default);
            fingerprint = BoardRelayJson.Serialize(snap);
            snap.ServerNowUtc = nowUtc;
            return BoardRelayJson.Serialize(snap);
        }
        catch (Exception ex)
        {
            DiagnosticsLog.Info("relay", $"snapshot skipped: {ex.Message}");
            return null;
        }
    }

    private void EnsureLoop()
    {
        if (_loop is { IsCompleted: false }) return;
        _loopCts = new CancellationTokenSource();
        var token = _loopCts.Token;
        _loop = Task.Run(() => BroadcastLoop(token));
    }

    // Polls the board 4x a second while anyone is watching and pushes it when it changed (or
    // as a heartbeat). Polling, not events: OrderService has no change event, and the board's
    // own refresh is a 1s tick, so 250ms keeps the browser at least as fresh as the kiosk.
    private async Task BroadcastLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(PollInterval, ct); } catch (OperationCanceledException) { break; }

            Client[] clients;
            lock (_gate)
            {
                if (_clients.Count == 0) { _loop = null; _lastFingerprint = ""; return; }
                clients = _clients.ToArray();
            }

            if (!Enabled)
            {
                // Switched off while browsers were connected: close them, do not keep serving.
                foreach (var c in clients)
                    await CloseQuietly(c.Socket, WebSocketCloseStatus.EndpointUnavailable, "browser board disabled");
                continue;
            }

            // Revocation is checked every poll, not only when the board changed: a quiet board
            // must still send a browser back to the PIN screen within a poll of the PIN changing.
            var live = new List<Client>(clients.Length);
            foreach (var c in clients)
            {
                if (c.Authorized) live.Add(c);
                else _ = RevokeAsync(c);
            }
            clients = live.ToArray();

            var now = DateTime.UtcNow;
            var json = BuildPayload(now, out var fingerprint);
            if (json is null) continue;
            if (fingerprint == _lastFingerprint && now - _lastSentUtc < HeartbeatInterval) continue;
            _lastFingerprint = fingerprint;
            _lastSentUtc = now;

            foreach (var c in clients)
            {
                try { await SendAsync(c, json, ct); }
                catch { await CloseQuietly(c.Socket, WebSocketCloseStatus.InternalServerError, "send failed"); }
            }
        }
    }

    private static async Task SendAsync(Client client, string json, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        await client.SendLock.WaitAsync(ct);
        try
        {
            if (client.Socket.State == WebSocketState.Open)
                await client.Socket.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, ct);
        }
        finally { client.SendLock.Release(); }
    }

    // Close a browser whose session was revoked with SignInAgainCloseCode. Taken under the
    // client's send lock (a close frame must not interleave with a snapshot), then the socket is
    // aborted after a short grace if the browser never answers the close.
    private static async Task RevokeAsync(Client client)
    {
        if (Interlocked.Exchange(ref client.Revoked, 1) == 1) return;
        DiagnosticsLog.Info("relay", "board session revoked (PIN changed); closing the browser");
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await client.SendLock.WaitAsync(cts.Token);
            try
            {
                if (client.Socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                    await client.Socket.CloseOutputAsync((WebSocketCloseStatus)SignInAgainCloseCode, "sign in again", cts.Token);
            }
            finally { client.SendLock.Release(); }
        }
        catch { /* gone already */ }
        _ = Task.Delay(TimeSpan.FromSeconds(2)).ContinueWith(_ =>
        {
            try { if (client.Socket.State != WebSocketState.Closed) client.Socket.Abort(); } catch { } // best-effort cleanup of a socket that may be gone
        });
    }

    private static async Task CloseQuietly(WebSocket socket, WebSocketCloseStatus status, string reason)
    {
        try
        {
            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await socket.CloseOutputAsync(status, reason, cts.Token);
            }
        }
        catch { /* already gone */ }
        try { if (socket.State != WebSocketState.Closed) socket.Abort(); } catch { } // best-effort cleanup of a socket that may be gone
    }

    public void Stop()
    {
        try { _loopCts?.Cancel(); } catch { } // the CTS may already be disposed
        Client[] clients;
        lock (_gate) clients = _clients.ToArray();
        foreach (var c in clients) { try { c.Socket.Abort(); } catch { /* socket already gone */ } }
    }
}
