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

// The browser board routes: static assets with caching/compression, and the board WebSocket upgrade.
public partial class WebSettingsServer
{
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
        try { rel = Uri.UnescapeDataString(rel); } catch { } // malformed escape: keep the raw path, it simply will not match a file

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
        // to drive this board from a visitor's browser. A non-browser client sends no Origin.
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
}
