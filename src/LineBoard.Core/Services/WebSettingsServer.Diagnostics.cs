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

// Field diagnostics (/logs, captures bundle) and the LAN bug-report POST.
public partial class WebSettingsServer
{
    // ── /logs — field diagnostics retrieval (crash + app + service logs, and a captures bundle) ──
    // This lets an on-site tech pull the logs from a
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
        catch { } // the capture count is informational; leave it at 0 if the folder cannot be read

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
                        try { zip.CreateEntryFromFile(f, Path.GetFileName(f)); } catch { } // skip a capture that is locked or just rotated away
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
}
