using System.Net;
using System.Net.Sockets;
using System.Text;
using LineBoard.Core.Services;
using LineBoard.Core.Settings;

namespace LineBoard.Tests;

/// <summary>
/// END TO END over a REAL socket: bytes on the wire -> PrinterListenerService -> EscPosParser ->
/// OrderService, exactly as a POS station drives it. The unit tests call Parse directly, so only
/// these catch bind/accept/read/dedupe regressions — the layer that decides whether a kitchen
/// ever sees a ticket.
/// </summary>
public class ListenerEndToEndTests : IDisposable
{
    private sealed class Settings : ISettingsService
    {
        public KdsSettings Current { get; } = new();
        public void Save() { }
        public void Reload() { }
    }

    private sealed class NoRules : IRulesService
    {
        public RuleSet? Current => null;
        public string RulesPath => "";
        public void Reload() { }
        public void Save(RuleSet rules) => throw new NotSupportedException();
        public void ResetToBuiltIn() { }
    }

    private readonly Settings _settings = new();
    private readonly OrderService _orders;
    private readonly PrinterListenerService _listener;

    public ListenerEndToEndTests()
    {
        _settings.Current.PrinterListenAddress = "127.0.0.1";
        _settings.Current.PrinterPort = FreePort();
        _orders   = new OrderService(_settings);
        _listener = new PrinterListenerService(_orders, _settings, new NoRules());
        _listener.Start();
        WaitUntil(() => _listener.IsListening, "listener never bound");
    }

    public void Dispose() => _listener.Stop();

    private static int FreePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        int port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    private static void WaitUntil(Func<bool> condition, string message, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return;
            Thread.Sleep(25);
        }
        Assert.Fail(message);
    }

    /// <summary>Send a ticket the way a RAW 9100 printer port does: connect, write, close.</summary>
    private void Print(string ticket)
    {
        using var client = new TcpClient();
        client.Connect(IPAddress.Loopback, _settings.Current.PrinterPort);
        var bytes = Encoding.ASCII.GetBytes(ticket);
        client.GetStream().Write(bytes, 0, bytes.Length);
        client.Client.Shutdown(SocketShutdown.Send);
    }

    private const string StockIndent =
        "\r\n  M-7 KDS M-7                        Station 1\r\n" +
        "  ----------------------------------------\r\n" +
        "                          Server: MAYA G.\r\n" +
        "                  Dine In                 \r\n" +
        "  Table: Z1                               \r\n" +
        "  1  BACON 3 PIECE                    \r\n" +
        "  1  SIDE SAUSAGE                    \r\n" +
        "       WELL DONE                          \r\n" +
        "       Sent: 08/25/2026 - 02:01:02 PM     \r\n" +
        "                 Ticket: {0}              \r\n";

    [Fact]
    public void StockIndentTicketOverTheWire_LandsOnTheBoard()
    {
        Print(string.Format(StockIndent, 1));
        WaitUntil(() => _orders.GetActiveOrders().Count == 1, "ticket never arrived");

        var order = _orders.GetActiveOrders()[0];
        Assert.Equal("1", order.OrderNumber);
        Assert.Equal("MAYA G.", order.ServerName);
        Assert.Equal(2, order.Items.Count);
        Assert.Equal("WELL DONE", order.Items[1].Modifiers);
    }

    [Fact]
    public void ReprintOfTheSameTicket_IsIgnored()
    {
        Print(string.Format(StockIndent, 7));
        WaitUntil(() => _orders.GetActiveOrders().Count == 1, "first ticket never arrived");

        Print(string.Format(StockIndent, 7));            // identical content = a reprint
        Thread.Sleep(400);

        Assert.Single(_orders.GetActiveOrders());
    }

    [Fact]
    public void IdenticalTicketAfterTheDuplicateWindow_LandsAsASecondCard()
    {
        // one site prints "Ticket: 0" on EVERY ticket, so the number is not identity and content is
        // all that separates two cards. Unbounded dedupe therefore dropped a genuine second order
        // of the same items at the same table. Outside the window the same bytes must land again;
        // the accepted cost is that a very late reprint also makes a second card.
        _settings.Current.DuplicateWindowSeconds = 0;   // window already expired for anything on the board

        Print(string.Format(StockIndent, 0));
        WaitUntil(() => _orders.GetActiveOrders().Count == 1, "first ticket never arrived");

        Print(string.Format(StockIndent, 0));
        WaitUntil(() => _orders.GetActiveOrders().Count == 2,
            "a genuine re-order with the same number and items was swallowed");
    }

    [Fact]
    public void IdenticalTicketInsideTheDuplicateWindow_IsStillIgnored()
    {
        _settings.Current.DuplicateWindowSeconds = 600;

        Print(string.Format(StockIndent, 0));
        WaitUntil(() => _orders.GetActiveOrders().Count == 1, "first ticket never arrived");

        Print(string.Format(StockIndent, 0));            // immediate reprint
        Thread.Sleep(400);

        Assert.Single(_orders.GetActiveOrders());
    }

    [Fact]
    public void RecycledTicketNumberWithDifferentContent_StillLands()
    {
        // the POS's "Ticket: N" counter resets, so number-only dedupe used to EAT the next day's
        // genuine ticket. Same number, different lines must still reach the kitchen.
        Print(string.Format(StockIndent, 1));
        WaitUntil(() => _orders.GetActiveOrders().Count == 1, "first ticket never arrived");

        Print("\r\n  M-7 KDS M-7                        Station 1\r\n" +
              "                          Server: CASEY L.\r\n" +
              "  Table: B4                               \r\n" +
              "  2  FISH TACOS                           \r\n" +
              "                 Ticket: 1                \r\n");
        WaitUntil(() => _orders.GetActiveOrders().Count == 2, "recycled ticket number was swallowed");

        Assert.Equal(2, _orders.GetActiveOrders().Count);
        Assert.Contains(_orders.GetActiveOrders(), o => o.ServerName == "CASEY L.");
    }

    [Fact]
    public void NonTicketPayloads_NeverCreateGhostCards()
    {
        Print("GET / HTTP/1.1\r\nHost: kds\r\n\r\n");     // a browser hitting the printer port
        Print("Table: 5\r\n");                            // a stray check copy
        Print("\r\n\r\n");                                // a keepalive / empty job
        Thread.Sleep(500);

        Assert.Empty(_orders.GetActiveOrders());
    }

    [Fact]
    public void TicketSplitAcrossTcpSegments_IsAssembledIntoOneOrder()
    {
        var ticket = string.Format(StockIndent, 9);
        var bytes  = Encoding.ASCII.GetBytes(ticket);

        using (var client = new TcpClient())
        {
            client.Connect(IPAddress.Loopback, _settings.Current.PrinterPort);
            var stream = client.GetStream();
            stream.Write(bytes, 0, bytes.Length / 2);
            stream.Flush();
            Thread.Sleep(150);                            // force a second TCP segment
            stream.Write(bytes, bytes.Length / 2, bytes.Length - bytes.Length / 2);
            client.Client.Shutdown(SocketShutdown.Send);
        }

        WaitUntil(() => _orders.GetActiveOrders().Count == 1, "split ticket never assembled");
        Assert.Equal(2, _orders.GetActiveOrders()[0].Items.Count);
    }

    [Fact]
    public void ManyStationsPrintingAtOnce_AllTicketsLand()
    {
        const int stations = 12;
        Parallel.For(0, stations, i => Print(
            "\r\n  M-7 KDS M-7                        Station 1\r\n" +
            $"                          Server: STATION {i}\r\n" +
            $"  Table: T{i}                              \r\n" +
            $"  1  ITEM {i}                              \r\n" +
            $"                 Ticket: {100 + i}         \r\n"));

        WaitUntil(() => _orders.GetActiveOrders().Count == stations,
            $"only {_orders.GetActiveOrders().Count}/{stations} tickets landed", timeoutMs: 15000);
    }
}
