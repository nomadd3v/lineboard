using System.Net;
using System.Net.Sockets;
using LineBoard.Core.Security;

namespace LineBoard.Core.Services;

/// <summary>
/// PIN gates for the two LAN surfaces (2026-10-05). Kept in its own file so the page and route
/// code in WebSettingsServer.cs stays mergeable.
///
///  BOARD PIN  guards /board: the app shell (index.html) shows a keypad instead until the PIN is
///             entered, and the WebSocket - the only path that carries orders or settings, or
///             accepts a bump - refuses a browser without a valid session cookie. Static WASM
///             files stay public (they hold no kitchen data). ON by default; required-but-unset
///             fails closed.
///  ADMIN PIN  guards the settings page, /save and /logs when "Require PIN for admin panel" is
///             on (OFF by default). /health stays public: support's liveness probe, no settings.
///
/// Both: salted hash compared in constant time, a signed HttpOnly SameSite=Strict session cookie,
/// and a per-IP lockout (5 wrong, then 30 s doubling). Attempts are logged with the IP and the
/// outcome, never the digits typed.
/// </summary>
public partial class WebSettingsServer
{
    public const string BoardCookie = "lineboard_board";
    public const string AdminCookie = "lineboard_admin";

    /// <summary>An admin sign-in lasts a shift at most; the board stays signed in until revoked.</summary>
    public static readonly TimeSpan AdminSessionLifetime = TimeSpan.FromHours(12);

    /// <summary>The clock for sessions and lockouts (tests move it).</summary>
    public Func<DateTime> UtcNow { get; set; } = () => DateTime.UtcNow;

    private PinRateLimiter? _boardLimiter, _adminLimiter;

    // One PIN verification at a time, server-wide. Every connection runs on its own task, so
    // without this a burst of parallel wrong guesses would all pass the lockout check before the
    // first failure was recorded (and a flood of PBKDF2 would pin the kiosk's CPU).
    private readonly SemaphoreSlim _pinGate = new(1, 1);
    private PinRateLimiter BoardLimiter => _boardLimiter ??= new PinRateLimiter(() => UtcNow());
    private PinRateLimiter AdminLimiter => _adminLimiter ??= new PinRateLimiter(() => UtcNow());

    private byte[]? _sessionSecret;

    /// <summary>The per-KDS session MAC key (web-session.key beside settings.json). Tests set it.</summary>
    public byte[] SessionSecret
    {
        get => _sessionSecret ??= WebSessionTokens.LoadOrCreateSecret(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LineBoard", "web-session.key"));
        set => _sessionSecret = value;
    }

    // ── Board ────────────────────────────────────────────────────────────────

    private bool BoardTokenValid(string? token)
    {
        var s = _settings.Current;
        if (!s.BoardPinRequired) return true;
        if (!PinHasher.IsSet(s.BoardPinHash)) return false;   // required but unset: fail closed
        return WebSessionTokens.Validate(token, SessionSecret, "board",
            s.BoardSessionEpoch.ToString(System.Globalization.CultureInfo.InvariantCulture), s.BoardPinHash, UtcNow());
    }

    /// <summary>
    /// Board routes that need the PIN. Returns true when it wrote the response. /board/ws returns
    /// false when the browser may connect; <paramref name="wsAuthorized"/> is then the live check
    /// the relay re-runs so a PIN change closes the socket.
    /// </summary>
    private bool TryHandleBoardAuth(TcpClient client, NetworkStream stream, string method, string route,
        Dictionary<string, string> headers, string body, out Func<bool>? wsAuthorized)
    {
        wsAuthorized = null;
        var token = Cookie(headers, BoardCookie);

        if (route == "/board/pin")
        {
            if (method != "POST") { WriteResponse(stream, "405 Method Not Allowed", "text/plain", "POST only"); return true; }
            HandlePinPost(client, stream, headers, body, BoardLimiter, "board", _settings.Current.BoardPinHash,
                onOk: () => WriteResponse(stream, "303 See Other", "text/html", "",
                    extraHeaders: "Location: /board/\r\n" + SetCookie(BoardCookie, IssueBoardToken(), "/board", persistent: true)),
                page: (msg, locked) => RenderBoardPinPage(msg, locked));
            return true;
        }

        if (route == "/board/session")   // the board app asks this when its socket keeps failing
        {
            if (BoardTokenValid(token)) WriteResponse(stream, "204 No Content", "text/plain", "");
            else WriteResponse(stream, "401 Unauthorized", "text/plain", "sign in");
            return true;
        }

        if (route == "/board/ws")
        {
            if (!BoardTokenValid(token))
            {
                Log($"board socket refused: no valid board session ({Peer(client)})");
                WriteResponse(stream, "401 Unauthorized", "text/plain", "board PIN required");
                return true;
            }
            wsAuthorized = () => BoardTokenValid(token);
            return false;
        }

        var plain = route;
        try { plain = Uri.UnescapeDataString(route); } catch { /* malformed: compare as-is */ }
        if ((plain is "/board/" or "/board/index.html") && !BoardTokenValid(token))
        {
            WriteResponse(stream, "200 OK", "text/html", RenderBoardPinPage(null, null));
            return true;
        }
        return false;
    }

    private string IssueBoardToken()
    {
        var s = _settings.Current;
        return WebSessionTokens.Issue(SessionSecret, "board",
            s.BoardSessionEpoch.ToString(System.Globalization.CultureInfo.InvariantCulture), s.BoardPinHash, UtcNow());
    }

    // ── Admin (the LAN settings page) ─────────────────────────────────────────

    private bool AdminTokenValid(string? token)
    {
        var s = _settings.Current;
        if (!s.AdminPinRequired) return true;
        if (!PinHasher.IsSet(s.AdminPinHash)) return false;
        return WebSessionTokens.Validate(token, SessionSecret, "admin", "0", s.AdminPinHash, UtcNow(), AdminSessionLifetime);
    }

    /// <summary>
    /// Gate for every non-board route. Returns true when it wrote the response (sign-in page,
    /// refusal, or the sign-in POST itself); false lets the request through.
    /// </summary>
    private bool TryHandleAdminAuth(TcpClient client, NetworkStream stream, string method, string route,
        Dictionary<string, string> headers, string body)
    {
        if (method == "GET" && route == "/health") return false;   // public liveness probe
        if (!_settings.Current.AdminPinRequired) return false;

        if (route == "/admin-pin" && method == "POST")
        {
            HandlePinPost(client, stream, headers, body, AdminLimiter, "admin", _settings.Current.AdminPinHash,
                onOk: () => WriteResponse(stream, "303 See Other", "text/html", "",
                    extraHeaders: "Location: /\r\n" + SetCookie(AdminCookie,
                        WebSessionTokens.Issue(SessionSecret, "admin", "0", _settings.Current.AdminPinHash, UtcNow()),
                        "/", persistent: false)),
                page: (msg, locked) => RenderAdminPinPage(msg, locked));
            return true;
        }

        if (AdminTokenValid(Cookie(headers, AdminCookie))) return false;

        if (method == "GET")
            WriteResponse(stream, "401 Unauthorized", "text/html", RenderAdminPinPage(null, null));
        else
        {
            Log($"admin {method} {route} refused: no admin session ({Peer(client)})");
            WriteResponse(stream, "401 Unauthorized", "text/plain", "admin PIN required");
        }
        return true;
    }

    // ── Shared PIN POST: origin check, lockout, constant-time verify, logging ──

    private void HandlePinPost(TcpClient client, NetworkStream stream, Dictionary<string, string> headers, string body,
        PinRateLimiter limiter, string what, string storedHash, Action onOk, Func<string?, TimeSpan?, string> page)
    {
        var ip = ClientIp(client);
        if (headers.TryGetValue("Origin", out var origin) && !OriginMatchesHost(origin, headers.GetValueOrDefault("Host")))
        {
            Log($"{what} PIN refused: origin {origin} ({ip})");
            WriteResponse(stream, "403 Forbidden", "text/plain", "origin not allowed");
            return;
        }
        if (RefuseLockedOut(stream, limiter, ip, what, page)) return;   // cheap, outside the gate
        if (!PinHasher.IsSet(storedHash))
        {
            WriteResponse(stream, "503 Service Unavailable", "text/html", page(null, null));
            return;
        }

        if (!_pinGate.Wait(TimeSpan.FromSeconds(10)))
        {
            WriteResponse(stream, "503 Service Unavailable", "text/plain", "busy, try again");
            return;
        }
        bool ok;
        TimeSpan lockout = TimeSpan.Zero;
        try
        {
            // Re-checked inside the gate: a failure recorded by the request ahead of this one counts.
            if (RefuseLockedOut(stream, limiter, ip, what, page)) return;
            var pin = ParseForm(body).GetValueOrDefault("pin")?.Trim();
            ok = PinHasher.IsValidPin(pin) && PinHasher.Verify(pin, storedHash);
            if (ok) limiter.RecordSuccess(ip);
            else lockout = limiter.RecordFailure(ip);
        }
        finally { _pinGate.Release(); }

        if (ok)
        {
            Log($"{what} PIN ok ({ip})");
            onOk();
            return;
        }

        if (lockout > TimeSpan.Zero)
        {
            Log($"{what} PIN wrong ({ip}); locked out for {lockout.TotalSeconds:0}s");
            WriteResponse(stream, "429 Too Many Requests", "text/html", page(null, lockout),
                extraHeaders: $"Retry-After: {Math.Ceiling(lockout.TotalSeconds)}\r\n");
        }
        else
        {
            Log($"{what} PIN wrong ({ip})");
            WriteResponse(stream, "401 Unauthorized", "text/html", page("Wrong PIN. Try again.", null));
        }
    }

    private bool RefuseLockedOut(NetworkStream stream, PinRateLimiter limiter, string ip, string what,
        Func<string?, TimeSpan?, string> page)
    {
        if (!limiter.IsLockedOut(ip, out var wait)) return false;
        Log($"{what} PIN attempt during lockout ({ip}, {wait.TotalSeconds:0}s left)");
        WriteResponse(stream, "429 Too Many Requests", "text/html", page(null, wait),
            extraHeaders: $"Retry-After: {Math.Ceiling(wait.TotalSeconds)}\r\n");
        return true;
    }

    internal static string? Cookie(Dictionary<string, string> headers, string name)
    {
        if (!headers.TryGetValue("Cookie", out var raw)) return null;
        foreach (var part in raw.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int eq = part.IndexOf('=');
            if (eq > 0 && part[..eq] == name) return part[(eq + 1)..];
        }
        return null;
    }

    private static string SetCookie(string name, string value, string path, bool persistent)
        => $"Set-Cookie: {name}={value}; Path={path}; HttpOnly; SameSite=Strict" +
           (persistent ? "; Max-Age=31536000" : "") + "\r\n";

    private static string ClientIp(TcpClient client)
    {
        try { return (client.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? "?"; }
        catch { return "?"; }
    }

    private static string Peer(TcpClient client)
    {
        try { return client.Client.RemoteEndPoint?.ToString() ?? "?"; } catch { return "?"; }
    }

    // ── Pages ────────────────────────────────────────────────────────────────

    private string RenderBoardPinPage(string? message, TimeSpan? lockedFor)
    {
        if (_settings.Current.BoardPinRequired && !PinHasher.IsSet(_settings.Current.BoardPinHash))
            return PinPageHtml("LineBoard - Browser Board", "BROWSER BOARD",
                "No board PIN has been set yet. Set one at the kitchen display: SETTINGS &rsaquo; WORKFLOW &rsaquo; BOARD PIN.",
                action: null, message: null, lockedFor: null, home: "/board/");
        return PinPageHtml("LineBoard - Browser Board", "BROWSER BOARD", "Enter the board PIN", "/board/pin", message, lockedFor, home: "/board/");
    }

    private string RenderAdminPinPage(string? message, TimeSpan? lockedFor)
    {
        if (!PinHasher.IsSet(_settings.Current.AdminPinHash))
            return PinPageHtml("LineBoard Settings", "SETTINGS",
                "The admin PIN is required but not set. Set it at the kitchen display: SETTINGS &rsaquo; WORKFLOW &rsaquo; ADMIN PIN.",
                action: null, message: null, lockedFor: null, home: "/");
        return PinPageHtml("LineBoard Settings", "SETTINGS", "Enter the admin PIN", "/admin-pin", message, lockedFor, home: "/");
    }

    /// <summary>
    /// A big touch keypad. The digits live in a masked input; the keys just type into it.
    /// inputmode="none" keeps a tablet's own keyboard from covering the keypad. When locked out
    /// the page returns to <paramref name="home"/> with a GET once the wait is over - a reload
    /// would re-POST the wrong PIN and grow the lockout.
    /// </summary>
    internal static string PinPageHtml(string title, string heading, string prompt, string? action,
        string? message, TimeSpan? lockedFor, string home)
    {
        var note = lockedFor is { } w
            ? $"<div class=\"msg\">Too many wrong PINs. Try again in {Math.Ceiling(w.TotalSeconds):0} seconds.</div>"
            : message is null ? "" : $"<div class=\"msg\">{WebUtility.HtmlEncode(message)}</div>";
        var form = action is null ? "" : $$"""
<form method="post" action="{{action}}" id="f" autocomplete="off">
 <input id="pin" name="pin" type="password" inputmode="none" pattern="[0-9]*" minlength="4" maxlength="6"
        autocomplete="off" aria-label="PIN" {{(lockedFor is null ? "" : "disabled")}}>
 <div class="pad">
  <button type="button">1</button><button type="button">2</button><button type="button">3</button>
  <button type="button">4</button><button type="button">5</button><button type="button">6</button>
  <button type="button">7</button><button type="button">8</button><button type="button">9</button>
  <button type="button" class="k" data-k="clear">CLEAR</button><button type="button">0</button><button type="button" class="k" data-k="back">&#9003;</button>
 </div>
 <button type="submit" class="go" {{(lockedFor is null ? "" : "disabled")}}>OPEN</button>
</form>
<script>
 const pin=document.getElementById('pin');
 document.querySelectorAll('.pad button').forEach(b=>b.addEventListener('click',()=>{
  if(pin.disabled)return;
  const k=b.dataset.k;
  if(k==='clear')pin.value='';else if(k==='back')pin.value=pin.value.slice(0,-1);
  else if(pin.value.length<6)pin.value+=b.textContent;
 }));
 {{(lockedFor is { } lw ? $"setTimeout(()=>location.replace('{home}'),{(int)Math.Ceiling(lw.TotalMilliseconds) + 500});" : "")}}
</script>
""";
        return $$"""
<!doctype html><html><head><meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>{{title}}</title>
<style>
 html,body{height:100%}
 body{font-family:system-ui,Segoe UI,Arial;background:#15151f;color:#e6e6f0;margin:0;display:flex;align-items:center;justify-content:center}
 .card{background:#1e1e2e;border:1px solid #333;border-radius:14px;padding:22px;width:min(360px,92vw);text-align:center}
 h1{font-size:15px;letter-spacing:.12em;color:#889;margin:0 0 6px}
 p{font-size:19px;margin:0 0 14px}
 #pin{width:100%;box-sizing:border-box;font-size:34px;letter-spacing:.5em;text-align:center;padding:10px;border-radius:8px;border:1px solid #444;background:#12121c;color:#fff}
 .pad{display:grid;grid-template-columns:repeat(3,1fr);gap:10px;margin:14px 0}
 .pad button{font-size:30px;padding:18px 0;border:0;border-radius:10px;background:#2b2b40;color:#fff;touch-action:manipulation}
 .pad button:active{background:#3d3d5c}
 .pad .k{font-size:16px;font-weight:bold;color:#aab}
 .go{width:100%;padding:16px;border:0;border-radius:10px;background:#1b7a3e;color:#fff;font-size:20px;font-weight:bold}
 .go:disabled,#pin:disabled{opacity:.4}
 .msg{background:#5a1d1d;color:#ffd7d7;border-radius:8px;padding:10px;margin-bottom:12px}
</style></head><body>
<div class="card">
 <h1>LineBoard &middot; {{heading}}</h1>
 <p>{{prompt}}</p>
 {{note}}
 {{form}}
</div></body></html>
""";
    }
}
