using System.Net;
using System.Net.Sockets;
using LineBoard.Core.Licensing;

namespace LineBoard.Core.Services;

/// <summary>
/// LICENSE on the LAN settings page (2026-10-18, the owner: "we need to fix licensing on android
/// anyways"). On Android the license file is app-private and the release APK is not debuggable,
/// so this page is how a license reaches a Fire TV / low-end tablet / phone. Windows gets it too.
///
///  GET  /         shows a LICENSE card: status, edition, customer, expiry, this device's ID.
///  GET  /license  the same card on its own.
///  POST /license  license=&lt;pasted license.key contents&gt; - verified, saved, applied at once.
///
/// Every route here sits behind the admin PIN gate (TryHandleAdminAuth runs first) and a POST from
/// another origin is refused. <see cref="ILicenseService.Install"/> refuses anything that is not
/// genuine, not for this device, (customer) not licensed right now, or shorter than the good customer
/// licence already installed - so an open page (admin PIN off) can renew a box but never shorten it.
/// </summary>
public partial class WebSettingsServer
{
    private readonly ILicenseService? _license;

    private void HandleLicense(NetworkStream stream, string method, Dictionary<string, string> headers, string body)
    {
        if (_license is null)
        {
            WriteResponse(stream, "404 Not Found", "text/plain", "not found");
            return;
        }
        if (method == "GET")
        {
            WriteResponse(stream, "200 OK", "text/html", LicensePage(null, null));
            return;
        }
        if (method != "POST")
        {
            WriteResponse(stream, "405 Method Not Allowed", "text/plain", "GET or POST");
            return;
        }
        if (headers.TryGetValue("Origin", out var origin) && !OriginMatchesHost(origin, headers.GetValueOrDefault("Host")))
        {
            Log($"license install refused: origin {origin}");
            WriteResponse(stream, "403 Forbidden", "text/plain", "origin not allowed");
            return;
        }

        var pasted = ParseForm(body).GetValueOrDefault("license") ?? "";
        LicenseInstallResult r;
        try { r = _license.Install(pasted); }
        catch (Exception ex) { r = new(false, "Install failed: " + ex.Message, _license.Status); }
        Log($"license install from the LAN page: {(r.Ok ? "saved" : "refused")} - {r.Message}");
        WriteResponse(stream, r.Ok ? "200 OK" : "400 Bad Request", "text/html", LicensePage(r.Message, r.Ok));
    }

    private string LicensePage(string? message, bool? ok)
    {
        var note = message is null ? "" :
            $"<div style=\"background:{(ok == true ? "#16432a" : "#5a1d1d")};color:#fff;border-radius:8px;padding:10px;margin:0 auto 16px;max-width:520px\">{WebUtility.HtmlEncode(message)}</div>";
        return $$"""
<!doctype html><html><head><meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>LineBoard License</title>
<style>
 body{font-family:system-ui,Segoe UI,Arial;background:#15151f;color:#e6e6f0;margin:0;padding:18px}
 h1{font-size:20px;margin:0 0 16px}
 .card{background:#1e1e2e;border:1px solid #333;border-radius:10px;padding:16px;max-width:520px;margin:0 auto 16px}
 label{display:block;margin:10px 0 4px;color:#aab;font-size:13px}
 button{width:100%;padding:13px;margin-top:16px;border:0;border-radius:8px;background:#1b7a3e;color:#fff;font-size:17px;font-weight:bold}
 .hint{color:#778;font-size:12px;margin-top:4px}
</style></head><body>
{{note}}
{{LicenseCard()}}
<div style="text-align:center"><a href="/" style="color:#6ea8fe;text-decoration:none">&larr; Back to settings</a></div>
</body></html>
""";
    }

    /// <summary>The LICENSE card (status + paste box). Empty when no license service is wired.</summary>
    private string LicenseCard()
    {
        if (_license is null) return "";
        LicenseStatus s;
        try { s = _license.Status; }
        catch { return ""; }
        static string E(string? v) => WebUtility.HtmlEncode(v ?? "-");
        var stateColour = s.State == LicenseState.Licensed ? "#4ade80" : s.Blocked ? "#f87171" : "#fbbf24";
        return $$"""
<form method="post" action="/license" class="card" style="margin-top:16px" autocomplete="off">
 <h1>License</h1>
 <table style="width:100%;border-collapse:collapse;font-size:15px">
  <tr><td style="color:#aab;padding:4px 0;width:38%">Status</td><td style="color:{{stateColour}};font-weight:bold">{{E(s.StateText)}}</td></tr>
  <tr><td style="color:#aab;padding:4px 0">Edition</td><td>{{E(s.Edition)}}</td></tr>
  <tr><td style="color:#aab;padding:4px 0">Customer</td><td>{{E(s.Customer)}}</td></tr>
  <tr><td style="color:#aab;padding:4px 0">Expires</td><td>{{E(s.ExpiresText)}}</td></tr>
  <tr><td style="color:#aab;padding:4px 0">This device's ID</td><td style="font-family:Consolas,monospace;font-size:17px;letter-spacing:.05em"><b>{{E(s.MachineId)}}</b> <span class="hint">({{E(s.MachineIdSource)}})</span></td></tr>
  {{(s.Watermark.Length > 0 ? $"<tr><td style=\"color:#aab;padding:4px 0\">Banner</td><td>{E(s.Watermark)}</td></tr>" : "")}}
  {{(s.DevNote is null ? "" : $"<tr><td style=\"color:#aab;padding:4px 0\">Dev check-in</td><td>{E(s.DevNote)}</td></tr>")}}
 </table>
 <label>Paste a license (the whole contents of license.key)</label>
 <textarea name="license" rows="5" spellcheck="false" style="width:100%;box-sizing:border-box;padding:9px;border-radius:6px;border:1px solid #444;background:#12121c;color:#fff;font-family:Consolas,monospace;font-size:13px"></textarea>
 <button type="submit" style="background:#2f4f8f">Install license</button>
 <div class="hint">Checked before it is saved: a license that is not genuine, is for another device, or has expired is refused and nothing changes. A good one applies at once, no restart. Machine-bound licenses are issued against the ID above.</div>
</form>
""";
    }
}
