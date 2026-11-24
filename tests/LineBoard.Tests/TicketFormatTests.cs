using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LineBoard.Core.Models;
using LineBoard.Core.Security;
using LineBoard.Core.Services;
using LineBoard.Core.Settings;
using LineBoard.UI.ViewModels;

namespace LineBoard.Tests;

/// <summary>
/// The Ticket Format Tool built into the KDS: the shared Core pieces (parser trace,
/// capture listing, rule form + save, live apply), the LAN /tickets page (escaping, admin PIN,
/// preview-never-saves, cross-origin refusal) and the in-app view-model.
/// </summary>
public class TicketFormatTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("lineboard-ticketfmt-").FullName;

    public void Dispose() { try { Directory.Delete(_dir, true); } catch { /* best-effort temp cleanup */ } }

    private sealed class Settings : ISettingsService
    {
        public KdsSettings Current { get; } = new();
        public void Save() { }
        public void Reload() { }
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

    private static byte[] Indent(int n) => Encoding.ASCII.GetBytes(string.Format(StockIndent, n));

    private static IEnumerable<(string Name, byte[] Data)> AllFixtures()
    {
        var asm = typeof(TicketFormatTests).Assembly;
        foreach (var res in asm.GetManifestResourceNames().Where(n => n.EndsWith(".bin")))
        {
            using var s = asm.GetManifestResourceStream(res)!;
            using var ms = new MemoryStream();
            s.CopyTo(ms);
            yield return (res, ms.ToArray());
        }
        foreach (var t in TestTickets.All) yield return (t.Name, t.Data);
        yield return ("stock-indent", Indent(5));
    }

    private static string Shape(KdsOrder? o) => o is null ? "null" : JsonSerializer.Serialize(new
    {
        o.OrderNumber, o.ServerName, o.Destination, o.CookTimeMinutes, o.RoundNumber, o.FireAtUtc,
        o.IsTicketComplete, o.IsRemake,
        Items = o.Items.Select(i => new { i.Name, i.Quantity, i.Modifiers, i.SeatLabel }),
    });

    // ── Trace = the real parser ─────────────────────────────────────────────

    [Fact]
    public void Trace_GivesExactlyWhatParseGives_OnEveryFixture_WithAndWithoutRules()
    {
        var custom = new RuleSet { ModifierIndent = 5, StripPrices = false, KeepSectionHeaders = false, CustomStripPatterns = ["Dine In"] };
        int n = 0;
        foreach (var (name, data) in AllFixtures())
        {
            foreach (var rules in new RuleSet?[] { null, new RuleSet(), custom })
            {
                var trace = EscPosParser.Trace(data, "ORDER COMPLETE", rules);
                Assert.True(Shape(EscPosParser.Parse(data, "ORDER COMPLETE", rules)) == Shape(trace.Order), name);
            }
            n++;
        }
        Assert.True(n >= 8, $"only {n} fixtures");
    }

    [Fact]
    public void Trace_LabelsAStockIndentTicketLineByLine()
    {
        // A stock indent ticket has no "Order:" line; the trace must still label every line.
        var trace = EscPosParser.Trace(Indent(42));
        TicketLineKind KindOf(string text) => trace.Lines.First(l => l.Raw.Contains(text)).Kind;

        Assert.NotNull(trace.Order);
        Assert.Equal("42", trace.Order!.OrderNumber);
        Assert.Equal(TicketLineKind.Skipped, KindOf("Station 1"));         // header keyword
        Assert.Equal(TicketLineKind.Skipped, KindOf("-------"));           // separator
        Assert.Equal(TicketLineKind.Order, KindOf("Server: MAYA G."));
        Assert.Equal(TicketLineKind.Destination, KindOf("Dine In"));
        Assert.Equal(TicketLineKind.Item, KindOf("BACON 3"));
        Assert.Equal(TicketLineKind.Modifier, KindOf("WELL DONE"));
        Assert.Equal(TicketLineKind.Footer, KindOf("Sent:"));
        Assert.Equal(TicketLineKind.Footer, KindOf("Ticket: 42"));
        Assert.Equal(TicketLineKind.Empty, trace.Lines[0].Kind);

        var stripped = EscPosParser.Trace(Indent(42), rules: new RuleSet { CustomStripPatterns = ["dine in"] });
        Assert.Equal(TicketLineKind.Stripped, stripped.Lines.First(l => l.Raw.Contains("Dine In")).Kind);
        Assert.Equal("Table: Z1", stripped.Order!.Destination);
    }

    [Fact]
    public void Preview_ShowsTheCard_OrSaysThereIsNone()
    {
        var text = TicketPreview.Render(EscPosParser.Parse(Indent(7)));
        Assert.StartsWith("#7    MAYA G.", text);
        Assert.Contains("1 x SIDE SAUSAGE", text);
        Assert.Contains("      WELL DONE", text);
        Assert.Equal(TicketPreview.NoOrder, TicketPreview.Render(null));
    }

    // ── Captures ────────────────────────────────────────────────────────────

    [Fact]
    public void Captures_NewestFirst_OnlyRealCaptureNames()
    {
        File.WriteAllBytes(Path.Combine(_dir, "ticket_20261005_100000_000.bin"), [1]);
        File.WriteAllBytes(Path.Combine(_dir, "ticket_20261005_120000_000.bin"), [2]);
        File.WriteAllBytes(Path.Combine(_dir, "ticket_20261004_090000_000.bin"), [3]);
        File.WriteAllBytes(Path.Combine(_dir, "ticket_evil name.bin"), [4]);
        File.WriteAllBytes(Path.Combine(_dir, "notes.txt"), [5]);

        var list = TicketCaptures.List(_dir);
        Assert.Equal(new[] { "ticket_20261005_120000_000.bin", "ticket_20261005_100000_000.bin", "ticket_20261004_090000_000.bin" },
            list.Select(c => c.Name).ToArray());
        Assert.Equal(2, TicketCaptures.List(_dir, max: 2).Count);
        Assert.Empty(TicketCaptures.List(Path.Combine(_dir, "missing")));
    }

    [Fact]
    public void Captures_ReadOnlyByListedName_NeverAPath()
    {
        File.WriteAllBytes(Path.Combine(_dir, "ticket_20261005_100000_000.bin"), [9, 8]);
        var outside = Path.Combine(Path.GetDirectoryName(_dir)!, "ticket_20261005_100000_001.bin");
        File.WriteAllBytes(outside, [7]);
        try
        {
            Assert.Equal(new byte[] { 9, 8 }, TicketCaptures.Read(_dir, "ticket_20261005_100000_000.bin"));
            Assert.Null(TicketCaptures.Read(_dir, "../ticket_20261005_100000_001.bin"));
            Assert.Null(TicketCaptures.Read(_dir, outside));
            Assert.Null(TicketCaptures.Read(_dir, "ticket_20261005_100000_001.bin"));   // not in this folder
            Assert.Null(TicketCaptures.Read(_dir, null));

            File.WriteAllBytes(Path.Combine(_dir, "ticket_20261005_100000_002.bin"), new byte[TicketCaptures.MaxCaptureBytes + 1]);
            Assert.Null(TicketCaptures.Read(_dir, "ticket_20261005_100000_002.bin"));
        }
        finally { File.Delete(outside); }
    }

    // ── Rules: form, save, live apply ───────────────────────────────────────

    [Fact]
    public void Form_EditsTheKnobs_KeepsTheRest_AndRefusesBadValues()
    {
        var current = new RuleSet { ItemLineRegex = @"^(\d+)x\s+(.+)", HeaderSkipKeywords = ["KITCHEN"] };
        var errors = new List<string>();
        var r = TicketRules.FromForm(current, new Dictionary<string, string>
        {
            ["modifierIndent"] = "6",
            ["stripPrices"] = "on",
            ["customStrip"] = "  VOID  \r\nvoid\n\nDine In\n" + new string('x', 200),
        }, errors);

        Assert.Equal(6, r.ModifierIndent);
        Assert.True(r.StripPrices);
        Assert.False(r.KeepSectionHeaders);   // unchecked boxes are absent from a form post
        Assert.False(r.SkipEqualsLines);
        Assert.Equal(new[] { "VOID", "Dine In" }, r.CustomStripPatterns);
        Assert.Equal(@"^(\d+)x\s+(.+)", r.ItemLineRegex);                   // not on the form: carried over
        Assert.Equal(new[] { "KITCHEN" }, r.HeaderSkipKeywords);
        Assert.Single(errors);                                             // the 200-char line
        Assert.Equal(new[] { "KDS", "Station 1" }, new RuleSet().HeaderSkipKeywords); // base untouched
        Assert.Equal(3, current.ModifierIndent);

        errors.Clear();
        var bad = TicketRules.FromForm(current, new Dictionary<string, string> { ["modifierIndent"] = "99" }, errors);
        Assert.Equal(3, bad.ModifierIndent);
        Assert.Contains("1 to 20", errors.Single());
    }

    [Fact]
    public void RulesService_Save_WritesAtomically_AndIsLiveAtOnce()
    {
        var path = Path.Combine(_dir, "rules.json");
        var svc = new RulesService(path);
        Assert.Null(svc.Current);

        var edited = new RuleSet { ModifierIndent = 7, CustomStripPatterns = ["Dine In"] };
        svc.Save(edited);
        Assert.Equal(7, svc.Current!.ModifierIndent);
        Assert.False(File.Exists(path + ".tmp"));
        Assert.Equal(7, new RulesService(path).Current!.ModifierIndent);   // what a restart would load

        edited.ModifierIndent = 12;                                       // the editor keeps editing...
        edited.CustomStripPatterns.Add("X");
        Assert.Equal(7, svc.Current.ModifierIndent);                      // ...the live rules do not move
        Assert.Equal(new[] { "Dine In" }, svc.Current.CustomStripPatterns);

        svc.ResetToBuiltIn();
        Assert.Null(svc.Current);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void SavedRules_ApplyToTheVeryNextTicket_WithoutARestart()
    {
        var settings = new Settings();
        settings.Current.PrinterListenAddress = "127.0.0.1";
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        settings.Current.PrinterPort = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();

        var rules = new RulesService(Path.Combine(_dir, "rules.json"));
        var orders = new OrderService(settings);
        var listener = new PrinterListenerService(orders, settings, rules);
        listener.Start();
        try
        {
            Until(() => listener.IsListening);
            void Print(byte[] b)
            {
                using var c = new TcpClient();
                c.Connect(IPAddress.Loopback, settings.Current.PrinterPort);
                c.GetStream().Write(b);
                c.Client.Shutdown(SocketShutdown.Send);
            }

            Print(Indent(101));
            Until(() => orders.GetActiveOrders().Count == 1);
            Assert.Equal("Dine In - Table: Z1", orders.GetActiveOrders()[0].Destination);

            rules.Save(new RuleSet { CustomStripPatterns = ["Dine In"] });   // what the tool's SAVE does
            Print(Indent(102));
            Until(() => orders.GetActiveOrders().Count == 2);
            Assert.Equal("Table: Z1", orders.GetActiveOrders().Single(o => o.OrderNumber == "102").Destination);
        }
        finally { listener.Stop(); }
    }

    private static void Until(Func<bool> cond)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!cond() && DateTime.UtcNow < deadline) Thread.Sleep(20);
        Assert.True(cond());
    }

    // ── LAN page ────────────────────────────────────────────────────────────

    private sealed class Web : IDisposable
    {
        public Settings Settings { get; } = new();
        public RulesService Rules { get; }
        public WebSettingsServer Server { get; }

        public Web(string dir)
        {
            Rules = new RulesService(Path.Combine(dir, "rules.json"));
            var caps = Path.Combine(dir, "captures");
            Directory.CreateDirectory(caps);
            File.WriteAllBytes(Path.Combine(caps, "ticket_20261005_120000_000.bin"), Indent(77));
            File.WriteAllBytes(Path.Combine(caps, "ticket_20261005_130000_000.bin"), Encoding.ASCII.GetBytes(
                "  Server: <b>BOB</b>\r\n  <script>alert(1)</script>\r\n  1  FRIES & \"DIP\" </textarea>\r\n  Ticket: 8\r\n"));
            Server = new WebSettingsServer(Settings, rules: Rules)
            {
                CaptureDir = caps,
                BindAddress = IPAddress.Loopback,
                PortOverride = 0,
                SessionSecret = RandomNumberGenerator.GetBytes(32),
            };
            Server.Start();
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (Server.BoundPort == 0 && DateTime.UtcNow < deadline) Thread.Sleep(10);
            Assert.NotEqual(0, Server.BoundPort);
        }

        public void Dispose() => Server.Stop();
    }

    private sealed record Reply(string Status, string Head, string Body);

    private static Reply Http(int port, string method, string path, string? body = null, string? cookie = null, string? origin = null)
    {
        using var c = new TcpClient();
        c.Connect(IPAddress.Loopback, port);
        var s = c.GetStream();
        var sb = new StringBuilder($"{method} {path} HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\n");
        if (cookie is not null) sb.Append($"Cookie: {cookie}\r\n");
        if (origin is not null) sb.Append($"Origin: {origin}\r\n");
        if (body is not null)
            sb.Append($"Content-Type: application/x-www-form-urlencoded\r\nContent-Length: {Encoding.UTF8.GetByteCount(body)}\r\n");
        sb.Append("Connection: close\r\n\r\n");
        if (body is not null) sb.Append(body);
        s.Write(Encoding.UTF8.GetBytes(sb.ToString()));
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        var all = Encoding.UTF8.GetString(ms.ToArray());
        int split = all.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        var head = split < 0 ? all : all[..split];
        return new Reply(head.Split("\r\n")[0], head, split < 0 ? "" : all[(split + 4)..]);
    }

    [Fact]
    public void Page_ListsCaptures_ShowsRawBesideParsed_AndEscapesTicketText()
    {
        using var web = new Web(_dir);
        var page = Http(web.Server.BoundPort, "GET", "/tickets?f=ticket_20261005_130000_000.bin");
        Assert.Contains("200", page.Status);
        Assert.Contains("ticket_20261005_120000_000.bin", page.Body);   // listed
        Assert.Contains("RAW TICKET", page.Body);
        Assert.Contains("PARSED", page.Body);

        Assert.DoesNotContain("<script>alert(1)</script>", page.Body);
        Assert.DoesNotContain("<b>BOB</b>", page.Body);
        Assert.DoesNotContain("</textarea>\"", page.Body);
        Assert.Contains("&lt;script&gt;alert(1)&lt;/script&gt;", page.Body);
        Assert.Contains("&lt;b&gt;BOB&lt;/b&gt;", page.Body);           // the parsed server name too
        Assert.Contains("FRIES &amp; &quot;DIP&quot; &lt;/textarea&gt;", page.Body);
        Assert.Equal(1, CountOf(page.Body, "</textarea>"));               // only the form's own

        var def = Http(web.Server.BoundPort, "GET", "/tickets");          // newest when none picked
        Assert.Contains("RAW TICKET &mdash; ticket_20261005_130000_000.bin", def.Body);
        var traversal = Http(web.Server.BoundPort, "GET", "/tickets?f=..%2F..%2Fsettings.json");
        Assert.Contains("200", traversal.Status);
        Assert.DoesNotContain("settings.json</h2>", traversal.Body);
    }

    private static int CountOf(string s, string what)
    {
        int n = 0, i = 0;
        while ((i = s.IndexOf(what, i, StringComparison.Ordinal)) >= 0) { n++; i += what.Length; }
        return n;
    }

    [Fact]
    public void Preview_ShowsTheEffect_ButSavesNothing_ThenSaveIsLive()
    {
        using var web = new Web(_dir);
        const string form = "f=ticket_20261005_120000_000.bin&modifierIndent=3&stripPrices=on&keepSectionHeaders=on" +
                            "&skipEqualsLines=on&skipSeparatorDashes=on&customStrip=Dine+In";
        var first = Http(web.Server.BoundPort, "GET", "/tickets?f=ticket_20261005_120000_000.bin");
        Assert.DoesNotContain("formaction=\"/tickets/save\"", first.Body);   // no SAVE before a preview

        var preview = Http(web.Server.BoundPort, "POST", "/tickets/preview", form);
        Assert.Contains("200", preview.Status);
        Assert.Contains("PREVIEW: these rules are not saved yet", preview.Body);
        Assert.Contains("formaction=\"/tickets/save\"", preview.Body);
        Assert.Contains("addEventListener('input',stale)", preview.Body);   // an edit after preview hides SAVE
        Assert.Contains("PARSED WITH THE RULES IN USE NOW", preview.Body);
        Assert.Contains("STRIPPED", preview.Body);
        Assert.Null(web.Rules.Current);
        Assert.False(File.Exists(web.Rules.RulesPath));

        var save = Http(web.Server.BoundPort, "POST", "/tickets/save", form);
        Assert.Contains("303", save.Status);
        Assert.Contains("Location: /tickets?f=ticket_20261005_120000_000.bin&saved=1", save.Head);
        Assert.Equal(new[] { "Dine In" }, web.Rules.Current!.CustomStripPatterns);
        Assert.Contains("Saved. The next ticket", Http(web.Server.BoundPort, "GET", "/tickets?saved=1").Body);

        var bad = Http(web.Server.BoundPort, "POST", "/tickets/save", "modifierIndent=0&customStrip=");
        Assert.Contains("200", bad.Status);                                // shown back, not saved
        Assert.Equal(new[] { "Dine In" }, web.Rules.Current!.CustomStripPatterns);

        var reset = Http(web.Server.BoundPort, "POST", "/tickets/reset", "f=");
        Assert.Contains("303", reset.Status);
        Assert.Null(web.Rules.Current);
    }

    [Fact]
    public void ChangesFromAnotherSite_AreRefused()
    {
        using var web = new Web(_dir);
        var r = Http(web.Server.BoundPort, "POST", "/tickets/save", "modifierIndent=9", origin: "http://evil.example");
        Assert.Contains("403", r.Status);
        Assert.Null(web.Rules.Current);
        var same = Http(web.Server.BoundPort, "POST", "/tickets/save", "modifierIndent=9",
            origin: $"http://127.0.0.1:{web.Server.BoundPort}");
        Assert.Contains("303", same.Status);
    }

    [Fact]
    public void Page_SitsBehindTheAdminPin_WhenItIsOn()
    {
        using var web = new Web(_dir);
        Assert.Equal(AdminPinResult.Ok, KioskPins.SetAdminPin(web.Settings.Current, null, "4321"));
        web.Settings.Current.AdminPinRequired = true;

        var get = Http(web.Server.BoundPort, "GET", "/tickets");
        Assert.Contains("401", get.Status);
        Assert.Contains("Enter the admin PIN", get.Body);
        Assert.DoesNotContain("ticket_2026", get.Body);
        Assert.Contains("401", Http(web.Server.BoundPort, "POST", "/tickets/save", "modifierIndent=9").Status);
        Assert.Contains("401", Http(web.Server.BoundPort, "POST", "/tickets/preview", "modifierIndent=9").Status);
        Assert.Null(web.Rules.Current);

        var signIn = Http(web.Server.BoundPort, "POST", "/admin-pin", "pin=4321");
        var cookie = signIn.Head.Split("\r\n").First(l => l.StartsWith("Set-Cookie: " + WebSettingsServer.AdminCookie))
            ["Set-Cookie: ".Length..].Split(';')[0];
        Assert.Contains("RAW TICKET", Http(web.Server.BoundPort, "GET", "/tickets", cookie: cookie).Body);
    }

    [Fact]
    public void SettingsPage_LinksTheTicketFormatPage()
    {
        using var web = new Web(_dir);
        Assert.Contains("href=\"/tickets\"", Http(web.Server.BoundPort, "GET", "/").Body);
        Assert.Contains("href=\"/tickets\"", Http(web.Server.BoundPort, "GET", "/logs").Body);
    }

    // ── In-app tool view-model ──────────────────────────────────────────────

    private TicketToolViewModel NewTool(RulesService rules, Action? close = null)
    {
        var caps = Path.Combine(_dir, "caps");
        Directory.CreateDirectory(caps);
        File.WriteAllBytes(Path.Combine(caps, "ticket_20261005_120000_000.bin"), Indent(55));
        return new TicketToolViewModel(rules, new Settings(), caps, close ?? (() => { }));
    }

    [Fact]
    public void Tool_StartsFromTheRulesInForce_NotItsOwnDefaults()
    {
        var path = Path.Combine(_dir, "rules.json");
        var none = NewTool(new RulesService(path));
        Assert.Equal(3, none.ModifierIndent);                    // RuleSet default (the old exe started at 4)
        Assert.False(none.HasUnsavedRules);
        Assert.NotNull(none.SelectedFile);
        Assert.Contains("#55", none.PreviewText);
        Assert.Contains(none.Lines, l => l.Kind == "MODIFIER" && l.RawText.Contains("WELL DONE"));

        var svc = new RulesService(path);
        svc.Save(new RuleSet { ModifierIndent = 6, ItemLineRegex = @"^(\d+)\s+(.+)", CustomStripPatterns = ["VOID"] });
        var tool = NewTool(svc);
        Assert.Equal(6, tool.ModifierIndent);
        Assert.Equal(new[] { "VOID" }, tool.CustomStrips);
        Assert.False(tool.HasUnsavedRules);
    }

    [Fact]
    public void Tool_StripAndSave_IsLive_AndCloseAsksWhenUnsaved()
    {
        var svc = new RulesService(Path.Combine(_dir, "rules.json"));
        var closed = 0;
        var tool = NewTool(svc, () => closed++);

        tool.SelectedLine = tool.Lines.First(l => l.RawText.Contains("Dine In"));
        tool.StripSelectedLineCommand.Execute(null);
        Assert.Equal(new[] { "Dine In" }, tool.CustomStrips);
        Assert.Contains(tool.Lines, l => l.Kind == "STRIPPED");
        Assert.True(tool.HasUnsavedRules);
        Assert.Null(svc.Current);                                 // nothing live until SAVE

        tool.RequestCloseCommand.Execute(null);
        Assert.True(tool.ConfirmingClose);
        Assert.Equal(0, closed);
        tool.KeepEditingCommand.Execute(null);

        tool.SaveCommand.Execute(null);
        Assert.Equal(new[] { "Dine In" }, svc.Current!.CustomStripPatterns);
        Assert.False(tool.HasUnsavedRules);
        Assert.True(tool.FooterIsGood);
        tool.RequestCloseCommand.Execute(null);
        Assert.Equal(1, closed);
    }

    [Fact]
    public void Tool_TappingAStrippedLineAgain_UndoesTheStrip()
    {
        var svc = new RulesService(Path.Combine(_dir, "rules.json"));
        var tool = NewTool(svc);

        tool.SelectedLine = tool.Lines.First(l => l.RawText.Contains("Dine In"));
        Assert.Equal("STRIP LINE", tool.StripButtonText);
        tool.StripSelectedLineCommand.Execute(null);
        Assert.Equal(new[] { "Dine In" }, tool.CustomStrips);
        Assert.NotNull(tool.SelectedLine);                         // still selected after the reparse
        Assert.Equal("UNSTRIP LINE", tool.StripButtonText);

        tool.StripSelectedLineCommand.Execute(null);
        Assert.Empty(tool.CustomStrips);
        Assert.DoesNotContain(tool.Lines, l => l.Kind == "STRIPPED" && l.RawText.Contains("Dine In"));
        Assert.Equal("STRIP LINE", tool.StripButtonText);
        Assert.False(tool.HasUnsavedRules);
    }

    [Fact]
    public void Settings_OpeningTheTool_IsNotAnUnsavedChange_AndEscClosesItFirst()
    {
        var settingsFile = Path.Combine(_dir, "settings.json");
        var settings = new SettingsService(settingsFile);
        var rules = new RulesService(Path.Combine(_dir, "rules.json"));
        var vm = new SettingsViewModel(settings, rules);
        Assert.True(vm.CanOpenTicketTool);
        Assert.False(new SettingsViewModel(settings).CanOpenTicketTool);

        vm.OpenTicketToolCommand.Execute(null);
        Assert.True(vm.IsTicketToolOpen);
        Assert.False(vm.HasUnsavedChanges, string.Join(",", vm.UnsavedChangeNames()));

        vm.CloseTicketTool();                                      // Esc, nothing edited: closes
        Assert.False(vm.IsTicketToolOpen);
    }
}
