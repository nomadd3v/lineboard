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
    /// when a kitchen says "tickets stopped" is which link of the chain is down; before this there
    /// was no way to answer it remotely except reading raw log text.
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

        try { _listener.Stop(); } catch { }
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

    // ── /board — the browser board (opt-in: KdsSettings.BrowserBoardEnabled) ──────────────
    // /board        -> redirect to /board/ (relative asset paths in index.html need the slash)
    // /board/       -> index.html of the published LineBoard.Browser app
    // /board/<file> -> that file, from a whitelist built by enumerating BoardRoot
    // /board/ws     -> WebSocket upgrade, handed to IBoardRelay
    // /board/pin, /board/session and the PIN screen in place of index.html: WebSettingsServer.Pins.cs
    // Everything answers 404 while the setting is off, read live on every request.
    private async Task HandleBoardAsync(TcpClient client, NetworkStream stream, string method,
        string route, Dictionary<string, string> headers, string body)
    {
        if (_relay is null || !_settings.Current.BrowserBoardEnabled)
        {
            WriteResponse(stream, "404 Not Found", "text/plain", "not found");
            return;
        }

        // BOARD PIN (WebSettingsServer.Pins.cs): the PIN screen, sign-in and the socket check.
        if (TryHandleBoardAuth(client, stream, method, route, headers, body, out var wsAuthorized)) return;

        if (route == "/board/ws")
        {
            await AcceptBoardSocketAsync(client, stream, headers, wsAuthorized);
            return;
        }

        if (method != "GET" && method != "HEAD")
        {
            WriteResponse(stream, "405 Method Not Allowed", "text/plain", "GET only");
            return;
        }

        if (route == "/board")
        {
            WriteResponse(stream, "301 Moved Permanently", "text/plain", "", extraHeaders: "Location: /board/\r\n");
            return;
        }

        var rel = route["/board/".Length..];
        if (rel.Length == 0) rel = "index.html";
        try { rel = Uri.UnescapeDataString(rel); } catch { }

        var files = BoardFiles();
        if (rel.EndsWith(".br", StringComparison.OrdinalIgnoreCase) || !files.TryGetValue(rel, out var full))
        {
            WriteResponse(stream, "404 Not Found", "text/plain",
                files.Count == 0 ? "browser board is not installed on this KDS" : "not found");
            return;
        }

        // Pre-compressed .gz copy when the browser takes gzip. Only gzip ships (the Desktop publish
        // drops the WASM build's .br copies): a plain-HTTP LAN origin never offers br, so brotli
        // was deploy weight no tablet used. A stray .br file is never served.
        string? encoding = null;
        headers.TryGetValue("Accept-Encoding", out var ae);
        if (AcceptsEncoding(ae, "gzip") && files.TryGetValue(rel + ".gz", out var gz))
        {
            full = gz;
            encoding = "gzip";
        }

        client.SendTimeout = 60_000;   // the runtime is megabytes; a slow tablet must not time out
        WriteFileResponse(stream, full, rel, encoding, headers, headOnly: method == "HEAD");
    }

    /// <summary>
    /// True when an Accept-Encoding header lists <paramref name="coding"/> without q=0.
    /// </summary>
    public static bool AcceptsEncoding(string? acceptEncoding, string coding)
    {
        if (string.IsNullOrEmpty(acceptEncoding)) return false;
        foreach (var part in acceptEncoding.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var bits = part.Split(';', StringSplitOptions.TrimEntries);
            if (!bits[0].Equals(coding, StringComparison.OrdinalIgnoreCase)) continue;
            foreach (var param in bits.Skip(1))
            {
                if (param.StartsWith("q=", StringComparison.OrdinalIgnoreCase)
                    && double.TryParse(param[2..], System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out var q) && q <= 0)
                    return false;
            }
            return true;
        }
        return false;
    }

    /// <summary>
    /// Cache-Control for a board file. The .NET 8 WASM publish fingerprints only the runtime
    /// JS modules (dotnet.native.8.0.31.ieekuwf358.js); those can never change under their
    /// name, so they are immutable for a year. Everything else (index.html, main.js, app.css,
    /// dotnet.js, blazor.boot.json, and the assemblies, which keep plain names) must be
    /// revalidated on every load: no-cache plus an ETag, answered 304 when unchanged. The
    /// .NET loader fetches with cache: "no-cache" anyway and checks each assembly against the
    /// integrity hash in blazor.boot.json, so a stale long-lived assembly would break the page.
    /// </summary>
    public static string BoardCacheControl(string rel) =>
        FingerprintedAsset.IsMatch(rel) ? "public, max-age=31536000, immutable" : "no-cache";

    private static readonly System.Text.RegularExpressions.Regex FingerprintedAsset = new(
        @"^_framework/[^/]+\.\d+\.\d+\.\d+\.[a-z0-9]{10}\.(js|wasm)$",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private Dictionary<string, string>? _boardFiles;
    private string? _boardFilesRoot;

    /// <summary>
    /// Exact relative path -> full path, enumerated once from BoardRoot. Requests are matched
    /// against this table and never combined into a path, so "..", rooted paths ("C:/...") and
    /// encoded tricks have nothing to resolve against.
    /// </summary>
    private Dictionary<string, string> BoardFiles()
    {
        var root = BoardRoot;
        var cached = _boardFiles;
        if (cached is not null && cached.Count > 0 && _boardFilesRoot == root) return cached;

        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            if (Directory.Exists(root))
            {
                var fullRoot = Path.GetFullPath(root);
                foreach (var f in Directory.EnumerateFiles(fullRoot, "*", SearchOption.AllDirectories))
                    map[Path.GetRelativePath(fullRoot, f).Replace('\\', '/')] = f;
            }
        }
        catch (Exception ex) { Log($"board file scan failed: {ex.Message}"); }
        _boardFiles = map;
        _boardFilesRoot = root;
        return map;
    }

    public static string BoardMime(string rel) => Path.GetExtension(rel).ToLowerInvariant() switch
    {
        ".html" => "text/html; charset=utf-8",
        ".js" or ".mjs" => "text/javascript",
        ".css"  => "text/css",
        ".json" or ".map" => "application/json",
        ".wasm" => "application/wasm",
        ".ico"  => "image/x-icon",
        ".png"  => "image/png",
        ".svg"  => "image/svg+xml",
        ".ttf"  => "font/ttf",
        ".woff" => "font/woff",
        ".woff2"=> "font/woff2",
        ".txt"  => "text/plain; charset=utf-8",
        _       => "application/octet-stream",   // .dat (ICU), .dll, .pdb, .blat
    };

    private static void WriteFileResponse(NetworkStream stream, string path, string rel,
        string? contentEncoding, Dictionary<string, string> requestHeaders, bool headOnly)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var modified = File.GetLastWriteTimeUtc(path);
        modified = new DateTime(modified.Ticks - modified.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Utc);
        // Strong validator per representation: size + mtime of the file actually sent, so the
        // gzip variant never shares an ETag with the plain file.
        var etag = $"\"{fs.Length:x}-{modified.Ticks:x}{(contentEncoding is null ? "" : "-" + contentEncoding)}\"";

        var validators =
            $"ETag: {etag}\r\n" +
            $"Last-Modified: {modified.ToString("R", System.Globalization.CultureInfo.InvariantCulture)}\r\n" +
            $"Cache-Control: {BoardCacheControl(rel)}\r\n" +
            "Vary: Accept-Encoding\r\n";

        if (NotModified(requestHeaders, etag, modified))
        {
            var nm = Encoding.ASCII.GetBytes("HTTP/1.1 304 Not Modified\r\n" + validators +
                                             "Connection: close\r\n\r\n");
            stream.Write(nm, 0, nm.Length);
            stream.Flush();
            return;
        }

        var head = "HTTP/1.1 200 OK\r\n" +
                   $"Content-Type: {BoardMime(rel)}\r\n" +
                   $"Content-Length: {fs.Length}\r\n" +
                   (contentEncoding is null ? "" : $"Content-Encoding: {contentEncoding}\r\n") +
                   validators +
                   "X-Content-Type-Options: nosniff\r\n" +
                   "Connection: close\r\n\r\n";
        var headBytes = Encoding.ASCII.GetBytes(head);
        stream.Write(headBytes, 0, headBytes.Length);
        if (!headOnly) fs.CopyTo(stream, 64 * 1024);
        stream.Flush();
    }

    // RFC 9110 13.1: If-None-Match (weak comparison) wins; If-Modified-Since only without it.
    private static bool NotModified(Dictionary<string, string> headers, string etag, DateTime modifiedUtc)
    {
        if (headers.TryGetValue("If-None-Match", out var inm))
        {
            foreach (var tag in inm.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var t = tag.StartsWith("W/", StringComparison.Ordinal) ? tag[2..] : tag;
                if (t == "*" || t == etag) return true;
            }
            return false;
        }
        if (headers.TryGetValue("If-Modified-Since", out var ims)
            && DateTime.TryParseExact(ims, "R", System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var since))
            return modifiedUtc <= since;
        return false;
    }

    private async Task AcceptBoardSocketAsync(TcpClient client, NetworkStream stream, Dictionary<string, string> headers,
        Func<bool>? stillAuthorized)
    {
        if (!headers.TryGetValue("Upgrade", out var up) || !up.Equals("websocket", StringComparison.OrdinalIgnoreCase)
            || !headers.TryGetValue("Sec-WebSocket-Key", out var key) || string.IsNullOrWhiteSpace(key))
        {
            WriteResponse(stream, "400 Bad Request", "text/plain", "websocket upgrade required");
            return;
        }

        // Cross-site WebSocket hijacking guard: a page served from anywhere else must not be able
        // to drive this board from a kitchen tablet's browser. A non-browser client sends no Origin.
        if (headers.TryGetValue("Origin", out var origin) && !OriginMatchesHost(origin, headers.GetValueOrDefault("Host")))
        {
            Log($"board socket refused: origin {origin} host {headers.GetValueOrDefault("Host")}");
            WriteResponse(stream, "403 Forbidden", "text/plain", "origin not allowed");
            return;
        }

        var accept = Convert.ToBase64String(SHA1.HashData(
            Encoding.ASCII.GetBytes(key.Trim() + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
        var head = "HTTP/1.1 101 Switching Protocols\r\n" +
                   "Upgrade: websocket\r\n" +
                   "Connection: Upgrade\r\n" +
                   $"Sec-WebSocket-Accept: {accept}\r\n\r\n";
        var bytes = Encoding.ASCII.GetBytes(head);
        stream.Write(bytes, 0, bytes.Length);
        stream.Flush();

        // A board socket lives for the whole shift: drop the 5s request timeouts.
        client.ReceiveTimeout = 0;
        client.SendTimeout = 0;
        client.NoDelay = true;

        using var socket = WebSocket.CreateFromStream(stream, new WebSocketCreationOptions
        {
            IsServer = true,
            KeepAliveInterval = TimeSpan.FromSeconds(15),
        });
        var peer = client.Client.RemoteEndPoint?.ToString() ?? "?";
        Log($"board socket opened ({peer})");
        await _relay!.RunClientAsync(socket, _cts?.Token ?? CancellationToken.None, stillAuthorized);
        Log($"board socket closed ({peer})");
    }

    internal static bool OriginMatchesHost(string origin, string? host)
    {
        if (string.IsNullOrWhiteSpace(host)) return false;
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var o)) return false;
        var originHost = o.IsDefaultPort ? o.Host : $"{o.Host}:{o.Port}";
        // Host may omit the default port (":80"); compare both spellings.
        return string.Equals(originHost, host, StringComparison.OrdinalIgnoreCase)
            || string.Equals($"{o.Host}:{o.Port}", host, StringComparison.OrdinalIgnoreCase);
    }

    private static void WriteBinaryResponse(NetworkStream stream, string status, string contentType,
        byte[] body, string extraHeaders = "")
    {
        var head = $"HTTP/1.1 {status}\r\n" +
                   $"Content-Type: {contentType}\r\n" +
                   $"Content-Length: {body.Length}\r\n" +
                   "Cache-Control: no-store\r\n" +
                   extraHeaders +
                   "Connection: close\r\n\r\n";
        var headBytes = Encoding.ASCII.GetBytes(head);
        stream.Write(headBytes, 0, headBytes.Length);
        if (body.Length > 0) stream.Write(body, 0, body.Length);
        stream.Flush();
    }

    // ── /logs — field diagnostics retrieval (crash + app + service logs, and a captures bundle) ──
    // The logs are the point of a free-for-testing beta: this lets an on-site tech pull them from a
    // browser on the LAN without SSH. Everything here is best-effort and can never crash the display.
    private static readonly string[] LogFiles = { "kds.log", "listener.log", "websettings.log" };

    private static string RenderLogsIndex()
    {
        string Row(string name, string label)
        {
            var fi = new FileInfo(Path.Combine(DiagnosticsLog.LogDir, name));
            string meta = fi.Exists
                ? $"{fi.Length / 1024} KB · {fi.LastWriteTime:yyyy-MM-dd HH:mm}"
                : "empty";
            return $"<li><a href=\"/logs/{name}\">{label}</a> <span class=hint>{meta}</span></li>";
        }

        int caps = 0;
        try
        {
            var d = Path.Combine(DiagnosticsLog.LogDir, "captures");
            if (Directory.Exists(d)) caps = Directory.GetFiles(d, "ticket_*.bin").Length;
        }
        catch { }

        return $$"""
<!doctype html><html><head><meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>LineBoard — Diagnostics</title>
<style>
 body{font-family:system-ui,Segoe UI,Arial;background:#15151f;color:#e6e6f0;margin:0;padding:18px}
 h1{font-size:20px;margin:0 0 16px}
 .card{background:#1e1e2e;border:1px solid #333;border-radius:10px;padding:16px;max-width:520px;margin:0 auto 16px}
 ul{list-style:none;padding:0;margin:0}
 li{padding:11px 0;border-bottom:1px solid #2a2a3a}
 a{color:#6ea8fe;text-decoration:none;font-size:16px}
 .hint{color:#778;font-size:12px;margin-left:8px}
 .back{display:inline-block;margin-top:14px;color:#889}
</style></head><body>
<div class="card">
 <h1>LineBoard — Diagnostics</h1>
 <ul>
  {{Row("kds.log", "App &amp; crash log")}}
  {{Row("listener.log", "Ticket listener log")}}
  {{Row("websettings.log", "Web settings log")}}
  <li><a href="/logs/captures.zip">Download ticket captures (.zip)</a>
      <span class=hint>{{caps}} tickets · contains real order data</span></li>
  <li><a href="/tickets">Ticket format: captured tickets, raw vs parsed, parse rules</a></li>
 </ul>
 <a class="back" href="/">&larr; Back to settings</a>
</div></body></html>
""";
    }

    private void WriteLogFile(NetworkStream stream, string name)
    {
        if (Array.IndexOf(LogFiles, name) < 0)   // whitelist — no path traversal
        {
            WriteResponse(stream, "404 Not Found", "text/plain", "not found");
            return;
        }

        var full = Path.Combine(DiagnosticsLog.LogDir, name);
        string text;
        try
        {
            if (!File.Exists(full)) { WriteResponse(stream, "200 OK", "text/plain", "(no entries yet)"); return; }
            using var fs = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var sr = new StreamReader(fs);
            text = sr.ReadToEnd();
        }
        catch (Exception ex) { text = $"(could not read {name}: {ex.Message})"; }

        WriteResponse(stream, "200 OK", "text/plain", text);
    }

    private void WriteCapturesZip(NetworkStream stream)
    {
        try
        {
            var dir = Path.Combine(DiagnosticsLog.LogDir, "captures");
            using var mem = new MemoryStream();
            using (var zip = new ZipArchive(mem, ZipArchiveMode.Create, true))
            {
                if (Directory.Exists(dir))
                    foreach (var f in Directory.GetFiles(dir, "ticket_*.bin"))
                        try { zip.CreateEntryFromFile(f, Path.GetFileName(f)); } catch { }
            }
            WriteBinaryResponse(stream, "200 OK", "application/zip", mem.ToArray(),
                "Content-Disposition: attachment; filename=\"lineboard-captures.zip\"\r\n");
        }
        catch (Exception ex)
        {
            Log($"captures.zip failed (ignored): {ex.Message}");
            WriteResponse(stream, "500 Internal Server Error", "text/plain", "capture bundle failed");
        }
    }

    // ── POST /bugreport: "Send bug report" from a phone/laptop on the LAN ──────────────────
    // Unauthenticated like the rest of this page, so it is throttled locally (one a minute):
    // the endpoint has its own per-IP limit, but a LAN script must not burn it for the site.
    private long _lastBugReportTicks;

    private async Task<string> HandleBugReportAsync(string body)
    {
        static string Page(string msg) => $$"""
<!doctype html><html><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
<title>LineBoard bug report</title></head><body style="font-family:system-ui,Segoe UI,Arial;background:#15151f;color:#e6e6f0;padding:18px">
<p>{{WebUtility.HtmlEncode(msg)}}</p><p><a href="/" style="color:#6ea8fe">&larr; Back to settings</a></p></body></html>
""";
        var service = BugReports.Current;
        if (service is null) return Page("Bug reports are not available on this KDS.");
        long now = DateTime.UtcNow.Ticks, last = Interlocked.Read(ref _lastBugReportTicks);
        if (now - last < TimeSpan.TicksPerMinute || Interlocked.CompareExchange(ref _lastBugReportTicks, now, last) != last)
            return Page("A report was just sent from here. Please wait a minute before sending another.");

        ParseForm(body).TryGetValue("note", out var note);
        if (note is { Length: > 2000 }) note = note[..2000];
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(40));
            var r = await service.SendManualAsync(note, "web", cts.Token);
            return Page(r.LastError is null && r.Remaining == 0
                ? "Sent to the developer - thank you."
                : $"Saved on the KDS but not sent yet ({r.LastError}). It will go automatically when the internet is back.");
        }
        catch (Exception ex)
        {
            Log($"bug report failed: {ex.Message}");
            return Page("Saved on the KDS but not sent yet. It will go automatically when the internet is back.");
        }
    }

    // ── Apply posted form to settings (validated; bad values keep the current value) ──
    private void ApplyForm(string body)
    {
        var f = ParseForm(body);
        var s = _settings.Current;

        // ColumnCount is no longer on this form (2026-10-05): every skin sizes its cards from TEXT
        // SIZE, so "Columns (cards visible)" did nothing. A post from an old cached page that still
        // carries columnCount is ignored; the stored value (and old settings.json files) stay valid.
        s.WarningMinutes   = ClampInt(f, "warningMinutes", s.WarningMinutes, 0, 600);
        s.OverdueMinutes   = ClampInt(f, "overdueMinutes", s.OverdueMinutes, 0, 600);
        s.ItemFontSize     = ClampInt(f, "itemFontSize", s.ItemFontSize, 10, 48);
        s.AutoBumpSeconds  = ClampInt(f, "autoBumpSeconds", s.AutoBumpSeconds, 0, 86400);
        // PrinterPort is DELIBERATELY not settable here. This endpoint is unauthenticated on the LAN,
        // and clamping only prevents crashes, not hostile-but-valid values: a POST of a different
        // in-range port silently rebinds the listener off the port the POS prints to, so the kitchen
        // stops receiving tickets (verified live during hardening testing). The listen port is a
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

    // Keep the log from growing without bound over a multi-week beta: trim to the most recent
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
