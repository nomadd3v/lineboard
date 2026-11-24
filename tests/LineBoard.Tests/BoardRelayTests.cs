using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using LineBoard.Core.Enums;
using LineBoard.Core.Models;
using LineBoard.Core.Relay;
using LineBoard.Core.Services;
using LineBoard.Core.Settings;

namespace LineBoard.Tests;

/// <summary>
/// The browser board relay: the wire format, the browser-side mirror, the command path back into
/// the real OrderService, and the HTTP/WebSocket surface of WebSettingsServer - over real sockets.
/// Every serialization here goes through the source-generated context, which is the only path
/// that works in a trimmed WebAssembly publish.
/// </summary>
public class BoardRelayTests
{
    private sealed class Settings : ISettingsService
    {
        public KdsSettings Current { get; } = new();
        public void Save() { }
        public void Reload() { }
    }

    private static KdsOrder Order(string number, params string[] items) => new()
    {
        OrderNumber = number,
        Destination = "Table 4",
        ServerName = "Ana",
        Items = items.Select(i => new OrderItem { Name = i, Quantity = 2, Modifiers = "NO ONION\nADD BACON" }).ToList(),
    };

    // ── Wire format ───────────────────────────────────────────────────────────

    [Fact]
    public void Snapshot_RoundTripsThroughTheSourceGeneratedContext()
    {
        var o = Order("1042", "Burger", "Fries");
        o.Status = OrderStatus.InProgress;
        o.Priority = OrderPriority.Rush;
        o.Items[0].CompletionStage = 2;
        o.Items[0].IsBumped = true;
        o.Items[0].ModifierCompletionStages = [1, 2];
        o.Items[1].SeatLabel = "SEAT 2";
        o.OrderTypeLabel = "DINE-IN";
        o.IsPaid = true;
        var settings = new KdsSettings { ThemePreset = "CleanSquare", ItemFontSize = 30, WarningMinutes = 3, TimerPopSeconds = 45 };
        settings.ButtonMappings[KdsAction.Bump] = "F5";

        var snap = new BoardSnapshot
        {
            ServerNowUtc = new DateTime(2026, 10, 4, 12, 0, 0, DateTimeKind.Utc),
            Orders = [o],
            Deleted = [Order("7", "Soup")],
            AllDay = [new AllDayCount { Name = "Burger", Count = 2 }],
            Settings = settings,
            License = new RelayLicense { State = "Expired", Watermark = "LICENSE EXPIRED", Blocked = false, Expires = new DateOnly(2026, 9, 24) },
            Health = new RelayHealth { ListenerOk = false, ListenerError = "port 9100 in use" },
        };

        var back = BoardRelayJson.DeserializeSnapshot(BoardRelayJson.Serialize(snap))!;

        Assert.Equal(BoardRelayJson.ProtocolVersion, back.Version);
        Assert.Equal(snap.ServerNowUtc, back.ServerNowUtc);
        var b = Assert.Single(back.Orders);
        Assert.Equal(o.Id, b.Id);
        Assert.Equal("1042", b.OrderNumber);
        Assert.Equal(OrderStatus.InProgress, b.Status);
        Assert.Equal(OrderPriority.Rush, b.Priority);
        Assert.Equal(o.CreatedAt, b.CreatedAt);
        Assert.Equal(2, b.Items[0].CompletionStage);
        Assert.Equal(new List<int> { 1, 2 }, b.Items[0].ModifierCompletionStages);
        Assert.Equal(new[] { "NO ONION", "ADD BACON" }, b.Items[0].ModifierList);
        Assert.Equal("SEAT 2", b.Items[1].SeatLabel);
        Assert.Equal("DINE-IN", b.OrderTypeLabel);
        Assert.True(b.IsPaid);
        Assert.Equal("7", Assert.Single(back.Deleted).OrderNumber);
        Assert.Equal(2, Assert.Single(back.AllDay).Count);
        Assert.Equal("CleanSquare", back.Settings.ThemePreset);
        Assert.Equal(30, back.Settings.ItemFontSize);
        Assert.Equal(45, back.Settings.TimerPopSeconds);
        Assert.Equal("F5", back.Settings.ButtonMappings[KdsAction.Bump]);
        Assert.Equal("Expired", back.License.State);
        Assert.Equal(new DateOnly(2026, 9, 24), back.License.Expires);
        Assert.False(back.Health.ListenerOk);
        Assert.Equal("port 9100 in use", back.Health.ListenerError);
    }

    [Fact]
    public void Command_RoundTrips()
    {
        var id = Guid.NewGuid();
        var cmd = new BoardCommand { Op = BoardOps.AdvanceModifier, OrderId = id, ItemIndex = 1, ModifierIndex = 2, Status = OrderStatus.New };
        var back = BoardRelayJson.DeserializeCommand(BoardRelayJson.Serialize(cmd))!;
        Assert.Equal(BoardOps.AdvanceModifier, back.Op);
        Assert.Equal(id, back.OrderId);
        Assert.Equal(1, back.ItemIndex);
        Assert.Equal(2, back.ModifierIndex);
        Assert.Equal(OrderStatus.New, back.Status);
    }

    [Fact]
    public void Snapshot_NeverCarriesTheDatabasePassword_AndLeavesLiveSettingsAlone()
    {
        var settings = new Settings();
        settings.Current.PosFeed.Password = "s3cret-reader-pw";
        settings.Current.PosFeed.Host = "10.0.0.5";
        settings.Current.PosFeed.Enabled = true;
        var relay = new BoardRelay(new OrderService(settings), settings);

        var json = BoardRelayJson.Serialize(relay.BuildSnapshot(DateTime.UtcNow));

        Assert.DoesNotContain("s3cret-reader-pw", json);
        Assert.DoesNotContain("10.0.0.5", json);
        Assert.Equal("s3cret-reader-pw", settings.Current.PosFeed.Password);   // live object untouched
        Assert.True(BoardRelayJson.DeserializeSnapshot(json)!.Settings.PosFeed.Enabled);
    }

    // ── Commands applied to the real OrderService ─────────────────────────────

    [Fact]
    public void ApplyCommand_DrivesTheRealOrderService()
    {
        var settings = new Settings();
        var orders = new OrderService(settings);
        var a = Order("1", "Burger"); var b = Order("2", "Soup");
        orders.AddOrder(a); orders.AddOrder(b);

        Assert.True(BoardRelay.ApplyCommand(new BoardCommand { Op = BoardOps.AdvanceItem, OrderId = a.Id, ItemIndex = 0 }, orders, false));
        Assert.Equal(1, orders.GetOrder(a.Id)!.Items[0].CompletionStage);

        // Expo verifies on top of kitchen-done; the station role is the KDS's, not the browser's.
        Assert.True(BoardRelay.ApplyCommand(new BoardCommand { Op = BoardOps.AdvanceItem, OrderId = a.Id, ItemIndex = 0 }, orders, true));
        Assert.Equal(2, orders.GetOrder(a.Id)!.Items[0].CompletionStage);

        Assert.True(BoardRelay.ApplyCommand(new BoardCommand { Op = BoardOps.AdvanceModifier, OrderId = a.Id, ItemIndex = 0, ModifierIndex = 1 }, orders, false));
        Assert.Equal(1, orders.GetOrder(a.Id)!.Items[0].ModifierCompletionStages[1]);

        Assert.True(BoardRelay.ApplyCommand(new BoardCommand { Op = BoardOps.Status, OrderId = b.Id, Status = OrderStatus.InProgress }, orders, false));
        Assert.Equal(OrderStatus.InProgress, orders.GetOrder(b.Id)!.Status);

        Assert.True(BoardRelay.ApplyCommand(new BoardCommand { Op = BoardOps.Bump, OrderId = a.Id }, orders, false));
        Assert.DoesNotContain(orders.GetActiveOrders(), o => o.Id == a.Id);

        Assert.True(BoardRelay.ApplyCommand(new BoardCommand { Op = BoardOps.Recall }, orders, false));
        Assert.Contains(orders.GetActiveOrders(), o => o.Id == a.Id);

        Assert.True(BoardRelay.ApplyCommand(new BoardCommand { Op = BoardOps.Delete, OrderId = b.Id }, orders, false));
        Assert.Contains(orders.GetDeletedOrders(), o => o.Id == b.Id);
        Assert.True(BoardRelay.ApplyCommand(new BoardCommand { Op = BoardOps.Restore, OrderId = b.Id }, orders, false));
        Assert.Contains(orders.GetActiveOrders(), o => o.Id == b.Id);
    }

    [Theory]
    [InlineData("addOrder")]          // a browser can never create tickets
    [InlineData("")]
    [InlineData("BUMP")]              // ops are exact
    public void ApplyCommand_RefusesUnknownOps(string op)
    {
        var orders = new OrderService(new Settings());
        Assert.False(BoardRelay.ApplyCommand(new BoardCommand { Op = op, OrderId = Guid.NewGuid() }, orders, false));
    }

    [Fact]
    public void ApplyCommand_RefusesStatusesABoardCannotSet()
    {
        var orders = new OrderService(new Settings());
        var a = Order("1", "Burger");
        orders.AddOrder(a);
        Assert.False(BoardRelay.ApplyCommand(new BoardCommand { Op = BoardOps.Status, OrderId = a.Id, Status = OrderStatus.Completed }, orders, false));
        Assert.Equal(OrderStatus.New, orders.GetOrder(a.Id)!.Status);
    }

    // ── Browser-side mirror ───────────────────────────────────────────────────

    private static BoardSnapshot Snap(params KdsOrder[] orders) => BoardRelayJson.DeserializeSnapshot(
        BoardRelayJson.Serialize(new BoardSnapshot { ServerNowUtc = DateTime.UtcNow, Orders = orders.ToList() }))!;

    [Fact]
    public void Mirror_UpdatesOrdersInPlace_SoRenderedCardsSeeTheChange()
    {
        var board = new RemoteBoard();
        var o = Order("1", "Burger", "Fries");
        board.ApplySnapshot(Snap(o));
        var rendered = board.Orders.GetOrder(o.Id)!;
        var renderedItem = rendered.Items[0];

        o.Items[0].CompletionStage = 1;
        o.Status = OrderStatus.InProgress;
        board.ApplySnapshot(Snap(o));

        Assert.Same(rendered, board.Orders.GetOrder(o.Id));            // same KdsOrder instance
        Assert.Same(renderedItem, rendered.Items[0]);                  // same OrderItem instance
        Assert.Equal(1, renderedItem.CompletionStage);
        Assert.Equal(OrderStatus.InProgress, rendered.Status);

        board.ApplySnapshot(Snap());
        Assert.Empty(board.Orders.GetActiveOrders());
        Assert.Null(board.Orders.GetOrder(o.Id));
    }

    [Fact]
    public void Mirror_CorrectsForClockSkew()
    {
        var board = new RemoteBoard();
        var o = Order("1", "Burger");
        o.CreatedAt = DateTime.UtcNow.AddHours(-1).AddMinutes(-4);   // 4 min old on a KDS clock an hour behind
        var snap = Snap(o);
        snap.ServerNowUtc = DateTime.UtcNow.AddHours(-1);
        board.ApplySnapshot(snap);

        var elapsed = board.Orders.GetOrder(o.Id)!.Elapsed;
        Assert.InRange(elapsed.TotalMinutes, 3.9, 4.1);
    }

    [Fact]
    public void Mirror_RaisesSettingsOnlyWhenTheyChange_AndAgainAfterAReconnect()
    {
        var board = new RemoteBoard();
        int settingsEvents = 0, licenceEvents = 0;
        board.SettingsChanged += () => settingsEvents++;
        board.LicenseChanged += () => licenceEvents++;

        board.ApplySnapshot(Snap());
        board.ApplySnapshot(Snap());
        Assert.Equal(1, settingsEvents);
        Assert.Equal(1, licenceEvents);

        board.SetConnected(true);     // a new connection re-applies skin + licence on its first snapshot
        board.ApplySnapshot(Snap());
        Assert.Equal(2, settingsEvents);
        Assert.Equal(2, licenceEvents);
    }

    [Fact]
    public void Mirror_IsReadOnlySettings_AndShowsTheServersLicence()
    {
        var board = new RemoteBoard(zoomOverride: 0.7);
        Assert.True(board.Settings.IsReadOnly);
        Assert.Equal("", board.License.Current.Watermark);           // waiting is not "unlicensed"

        var snap = Snap();
        snap.Settings.ThemePreset = "Charcoal";
        snap.License = new RelayLicense { State = "Licensed", Customer = "tablet" };
        board.ApplySnapshot(snap);

        Assert.Equal("Charcoal", board.Settings.Current.ThemePreset);
        Assert.Equal(0.7, board.Settings.Current.UiScale);            // ?zoom= wins on this screen
        Assert.True(board.License.Current.Ok);
        Assert.Equal("tablet", board.License.Current.Customer);
    }

    [Fact]
    public void Mirror_WhileOffline_DropsCommandsAndReportsTheLostLink()
    {
        var board = new RemoteBoard();
        var o = Order("1", "Burger");
        board.ApplySnapshot(Snap(o));

        board.Orders.BumpOrder(o.Id);                                  // no Sender: dropped, not applied
        Assert.NotNull(board.Orders.GetOrder(o.Id));
        Assert.False(board.Listener.IsListening);
        Assert.Contains("lost the KDS", board.Listener.LastError);
    }

    // ── Opt-in ────────────────────────────────────────────────────────────────

    [Fact]
    public void BrowserBoard_IsOffByDefault_AndResetTurnsItOff()
    {
        Assert.False(new KdsSettings().BrowserBoardEnabled);

        var settings = new Settings();
        settings.Current.BrowserBoardEnabled = true;
        var vm = new LineBoard.UI.ViewModels.SettingsViewModel(settings);
        Assert.True(vm.BrowserBoardEnabled);
        vm.ResetDefaults();
        Assert.False(vm.BrowserBoardEnabled);
    }

    [Fact]
    public void LanSettingsForm_CannotTurnTheBrowserBoardOn()
    {
        using var host = new Host(enabled: false);
        using var c = new TcpClient();
        c.Connect(IPAddress.Loopback, host.Port);
        var body = "warningMinutes=7&browserBoardEnabled=on&BrowserBoardEnabled=true";
        var req = $"POST /save HTTP/1.1\r\nHost: x\r\nContent-Type: application/x-www-form-urlencoded\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}";
        var s = c.GetStream();
        s.Write(Encoding.ASCII.GetBytes(req));
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        Assert.Contains("303", Encoding.ASCII.GetString(ms.ToArray()));
        Assert.Equal(7, host.Settings.Current.WarningMinutes);         // the form did apply
        Assert.False(host.Settings.Current.BrowserBoardEnabled);       // but never this
    }

    [Fact]
    public void LanSettingsPage_NoLongerOffersColumns_AndIgnoresAnOldPost()
    {
        using var host = new Host();
        var page = Raw(host.Port, "/");
        Assert.Contains("200", page.Status);
        var html = Encoding.UTF8.GetString(page.Body);
        Assert.DoesNotContain("columnCount", html);
        Assert.DoesNotContain("Columns (cards visible)", html);
        Assert.Contains("itemFontSize", html);                         // the rest of the form is intact

        // An old cached copy of the page still posts columnCount: ignored, nothing breaks.
        host.Settings.Current.ColumnCount = 4;
        using var c = new TcpClient();
        c.Connect(IPAddress.Loopback, host.Port);
        var body = "columnCount=9&warningMinutes=6";
        var req = $"POST /save HTTP/1.1\r\nHost: x\r\nContent-Type: application/x-www-form-urlencoded\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}";
        var s = c.GetStream();
        s.Write(Encoding.ASCII.GetBytes(req));
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        Assert.Contains("303", Encoding.ASCII.GetString(ms.ToArray()));
        Assert.Equal(4, host.Settings.Current.ColumnCount);
        Assert.Equal(6, host.Settings.Current.WarningMinutes);
    }

    [Fact]
    public void OldSettingsJson_WithColumnCount_StillLoads()
    {
        var path = Path.Combine(Path.GetTempPath(), $"lineboard-oldcols-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, """{ "ColumnCount": 6, "WarningMinutes": 9, "ItemFontSize": 21 }""");
        try
        {
            var svc = new LineBoard.Core.Services.SettingsService(path);
            Assert.Equal(9, svc.Current.WarningMinutes);
            Assert.Equal(21, svc.Current.ItemFontSize);
            Assert.Equal(6, svc.Current.ColumnCount);                  // kept, just no longer edited on the web
            svc.Save();
            Assert.Equal(9, new LineBoard.Core.Services.SettingsService(path).Current.WarningMinutes);
        }
        finally { File.Delete(path); }
    }

    // ── Over real sockets: WebSettingsServer + BoardRelay + RemoteBoardClient ─

    private sealed class Host : IDisposable
    {
        public Settings Settings { get; } = new();
        public OrderService Orders { get; }
        public BoardRelay Relay { get; }
        public WebSettingsServer Server { get; }
        public string Root { get; } = Path.Combine(Path.GetTempPath(), $"lineboard-board-{Guid.NewGuid():N}");

        public Host(bool enabled = true)
        {
            Settings.Current.BrowserBoardEnabled = enabled;
            Settings.Current.BoardPinRequired = false;   // the board PIN has its own tests (PinTests)
            Orders = new OrderService(Settings);
            Relay = new BoardRelay(Orders, Settings);
            Directory.CreateDirectory(Path.Combine(Root, "_framework"));
            File.WriteAllText(Path.Combine(Root, "index.html"), "<!doctype html><title>board</title>");
            File.WriteAllText(Path.Combine(Root, "main.js"), "export {}");
            File.WriteAllBytes(Path.Combine(Root, "_framework", "dotnet.native.wasm"), [0, 0x61, 0x73, 0x6d, 1, 0, 0, 0]);
            File.WriteAllBytes(Path.Combine(Root, "_framework", "dotnet.native.wasm.gz"), [0x1f, 0x8b, 8, 0]);
            // A stray .br (e.g. a hand-copied old publish) must never be served - gzip only.
            File.WriteAllBytes(Path.Combine(Root, "_framework", "dotnet.native.wasm.br"), [0x0b, 0x02]);
            File.WriteAllText(Path.Combine(Root, "_framework", "dotnet.runtime.8.0.31.nuotj52rjf.js"), "export {}");
            Server = new WebSettingsServer(Settings, Relay)
            {
                BoardRoot = Root,
                BindAddress = IPAddress.Loopback,
                PortOverride = 0,
                SessionSecret = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32),
            };
            Server.Start();
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (Server.BoundPort == 0 && DateTime.UtcNow < deadline) Thread.Sleep(10);
            Assert.NotEqual(0, Server.BoundPort);
        }

        public int Port => Server.BoundPort;

        public void Dispose()
        {
            Server.Stop();
            try { Directory.Delete(Root, true); } catch { /* best-effort temp cleanup */ }
        }
    }

    // A raw request, so the path reaches the server byte-for-byte (HttpClient would normalise "..").
    private static (string Status, string Head, byte[] Body) Raw(int port, string path, string extraHeaders = "")
    {
        using var c = new TcpClient();
        c.Connect(IPAddress.Loopback, port);
        var s = c.GetStream();
        var req = Encoding.ASCII.GetBytes($"GET {path} HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\n{extraHeaders}Connection: close\r\n\r\n");
        s.Write(req);
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        var all = ms.ToArray();
        int split = 0;
        for (int i = 0; i + 3 < all.Length; i++)
            if (all[i] == 13 && all[i + 1] == 10 && all[i + 2] == 13 && all[i + 3] == 10) { split = i; break; }
        var head = Encoding.ASCII.GetString(all, 0, split);
        return (head.Split("\r\n")[0], head, all[(split + 4)..]);
    }

    private static async Task<bool> Eventually(Func<bool> condition, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return true;
            await Task.Delay(25);
        }
        return condition();
    }

    [Fact]
    public void Http_ServesTheBoardWithTheRightTypes()
    {
        using var host = new Host();

        var index = Raw(host.Port, "/board/");
        Assert.Contains("200", index.Status);
        Assert.Contains("Content-Type: text/html", index.Head);
        Assert.Contains("<title>board</title>", Encoding.UTF8.GetString(index.Body));

        Assert.Contains("301", Raw(host.Port, "/board").Status);

        var js = Raw(host.Port, "/board/main.js");
        Assert.Contains("Content-Type: text/javascript\r\n", js.Head + "\r\n");   // no charset suffix

        var wasm = Raw(host.Port, "/board/_framework/dotnet.native.wasm");
        Assert.Contains("Content-Type: application/wasm", wasm.Head);
        Assert.Equal(8, wasm.Body.Length);
        Assert.DoesNotContain("Content-Encoding", wasm.Head);

        var gz = Raw(host.Port, "/board/_framework/dotnet.native.wasm", "Accept-Encoding: gzip, deflate\r\n");
        Assert.Contains("Content-Encoding: gzip", gz.Head);
        Assert.Contains("Content-Type: application/wasm", gz.Head);
        Assert.Equal(4, gz.Body.Length);
    }

    private static string Header(string head, string name)
    {
        foreach (var line in head.Split("\r\n"))
            if (line.StartsWith(name + ":", StringComparison.OrdinalIgnoreCase))
                return line[(name.Length + 1)..].Trim();
        return "";
    }

    [Fact]
    public void Http_AppShellFiles_AreRevalidated_WithValidators()
    {
        using var host = new Host();
        foreach (var path in new[] { "/board/", "/board/main.js", "/board/_framework/dotnet.native.wasm" })
        {
            var r = Raw(host.Port, path);
            Assert.Contains("200", r.Status);
            Assert.Equal("no-cache", Header(r.Head, "Cache-Control"));
            Assert.StartsWith("\"", Header(r.Head, "ETag"));
            Assert.True(DateTime.TryParse(Header(r.Head, "Last-Modified"), out _), path);
        }
    }

    [Fact]
    public void Http_FingerprintedRuntime_IsImmutable()
    {
        using var host = new Host();
        var r = Raw(host.Port, "/board/_framework/dotnet.runtime.8.0.31.nuotj52rjf.js");
        Assert.Contains("200", r.Status);
        Assert.Equal("public, max-age=31536000, immutable", Header(r.Head, "Cache-Control"));
        Assert.NotEqual("", Header(r.Head, "ETag"));
    }

    [Theory]
    [InlineData("_framework/dotnet.native.8.0.31.ieekuwf358.js", true)]
    [InlineData("_framework/dotnet.runtime.8.0.31.nuotj52rjf.js", true)]
    [InlineData("_framework/dotnet.js", false)]
    [InlineData("_framework/dotnet.native.wasm", false)]
    [InlineData("_framework/Avalonia.Base.wasm", false)]
    [InlineData("_framework/blazor.boot.json", false)]
    [InlineData("index.html", false)]
    [InlineData("main.js", false)]
    [InlineData("app.css", false)]
    public void BoardCacheControl_OnlyFingerprintedFilesAreImmutable(string rel, bool immutable)
        => Assert.Equal(immutable, WebSettingsServer.BoardCacheControl(rel).Contains("immutable"));

    [Fact]
    public void Http_MatchingETag_Is304_WithNoBody()
    {
        using var host = new Host();
        var first = Raw(host.Port, "/board/main.js");
        var etag = Header(first.Head, "ETag");

        var again = Raw(host.Port, "/board/main.js", $"If-None-Match: {etag}\r\n");
        Assert.Contains("304", again.Status);
        Assert.Empty(again.Body);
        Assert.Equal(etag, Header(again.Head, "ETag"));
        Assert.Equal("no-cache", Header(again.Head, "Cache-Control"));

        // A list, and the weak form a proxy may hand back, both match.
        Assert.Contains("304", Raw(host.Port, "/board/main.js", $"If-None-Match: \"nope\", W/{etag}\r\n").Status);
        // A different tag is a full 200.
        var stale = Raw(host.Port, "/board/main.js", "If-None-Match: \"0-0\"\r\n");
        Assert.Contains("200", stale.Status);
        Assert.Equal("export {}", Encoding.UTF8.GetString(stale.Body));
    }

    [Fact]
    public void Http_IfModifiedSince_Is304_UnlessTheFileIsNewer()
    {
        using var host = new Host();
        var lm = Header(Raw(host.Port, "/board/index.html").Head, "Last-Modified");

        var same = Raw(host.Port, "/board/", $"If-Modified-Since: {lm}\r\n");
        Assert.Contains("304", same.Status);
        Assert.Empty(same.Body);

        var older = DateTime.Parse(lm, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AdjustToUniversal).AddHours(-1).ToString("R");
        Assert.Contains("200", Raw(host.Port, "/board/", $"If-Modified-Since: {older}\r\n").Status);

        // If-None-Match wins over If-Modified-Since (RFC 9110): a stale tag means 200.
        Assert.Contains("200", Raw(host.Port, "/board/",
            $"If-None-Match: \"0-0\"\r\nIf-Modified-Since: {lm}\r\n").Status);
    }

    [Fact]
    public void Http_ServesGzipNeverBrotli_EachWithItsOwnETag()
    {
        using var host = new Host();
        const string wasm = "/board/_framework/dotnet.native.wasm";

        // Even a browser that offers br gets gzip: brotli copies no longer ship (and a stray one
        // in the folder is ignored).
        var gz = Raw(host.Port, wasm, "Accept-Encoding: gzip, deflate, br, zstd\r\n");
        Assert.Equal("gzip", Header(gz.Head, "Content-Encoding"));
        Assert.Equal("application/wasm", Header(gz.Head, "Content-Type"));
        Assert.Equal("Accept-Encoding", Header(gz.Head, "Vary"));
        Assert.Equal(4, gz.Body.Length);

        // br only: no gzip offered, so the plain file.
        var brOnly = Raw(host.Port, wasm, "Accept-Encoding: br\r\n");
        Assert.Equal("", Header(brOnly.Head, "Content-Encoding"));
        Assert.Equal(8, brOnly.Body.Length);

        var plain = Raw(host.Port, wasm);
        Assert.Equal("", Header(plain.Head, "Content-Encoding"));
        Assert.Equal(8, plain.Body.Length);

        Assert.NotEqual(Header(gz.Head, "ETag"), Header(plain.Head, "ETag"));

        // A cached gzip copy revalidates to 304 under the same encoding...
        Assert.Contains("304", Raw(host.Port, wasm,
            $"Accept-Encoding: gzip\r\nIf-None-Match: {Header(gz.Head, "ETag")}\r\n").Status);
        // ...but its tag does not match the plain representation.
        Assert.Contains("200", Raw(host.Port, wasm,
            $"If-None-Match: {Header(gz.Head, "ETag")}\r\n").Status);
        // A stray .br is not reachable by name either.
        Assert.Contains("404", Raw(host.Port, wasm + ".br").Status);
    }

    [Theory]
    [InlineData("gzip, deflate, br", "br", true)]
    [InlineData("gzip, deflate", "br", false)]
    [InlineData("br;q=0, gzip", "br", false)]
    [InlineData("BR; q=0.5", "br", true)]
    [InlineData("", "gzip", false)]
    [InlineData(null, "gzip", false)]
    [InlineData("gzip;q=0", "gzip", false)]
    public void AcceptsEncoding_ParsesTokensAndQZero(string? header, string coding, bool expected)
        => Assert.Equal(expected, WebSettingsServer.AcceptsEncoding(header, coding));

    [Theory]
    [InlineData("/board/../settings.json")]
    [InlineData("/board/..%2f..%2fsettings.json")]
    [InlineData("/board/C:/Windows/win.ini")]
    [InlineData("/board//etc/passwd")]
    [InlineData("/board/_framework/../../index.html")]
    [InlineData("/board/nope.js")]
    public void Http_OnlyServesFilesThatAreInTheBoard(string path)
    {
        using var host = new Host();
        Assert.Contains("404", Raw(host.Port, path).Status);
    }

    [Fact]
    public async Task Disabled_EveryBoardRouteIs404_AndTheSocketIsRefused()
    {
        using var host = new Host(enabled: false);
        Assert.Contains("404", Raw(host.Port, "/board/").Status);
        Assert.Contains("404", Raw(host.Port, "/board/main.js").Status);

        using var ws = new ClientWebSocket();
        await Assert.ThrowsAnyAsync<Exception>(() =>
            ws.ConnectAsync(new Uri($"ws://127.0.0.1:{host.Port}/board/ws"), CancellationToken.None));
    }

    [Fact]
    public async Task Socket_RefusesAPageFromAnotherOrigin()
    {
        using var host = new Host();
        using var ws = new ClientWebSocket();
        ws.Options.SetRequestHeader("Origin", "http://evil.example");
        await Assert.ThrowsAnyAsync<Exception>(() =>
            ws.ConnectAsync(new Uri($"ws://127.0.0.1:{host.Port}/board/ws"), CancellationToken.None));
    }

    [Fact]
    public async Task Client_GetsTheLiveBoard_AndItsBumpsAndTapsLandOnTheRealOrderService()
    {
        using var host = new Host();
        var first = Order("1042", "Burger", "Fries");
        host.Orders.AddOrder(first);
        host.Settings.Current.ThemePreset = "LiveOps";

        var board = new RemoteBoard();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var client = new RemoteBoardClient(new Uri($"ws://127.0.0.1:{host.Port}/board/ws"), board);
        var run = client.RunAsync(cts.Token);

        // The current board arrives on connect, settings included.
        Assert.True(await Eventually(() => board.Orders.GetOrder(first.Id) is not null), "snapshot never arrived");
        Assert.True(board.IsConnected);
        Assert.Equal("LiveOps", board.Settings.Current.ThemePreset);
        Assert.Equal(2, board.Orders.GetOrder(first.Id)!.Items.Count);

        // A ticket printed on the KDS shows up on the browser.
        var second = Order("1043", "Soup");
        host.Orders.AddOrder(second);
        Assert.True(await Eventually(() => board.Orders.GetOrder(second.Id) is not null), "new ticket never relayed");

        // An item tap in the browser reaches the KDS's real order.
        Assert.True(board.Orders.AdvanceItemCompletion(first.Id, 1, isExpoStation: false));
        Assert.True(await Eventually(() => host.Orders.GetOrder(first.Id)!.Items[1].CompletionStage == 1), "item tap never applied");

        // A bump in the browser bumps the ticket on the KDS - one source of truth.
        board.Orders.BumpOrder(second.Id);
        Assert.True(await Eventually(() => host.Orders.GetOrder(second.Id) is null), "bump never applied");
        Assert.True(await Eventually(() => board.Orders.GetOrder(second.Id) is null));

        // Recall from the browser brings it back on both.
        board.Orders.RecallLastBumped();
        Assert.True(await Eventually(() => host.Orders.GetOrder(second.Id) is not null), "recall never applied");
        Assert.True(await Eventually(() => board.Orders.GetOrder(second.Id) is not null), "recall never relayed back");

        // Turning the board off closes the browser out.
        host.Settings.Current.BrowserBoardEnabled = false;
        Assert.True(await Eventually(() => !board.IsConnected), "socket stayed open after disable");

        cts.Cancel();
        try { await run; } catch (OperationCanceledException) { /* expected: the run loop is cancelled */ }
    }
}
