using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using LineBoard.Core.Relay;
using LineBoard.Core.Settings;

namespace LineBoard.Core.Services;

public interface IWebSettingsServer
{
    void Start();
    void Stop();
    /// <summary>Raised (on a background thread) after settings are changed via the web page.</summary>
    event Action? SettingsChanged;

    /// <summary>Supplies the JSON served at <c>/health</c>. Set by the app at startup.</summary>
    Func<string>? HealthJson { get; set; }

    /// <summary>The port actually bound (0 until listening). Lets tests bind port 0.</summary>
    int BoundPort { get; }
}

/// <summary>
/// A tiny, best-effort HTTP server (raw TcpListener — no ASP.NET/Kestrel, no urlacl) that
/// serves a settings page on the LAN so the KDS can be configured from a phone/laptop browser.
///
/// RELIABILITY FIRST: every listener/request path is wrapped so a web-server failure (port in
/// use, bind denied, malformed request) can NEVER crash or block the kitchen display. If it
/// can't bind, the KDS simply runs without the remote page.
/// </summary>
public partial class WebSettingsServer : IWebSettingsServer
{
    private readonly ISettingsService _settings;
    private readonly IBoardRelay? _relay;
    private CancellationTokenSource? _cts;
    private TcpListener? _listener;

    public event Action? SettingsChanged;

    private static readonly string LogPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "LineBoard", "websettings.log");

    private static readonly Regex HexRx = new("^#[0-9A-Fa-f]{6}$", RegexOptions.Compiled);

    public WebSettingsServer(ISettingsService settings, IBoardRelay? relay = null, IRulesService? rules = null,
        LineBoard.Core.Licensing.ILicenseService? license = null)
    {
        _settings = settings;
        _relay = relay;
        _rules = rules;
        _license = license;
    }

    /// <summary>
    /// Where the published browser board lives: <c>wwwroot/board</c> beside the exe, which is
    /// where the LineBoard.Desktop publish step copies LineBoard.Browser's output.
    /// </summary>
    public string BoardRoot { get; set; } = Path.Combine(AppContext.BaseDirectory, "wwwroot", "board");

    /// <summary>Bind address. Any (the LAN) in the app; tests use loopback.</summary>
    public IPAddress BindAddress { get; set; } = IPAddress.Any;

    /// <summary>Port override (0 = pick a free one). Null = KdsSettings.WebSettingsPort.</summary>
    public int? PortOverride { get; set; }

    public int BoundPort { get; private set; }

    /// <summary>
    /// Live health, filled in by the app (listener + feed + UI liveness). Support's first question
    /// when a kitchen says "tickets stopped" is which link of the chain is down; this answers it
    /// remotely without reading raw log text.
    /// </summary>
    public Func<string>? HealthJson { get; set; }

    public void Start()
    {
        try
        {
            // The browser board rides this server, so either feature starts it. With only the
            // board on, every non-board route answers 404 (see HandleClientAsync).
            if (!_settings.Current.WebSettingsEnabled && !_settings.Current.BrowserBoardEnabled)
            { Log("Disabled by settings"); return; }
            _cts = new CancellationTokenSource();
            _ = Task.Run(() => RunAsync(_cts.Token));
        }
        catch (Exception ex) { Log($"Start failed (ignored): {ex.Message}"); }
    }

    public void Stop()
    {
        try { _cts?.Cancel(); _listener?.Stop(); _relay?.Stop(); } catch { /* best effort */ }
    }

    private async Task RunAsync(CancellationToken ct)
    {
        int port = PortOverride ?? _settings.Current.WebSettingsPort;
        try
        {
            _listener = new TcpListener(BindAddress, port);
            _listener.Start();
            BoundPort = ((IPEndPoint)_listener.LocalEndpoint).Port;
            Log($"Listening on {BindAddress}:{BoundPort}");
        }
        catch (Exception ex)
        {
            Log($"Bind failed on {port} (ignored — KDS runs without remote settings): {ex.Message}");
            return;
        }

        while (!ct.IsCancellationRequested)
        {
            try
            {
                var client = await _listener.AcceptTcpClientAsync(ct);
                _ = Task.Run(() => HandleClientAsync(client));   // each request isolated
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex) { Log($"Accept error (ignored): {ex.Message}"); }
        }

        try { _listener.Stop(); } catch { } // already stopped or disposed
        Log("Stopped");
    }

    private async Task HandleClientAsync(TcpClient client)
    {
        // Any failure here must be swallowed — never let a bad request escape this method.
        try
        {
            using (client)
            {
                client.ReceiveTimeout = 5000;
                client.SendTimeout = 5000;
                var stream = client.GetStream();

                var (method, path, headers, body) = ReadRequest(stream);
                if (method == null) return;

                var route = path.Split('?', 2)[0];   // ignore any query string

                if (route == "/board" || route.StartsWith("/board/"))
                {
                    await HandleBoardAsync(client, stream, method, route, headers, body);
                    return;
                }

                // Browser-board-only mode: the settings page and logs stay off.
                if (!_settings.Current.WebSettingsEnabled)
                {
                    WriteResponse(stream, "404 Not Found", "text/plain", "not found");
                    return;
                }

                // "Require PIN for admin panel" (WebSettingsServer.Pins.cs): every route below.
                if (TryHandleAdminAuth(client, stream, method, route, headers, body)) return;

                // Ticket Format page (WebSettingsServer.TicketFormat.cs): behind the admin gate above.
                if (route == "/tickets" || route.StartsWith("/tickets/"))
                {
                    HandleTicketFormat(stream, method, route, QueryOf(path), headers, body);
                }
                else if (route == "/license")
                {
                    HandleLicense(stream, method, headers, body);   // WebSettingsServer.License.cs
                }
                else if (method == "POST" && route == "/bugreport")
                {
                    WriteResponse(stream, "200 OK", "text/html", await HandleBugReportAsync(body));
                }
                else if (method == "POST" && route.StartsWith("/save"))
                {
                    ApplyForm(body);
                    try { _settings.Save(); } catch (Exception ex) { Log($"Save failed: {ex.Message}"); }
                    SettingsChanged?.Invoke();
                    // PRG: redirect back to GET so a refresh doesn't re-submit.
                    WriteResponse(stream, "303 See Other", "text/html", "", extraHeaders: "Location: /\r\n");
                }
                else if (method == "GET" && route == "/health")
                {
                    WriteResponse(stream, "200 OK", "application/json",
                        HealthJson?.Invoke() ?? "{\"status\":\"unknown\"}");
                }
                else if (method == "GET" && route == "/logs")
                {
                    WriteResponse(stream, "200 OK", "text/html", RenderLogsIndex());
                }
                else if (method == "GET" && route == "/logs/captures.zip")
                {
                    WriteCapturesZip(stream);
                }
                else if (method == "GET" && route.StartsWith("/logs/"))
                {
                    WriteLogFile(stream, route["/logs/".Length..]);
                }
                else
                {
                    WriteResponse(stream, "200 OK", "text/html", RenderPage());
                }
            }
        }
        catch (Exception ex) { Log($"Request error (ignored): {ex.Message}"); }
    }

    // ── Minimal HTTP read: request line + headers, then exactly Content-Length body bytes ──
    private static (string? method, string path, Dictionary<string, string> headers, string body)
        ReadRequest(NetworkStream stream)
    {
        var buf = new byte[8192];
        var ms = new MemoryStream();
        int headerEnd = -1;

        // Read until we have the full header block (\r\n\r\n).
        while (headerEnd < 0)
        {
            int read = stream.Read(buf, 0, buf.Length);
            if (read == 0) break;
            ms.Write(buf, 0, read);
            var arr = ms.GetBuffer();
            headerEnd = IndexOfDoubleCrlf(arr, (int)ms.Length);
            if (ms.Length > 64 * 1024) break; // guard against runaway
        }

        var all = ms.ToArray();
        if (headerEnd < 0) return (null, "", new(), "");

        var headerText = Encoding.ASCII.GetString(all, 0, headerEnd);
        var lines = headerText.Split("\r\n");
        var requestLine = lines.Length > 0 ? lines[0].Split(' ') : Array.Empty<string>();
        if (requestLine.Length < 2) return (null, "", new(), "");
        string method = requestLine[0];
        string path = requestLine[1];

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 1; i < lines.Length; i++)
        {
            int c = lines[i].IndexOf(':');
            if (c > 0) headers[lines[i][..c].Trim()] = lines[i][(c + 1)..].Trim();
        }

        string body = "";
        if (headers.TryGetValue("Content-Length", out var cls) && int.TryParse(cls, out int cl) && cl > 0)
        {
            // Refuse an oversized body BEFORE buffering it. Content-Length is attacker-controlled and
            // was read as a signed int (up to ~2 GB); the old loop buffered the whole thing, so a single
            // POST could OOM-crash the display. The settings form is a few hundred bytes — cap hard.
            const int MaxBodyBytes = 64 * 1024;
            if (cl > MaxBodyBytes) return (null, "", new(), "");

            int bodyStart = headerEnd + 4;
            var bodyBytes = new MemoryStream();
            int already = all.Length - bodyStart;
            if (already > 0) bodyBytes.Write(all, bodyStart, Math.Min(already, cl));
            while (bodyBytes.Length < cl)
            {
                int read = stream.Read(buf, 0, (int)Math.Min(buf.Length, cl - bodyBytes.Length));
                if (read == 0) break;
                bodyBytes.Write(buf, 0, read);
            }
            body = Encoding.UTF8.GetString(bodyBytes.ToArray());
        }

        return (method, path, headers, body);
    }

    private static int IndexOfDoubleCrlf(byte[] a, int len)
    {
        for (int i = 0; i + 3 < len; i++)
            if (a[i] == 13 && a[i + 1] == 10 && a[i + 2] == 13 && a[i + 3] == 10) return i;
        return -1;
    }

    private static void WriteResponse(NetworkStream stream, string status, string contentType,
        string body, string extraHeaders = "")
    {
        var bytes = Encoding.UTF8.GetBytes(body);
        var head = $"HTTP/1.1 {status}\r\n" +
                   $"Content-Type: {contentType}; charset=utf-8\r\n" +
                   $"Content-Length: {bytes.Length}\r\n" +
                   "Cache-Control: no-store\r\n" +
                   extraHeaders +
                   "Connection: close\r\n\r\n";
        var headBytes = Encoding.ASCII.GetBytes(head);
        stream.Write(headBytes, 0, headBytes.Length);
        if (bytes.Length > 0) stream.Write(bytes, 0, bytes.Length);
        stream.Flush();
    }


    // ── Apply posted form to settings (validated; bad values keep the current value) ──
    private void ApplyForm(string body)
    {
        var f = ParseForm(body);
        var s = _settings.Current;

        // ColumnCount is not on this form: every skin sizes its cards from TEXT
        // SIZE, so "Columns (cards visible)" did nothing. A post from an old cached page that still
        // carries columnCount is ignored; the stored value (and old settings.json files) stay valid.
        s.WarningMinutes   = ClampInt(f, "warningMinutes", s.WarningMinutes, 0, 600);
        s.OverdueMinutes   = ClampInt(f, "overdueMinutes", s.OverdueMinutes, 0, 600);
        s.ItemFontSize     = ClampInt(f, "itemFontSize", s.ItemFontSize, 10, 48);
        s.AutoBumpSeconds  = ClampInt(f, "autoBumpSeconds", s.AutoBumpSeconds, 0, 86400);
        // PrinterPort is DELIBERATELY not settable here. This endpoint is unauthenticated on the LAN,
        // and clamping only prevents crashes, not hostile-but-valid values: a POST of a different
        // in-range port silently rebinds the listener off the port the POS prints to, so the kitchen
        // stops receiving tickets. The listen port is a
        // console-only setting (the local settings modal), never changeable over the network form.

        s.ItemColor             = Hex(f, "itemColor", s.ItemColor);
        s.ModifierColor         = Hex(f, "modifierColor", s.ModifierColor);
        s.CardNormalColor       = Hex(f, "cardNormalColor", s.CardNormalColor);
        s.ScreenBackgroundColor = Hex(f, "screenBackgroundColor", s.ScreenBackgroundColor);

        // Checkboxes only POST when checked, so absence == false.
        s.TwoTouchBump        = f.ContainsKey("twoTouchBump");
        s.RequireAllItemsToBump = f.ContainsKey("requireAllItemsToBump");
        s.ItemByItemBump      = f.ContainsKey("itemByItemBump");
        s.ArrivalSoundEnabled = f.ContainsKey("arrivalSoundEnabled");
        s.FrozenPaneEnabled   = f.ContainsKey("frozenPaneEnabled");
        s.AllowMinimize       = f.ContainsKey("allowMinimize");

        Log($"Applied: warn={s.WarningMinutes} over={s.OverdueMinutes} " +
            $"card={s.CardNormalColor} item={s.ItemColor} split={s.FrozenPaneEnabled}");
    }

    private static Dictionary<string, string> ParseForm(string body)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in body.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = pair.IndexOf('=');
            string k = eq >= 0 ? pair[..eq] : pair;
            string v = eq >= 0 ? pair[(eq + 1)..] : "";
            d[Uri.UnescapeDataString(k.Replace('+', ' '))] = Uri.UnescapeDataString(v.Replace('+', ' '));
        }
        return d;
    }

    private static int ClampInt(Dictionary<string, string> f, string key, int cur, int min, int max)
        => f.TryGetValue(key, out var v) && int.TryParse(v, out var n) ? Math.Clamp(n, min, max) : cur;

    private static string Hex(Dictionary<string, string> f, string key, string cur)
        => f.TryGetValue(key, out var v) && HexRx.IsMatch(v.Trim()) ? v.Trim().ToUpperInvariant() : cur;

    // ── HTML ──────────────────────────────────────────────────────────────────
    private string RenderPage()
    {
        var s = _settings.Current;
        string Chk(bool b) => b ? "checked" : "";
        return $$"""
<!doctype html><html><head><meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>LineBoard Settings</title>
<style>
 body{font-family:system-ui,Segoe UI,Arial;background:#15151f;color:#e6e6f0;margin:0;padding:18px}
 h1{font-size:20px;margin:0 0 16px}
 .card{background:#1e1e2e;border:1px solid #333;border-radius:10px;padding:16px;max-width:520px;margin:0 auto 16px}
 label{display:block;margin:10px 0 4px;color:#aab;font-size:13px}
 input[type=number],input[type=text]{width:100%;box-sizing:border-box;padding:9px;border-radius:6px;border:1px solid #444;background:#12121c;color:#fff;font-size:16px}
 .row{display:flex;gap:12px}.row>div{flex:1}
 .sw{display:flex;align-items:center;gap:8px;margin:12px 0}
 .sw input{width:20px;height:20px}
 .clr{display:flex;gap:8px;align-items:center}.clr input[type=color]{width:46px;height:38px;padding:0;border:0;background:none}
 button{width:100%;padding:13px;margin-top:16px;border:0;border-radius:8px;background:#1b7a3e;color:#fff;font-size:17px;font-weight:bold}
 .hint{color:#778;font-size:12px;margin-top:4px}
</style></head><body>
<form method="post" action="/save" class="card">
 <h1>LineBoard Kitchen Display — Settings</h1>
 <div><label>Item font size</label><input type="number" name="itemFontSize" value="{{s.ItemFontSize}}" min="10" max="48"></div>
 <div class="row">
  <div><label>Warning (min)</label><input type="number" name="warningMinutes" value="{{s.WarningMinutes}}" min="0"></div>
  <div><label>Overdue (min)</label><input type="number" name="overdueMinutes" value="{{s.OverdueMinutes}}" min="0"></div>
 </div>
 <div class="row">
  <div><label>Printer port (console-only)</label><input type="number" value="{{s.PrinterPort}}" disabled></div>
  <div><label>Auto-bump (sec, 0=off)</label><input type="number" name="autoBumpSeconds" value="{{s.AutoBumpSeconds}}" min="0"></div>
 </div>
 {{ColorField("Card body", "cardNormalColor", s.CardNormalColor)}}
 {{ColorField("Item text", "itemColor", s.ItemColor)}}
 {{ColorField("Modifier text", "modifierColor", s.ModifierColor)}}
 {{ColorField("Screen background", "screenBackgroundColor", s.ScreenBackgroundColor)}}
 {{SwitchRow(s.EnableStickySplit, "frozenPaneEnabled", "Sticky split (pin In-Progress to a fixed left pane)", s.FrozenPaneEnabled)}}
 {{SwitchRow(s.EnableTwoTouchBump, "twoTouchBump", "Two-touch bump", s.TwoTouchBump)}}
 {{SwitchRow(true, "requireAllItemsToBump", "Check all items before bump", s.RequireAllItemsToBump)}}
 {{SwitchRow(true, "itemByItemBump", "Bump item by item (last line clears the ticket; Recall undoes it)", s.ItemByItemBump)}}
 {{SwitchRow(true, "arrivalSoundEnabled", "Chime on new ticket", s.ArrivalSoundEnabled)}}
 {{SwitchRow(true, "allowMinimize", "Allow minimize (not always on top; Alt-Tab works and the board shows a MINIMIZE button)", s.AllowMinimize)}}
 <button type="submit">Save — applies live</button>
 <div class="hint">Changes apply immediately on the kitchen display.</div>
</form>
{{(s.BrowserBoardEnabled ? "<div style=\"text-align:center;margin-bottom:12px\"><a href=\"/board/\" style=\"color:#6ea8fe;text-decoration:none\">Open the browser board &rarr;</a></div>" : "")}}
<div style="text-align:center"><a href="/logs" style="color:#6ea8fe;text-decoration:none">View diagnostics / logs &rarr;</a></div>
{{(_rules is null ? "" : "<div style=\"text-align:center;margin-top:12px\"><a href=\"/tickets\" style=\"color:#6ea8fe;text-decoration:none\">Ticket format (how printed tickets are read) &rarr;</a></div>")}}
{{LicenseCard()}}
{{(BugReports.Current is null ? "" : BugReportForm)}}
</body></html>
""";
    }

    private const string BugReportForm = """
<form method="post" action="/bugreport" class="card" style="margin-top:16px">
 <h1>Send bug report</h1>
 <label>What went wrong? (optional)</label>
 <input type="text" name="note" maxlength="2000" placeholder="e.g. tickets missing since lunch">
 <button type="submit" style="background:#2f4f8f">Send to the developer</button>
 <div class="hint">Sends this KDS's log and settings (passwords and PINs removed) with your note.</div>
</form>
""";

    private static string ColorField(string label, string name, string hex)
    {
        // A native colour picker plus a text box (kept in sync) so techs never type a bad code.
        return $$"""
 <label>{{label}}</label>
 <div class="clr">
  <input type="color" value="{{hex}}" oninput="this.nextElementSibling.value=this.value.toUpperCase()">
  <input type="text" name="{{name}}" value="{{hex}}" pattern="#[0-9A-Fa-f]{6}" style="flex:1"
         oninput="this.previousElementSibling.value=this.value">
 </div>
""";
    }

    // A checkbox row that renders only when the feature is enabled for this deployment.
    private static string SwitchRow(bool show, string name, string label, bool value)
        => show
            ? $"""<div class="sw"><input type="checkbox" name="{name}" {(value ? "checked" : "")}><label style="margin:0">{label}</label></div>"""
            : "";

    private static void Log(string msg)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
            File.AppendAllText(LogPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {msg}{Environment.NewLine}");
            CapLog(LogPath);
        }
        catch { /* never crash on logging */ }
    }

    // Keep the log from growing without bound over a long deployment: trim to the most recent
    // ~256 KB (from a line boundary) once it passes 512 KB.
    internal static void CapLog(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (info.Length <= 512 * 1024) return;
            var bytes = File.ReadAllBytes(path);
            int start = bytes.Length - 256 * 1024;
            while (start < bytes.Length && bytes[start] != (byte)'\n') start++;
            if (start < bytes.Length) start++;
            File.WriteAllBytes(path, bytes[start..]);
        }
        catch { /* best effort */ }
    }
}
