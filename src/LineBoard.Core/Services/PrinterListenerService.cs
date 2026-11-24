using System.Net;
using System.Net.Sockets;
using LineBoard.Core.Settings;

namespace LineBoard.Core.Services;

/// <summary>
/// Listens on a TCP port for raw ESC/POS kitchen tickets from the POS printer spooler,
/// parses each ticket via EscPosParser, and adds the resulting order to IOrderService.
///
/// One TCP connection carries one ticket: the bytes are read until the sender closes the socket
/// (bounded by a size cap and a wall-clock deadline), saved raw to the capture folder, parsed,
/// and then either bumps the matching order (ticket-complete notice), is dropped as a reprint
/// (same number AND same lines within <see cref="KdsSettings.DuplicateWindowSeconds"/>), or is
/// added as a new order. Connections are handled off the accept loop on a bounded number of slots
/// so one slow sender cannot delay the others. Listener state (listening, last ticket time,
/// dropped count, last error) is exposed so the board can show a fault banner.
/// </summary>
public class PrinterListenerService : IPrinterListenerService
{
    private readonly IOrderService    _orders;
    private readonly ISettingsService _settings;
    private readonly IRulesService    _rules;

    private CancellationTokenSource? _cts;
    private Task?                     _listenerTask;

    private static readonly string LogPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "LineBoard", "listener.log");

    public static readonly string CaptureDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "LineBoard", "captures");

    public event Action? OnOrderArrived;

    public PrinterListenerService(IOrderService orders, ISettingsService settings, IRulesService rules)
    {
        _orders   = orders;
        _settings = settings;
        _rules    = rules;
        Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
    }

    // A KDS that never bound its printer port shows an empty board -- indistinguishable from a
    // quiet kitchen -- while every ticket the POS sends is refused. The state is published so the
    // display can say so out loud rather than leaving it in listener.log.
    public bool IsListening { get; private set; }

    /// <summary>When a ticket last arrived, and how many were dropped as unparseable. "Nothing has
    /// arrived since 11:04" is the single most useful fact when a kitchen says tickets stopped.</summary>
    public DateTime? LastTicketUtc { get; private set; }
    public int DroppedTickets { get; private set; }
    public string? LastError { get; private set; }
    /// <summary>Whether Start() was ever asked for. An un-started listener is not a fault.</summary>
    public bool IsStartRequested { get; private set; }

    /// <summary>What makes two tickets "the same ticket" for reprint detection: the lines, not
    /// the number. Deliberately ignores local touch state so a reprint of an in-progress order is
    /// still recognised as a reprint.</summary>
    private static string ContentSignature(Core.Models.KdsOrder o) =>
        string.Join("|", o.ServerName, o.Destination,
            string.Join(";", o.Items.Select(i => $"{i.Quantity}x{i.Name}:{i.Modifiers}")));

    public void Start()
    {
        IsStartRequested = true;
        if (_listenerTask is { IsCompleted: false }) return;

        _cts          = new CancellationTokenSource();
        _listenerTask = Task.Run(() => RunAsync(_cts.Token));
    }

    public void Stop()
    {
        IsStartRequested = false;
        _cts?.Cancel();
    }

    public void Restart()
    {
        _cts?.Cancel();
        // Wait for the accept loop to unwind and release the socket before rebinding. A ticket
        // being read can hold the old loop for up to MaxReadMillis, so a flat 2s wait could
        // expire while the port was STILL bound - Start() would then fail with "address in use" and
        // the KDS would quietly stop receiving tickets for the rest of the shift.
        try { _listenerTask?.Wait(TimeSpan.FromSeconds(12)); } catch { /* cancellation surfaces here */ }
        _listenerTask = null;
        Start();

        // Belt and braces: if the rebind still lost the race, keep retrying in the background
        // rather than leaving the kitchen with a dead port.
        _ = Task.Run(async () =>
        {
            for (int attempt = 0; attempt < 10 && !IsListening && IsStartRequested; attempt++)
            {
                await Task.Delay(1000).ConfigureAwait(false);
                if (IsListening) return;
                Log($"Rebind retry {attempt + 1}/10 ({LastError})");
                Start();
            }
        });
    }

    /// <summary>Concurrent printer connections handled at once. Generous for a kitchen (a site has
    /// a handful of stations) while still bounding thread-pool use if something floods the port.</summary>
    private readonly SemaphoreSlim _clientSlots = new(8, 8);

    // ── Core loop ─────────────────────────────────────────────────────────────

    private async Task RunAsync(CancellationToken ct)
    {
        var s = _settings.Current;

        // Constructed INSIDE the try: a hand-edited or corrupted settings.json (unparseable
        // address, port out of range) would throw here, before any logging - the KDS would simply
        // never receive a ticket again, with IsListening=false, LastError=null and not one line
        // in listener.log. Silent death is the one failure a kitchen display must never have.
        IPAddress address;
        TcpListener listener;
        try
        {
            address  = IPAddress.Parse(s.PrinterListenAddress);
            listener = new TcpListener(address, s.PrinterPort);
        }
        catch (Exception ex)
        {
            IsListening = false;
            LastError   = $"Bad listen address/port ({s.PrinterListenAddress}:{s.PrinterPort}): {ex.Message}";
            Log($"Fatal: {LastError}");
            return;
        }

        try
        {
            listener.Start();
            IsListening = true;
            LastError   = null;
            Log($"Listening on {address}:{s.PrinterPort}");

            while (!ct.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await listener.AcceptTcpClientAsync(ct);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (SocketException ex)
                {
                    // A reset/aborted connection (10054 etc.) must NEVER kill the listener — under real
                    // network load, flaky handhelds and POS reboots reset connections routinely. Log and
                    // keep accepting.
                    Log($"Accept error (continuing): {ex.SocketErrorCode}");
                    continue;
                }
                catch (Exception ex)
                {
                    Log($"Accept error (continuing): {ex.Message}");
                    continue;
                }

                // Off the accept loop: HandleClient can block up to MaxReadMillis on a slow or
                // half-dead spooler connection, which would stall EVERY other station's ticket
                // behind it. Bounded so a flood of connections cannot exhaust the thread pool.
                if (!_clientSlots.Wait(0))
                {
                    Log("Busy: too many concurrent printer connections, waiting for a slot");
                    await _clientSlots.WaitAsync(ct).ConfigureAwait(false);
                }
                _ = Task.Run(() =>
                {
                    try { HandleClient(client); }
                    catch (Exception ex) { Log($"Client error: {ex.Message}"); }
                    finally { _clientSlots.Release(); }
                }, ct);
            }
        }
        catch (Exception ex)
        {
            LastError = $"{ex.GetType().Name}: {ex.Message}";
            Log($"Fatal: {ex}");
        }
        finally
        {
            IsListening = false;
            listener.Stop();
            Log("Stopped");
        }
    }

    private void HandleClient(TcpClient client)
    {
        using (client)
        {
            client.ReceiveTimeout = 5000;
            try
            {
                var data = ReadAll(client.GetStream());
                Log($"Received {data.Length} bytes from {client.Client.RemoteEndPoint}");

                if (data.Length == 0) { Log("Empty — skipping"); return; }

                SaveCapture(data);   // keep raw bytes for ticket-format debugging

                var s = _settings.Current;
                var order = EscPosParser.Parse(data, s.TicketCompleteText, _rules.Current);
                if (order == null) { DroppedTickets++; Log("Parse returned null (no order number, or no items — e.g. a VOID reprint) — skipping"); return; }

                Log($"Parsed: order={order.OrderNumber} server={order.ServerName} dest={order.Destination} items={order.Items.Count}");

                // Ticket-complete: bump the matching active order and don't add a new one
                if (order.IsTicketComplete)
                {
                    var match = _orders.GetActiveOrders()
                        .FirstOrDefault(o => o.OrderNumber == order.OrderNumber);
                    if (match != null)
                    {
                        _orders.BumpOrder(match.Id);
                        Log($"Ticket-complete auto-bumped {order.OrderNumber}");
                    }
                    return;
                }

                // Dedupe on CONTENT, not just the number. The POS footer "Ticket: N" is a counter
                // that resets, so an overnight order #1 would otherwise swallow the next day's
                // genuine ticket #1 - the ticket simply never appears, the worst failure a KDS
                // has. Same number + same lines is a reprint; same number + different lines is a
                // new ticket and must land on the board.
                // ...and only within a WINDOW. A constant footer ("Ticket: 0" on every ticket
                // from some sources) leaves content as the sole identity, so an unbounded rule silently ate
                // a genuine second order of the same items at the same table. A reprint or
                // spooler retry lands seconds later; a real re-order is minutes later. Trade-off
                // is deliberate — a late reprint now makes a second card (duplicate work) rather
                // than an order vanishing. See KdsSettings.DuplicateWindowSeconds.
                var window = TimeSpan.FromSeconds(Math.Max(0, s.DuplicateWindowSeconds));
                var now    = DateTime.UtcNow;
                bool duplicate = _orders.GetActiveOrders()
                    .Any(o => o.OrderNumber == order.OrderNumber
                           && now - o.CreatedAt <= window
                           && ContentSignature(o) == ContentSignature(order));

                if (duplicate) { Log($"Duplicate {order.OrderNumber} (same content, within {window.TotalSeconds:0}s) — skipping"); return; }

                _orders.AddOrder(order);
                LastTicketUtc = DateTime.UtcNow;
                Log($"Added order {order.OrderNumber}");
                OnOrderArrived?.Invoke();
            }
            catch (Exception ex)
            {
                Log($"Error: {ex}");
            }
        }
    }

    // Bounds on ONE connection's read. ReceiveTimeout is per-read and resets on every chunk, so a
    // client that streams (or trickles) forever would grow this buffer without limit → OOM. A real
    // ticket is a few KB; cap the total bytes and impose an absolute wall-clock deadline.
    private const int MaxTicketBytes = 512 * 1024;
    private const int MaxReadMillis  = 10_000;

    private static byte[] ReadAll(NetworkStream stream)
    {
        var buf  = new byte[4096];
        var data = new List<byte>();
        var sw   = System.Diagnostics.Stopwatch.StartNew();

        while (true)
        {
            try
            {
                int read = stream.Read(buf, 0, buf.Length);
                if (read == 0) break;
                int room = MaxTicketBytes - data.Count;
                if (room <= 0) break;                                     // size cap → stop (bounded memory)
                data.AddRange(buf.AsSpan(0, Math.Min(read, room)).ToArray());
                if (data.Count >= MaxTicketBytes) break;
                if (sw.ElapsedMilliseconds > MaxReadMillis) break;        // absolute deadline vs slow trickle
            }
            catch (IOException)
            {
                break;
            }
        }

        return [.. data];
    }

    private static void Log(string msg)
    {
        try
        {
            File.AppendAllText(LogPath,
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {msg}{Environment.NewLine}");
            WebSettingsServer.CapLog(LogPath);   // keep it from growing unbounded
        }
        catch { /* never crash on logging */ }
    }

    // Dump each received ticket's raw bytes so the exact POS format can be inspected
    // (ticket_<yyyyMMdd>_<HHmmss>_<ms>.bin). Keep only the most recent 200 captures. The
    // names sort chronologically, so everything past the newest 200 by name is deleted.
    private static void SaveCapture(byte[] data)
    {
        try
        {
            Directory.CreateDirectory(CaptureDir);
            var name = $"ticket_{DateTime.Now:yyyyMMdd_HHmmss_fff}.bin";
            File.WriteAllBytes(Path.Combine(CaptureDir, name), data);

            var old = new DirectoryInfo(CaptureDir).GetFiles("ticket_*.bin")
                .OrderByDescending(f => f.Name).Skip(200);
            foreach (var f in old) { try { f.Delete(); } catch { } } // a file in use is retried on the next capture
        }
        catch { /* never crash on capture */ }
    }
}
