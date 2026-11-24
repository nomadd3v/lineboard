using System.Net;
using System.Net.Sockets;
using System.Text;
using LineBoard.Core.Settings;

namespace LineBoard.Core.Services;

/// <summary>
/// The Ticket Format page on the LAN admin panel (2026-10-05, the owner: "i want the ticket tool built
/// into the kds and accessible from admin panel"). Same job as the in-app tool in Settings >
/// PRINTER: pick a captured ticket, see the raw decoded lines beside what the board makes of
/// them, tune the parse rules, PREVIEW, then save. Saving goes through IRulesService.Save, so the
/// listener uses the new rules from the next ticket with no restart.
///
///   GET  /tickets[?f=ticket_....bin]   the page (newest capture when f is absent)
///   POST /tickets/preview              re-render with the posted rules; writes nothing
///   POST /tickets/save                 save the posted rules (only offered after a preview)
///   POST /tickets/reset                delete rules.json: back to the built-in parsing
///
/// Every route sits behind TryHandleAdminAuth (admin PIN, when on). Captured tickets are
/// untrusted printer data: every piece of ticket text is HTML-encoded, and a capture is only
/// ever opened by a name taken from the folder's own listing (TicketCaptures).
/// </summary>
public partial class WebSettingsServer
{
    private readonly IRulesService? _rules;

    /// <summary>Where captured tickets are read from. Tests point it at a scratch folder.</summary>
    public string CaptureDir { get; set; } = PrinterListenerService.CaptureDir;

    /// <summary>How many recent captures the page lists.</summary>
    public const int TicketPageListMax = 50;

    private static Dictionary<string, string> QueryOf(string path)
    {
        var q = path.Split('?', 2);
        return q.Length == 2 ? ParseForm(q[1]) : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    }

    private void HandleTicketFormat(NetworkStream stream, string method, string route,
        Dictionary<string, string> query, Dictionary<string, string> headers, string body)
    {
        if (_rules is null)
        {
            WriteResponse(stream, "404 Not Found", "text/plain", "ticket format tool not available on this KDS");
            return;
        }

        if (method == "GET" && route == "/tickets")
        {
            var note = query.ContainsKey("saved") ? "Saved. The next ticket printed to this KDS uses these rules - no restart."
                     : query.ContainsKey("reset") ? "Removed this station's rules. Built-in parsing applies from the next ticket."
                     : null;
            WriteResponse(stream, "200 OK", "text/html",
                RenderTicketFormatPage(query.GetValueOrDefault("f"), preview: null, errors: [], note: note));
            return;
        }

        if (method != "POST" || route is not ("/tickets/preview" or "/tickets/save" or "/tickets/reset"))
        {
            WriteResponse(stream, "404 Not Found", "text/plain", "not found");
            return;
        }

        // A page on another site must not be able to change how this kitchen reads tickets.
        if (headers.TryGetValue("Origin", out var origin) && !OriginMatchesHost(origin, headers.GetValueOrDefault("Host")))
        {
            Log($"ticket format {route} refused: origin {origin}");
            WriteResponse(stream, "403 Forbidden", "text/plain", "origin not allowed");
            return;
        }

        var form = ParseForm(body);
        var file = form.GetValueOrDefault("f");
        var back = "/tickets" + (TicketCaptures.IsCaptureName(file) ? "?f=" + Uri.EscapeDataString(file!) : "");

        if (route == "/tickets/reset")
        {
            try { _rules.ResetToBuiltIn(); }
            catch (Exception ex)
            {
                Log($"ticket rules reset failed: {ex.Message}");
                WriteResponse(stream, "500 Internal Server Error", "text/html",
                    RenderTicketFormatPage(file, null, ["Could not remove rules.json: " + ex.Message], null));
                return;
            }
            Log("ticket rules reset to built-in");
            WriteResponse(stream, "303 See Other", "text/html", "",
                extraHeaders: $"Location: {back}{(back.Contains('?') ? "&" : "?")}reset=1\r\n");
            return;
        }

        var errors = new List<string>();
        var posted = TicketRules.FromForm(_rules.Current, form, errors);

        if (route == "/tickets/save" && errors.Count == 0)
        {
            try { _rules.Save(posted); }
            catch (Exception ex)
            {
                Log($"ticket rules save failed: {ex.Message}");
                WriteResponse(stream, "500 Internal Server Error", "text/html",
                    RenderTicketFormatPage(file, posted, ["Could not save rules.json: " + ex.Message], null));
                return;
            }
            Log($"ticket rules saved from the web page: indent={posted.ModifierIndent} strips={posted.CustomStripPatterns.Count}");
            WriteResponse(stream, "303 See Other", "text/html", "",
                extraHeaders: $"Location: {back}{(back.Contains('?') ? "&" : "?")}saved=1\r\n");
            return;
        }

        // Preview (or a save with errors, which is shown back as a preview and saves nothing).
        WriteResponse(stream, "200 OK", "text/html", RenderTicketFormatPage(file, posted, errors, null));
    }

    private static string H(string? s) => WebUtility.HtmlEncode(s ?? "");

    /// <summary>
    /// The page. <paramref name="preview"/> = rules being tried and not saved yet (null = show
    /// the rules in use). Public so tests and the render harness can render it without a socket.
    /// </summary>
    public string RenderTicketFormatPage(string? selected, RuleSet? preview, IReadOnlyList<string> errors, string? note)
    {
        var live = _rules?.Current;
        var shown = preview ?? TicketRules.Clone(live);
        var captures = TicketCaptures.List(CaptureDir, TicketPageListMax);
        var pick = captures.FirstOrDefault(c => c.Name == selected) ?? captures.FirstOrDefault();
        var data = pick is null ? null : TicketCaptures.Read(CaptureDir, pick.Name);
        var tct = _settings.Current.TicketCompleteText;

        var sb = new StringBuilder();
        sb.Append("""
<!doctype html><html><head><meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>LineBoard - Ticket Format</title>
<style>
 body{font-family:system-ui,Segoe UI,Arial;background:#15151f;color:#e6e6f0;margin:0;padding:18px}
 h1{font-size:20px;margin:0 0 6px} h2{font-size:13px;letter-spacing:.1em;color:#99a;margin:0 0 10px}
 a{color:#6ea8fe;text-decoration:none}
 .card{background:#1e1e2e;border:1px solid #333;border-radius:10px;padding:16px;margin:0 auto 16px;max-width:1240px;box-sizing:border-box}
 .hint{color:#889;font-size:13px}
 .note{background:#173d26;color:#c9f5d5;border-radius:8px;padding:10px 12px;margin-bottom:10px}
 .err{background:#5a1d1d;color:#ffd7d7;border-radius:8px;padding:10px 12px;margin-bottom:10px}
 .prev{background:#3b3214;color:#ffe9a8;border-radius:8px;padding:10px 12px;margin-bottom:10px}
 .caps{display:flex;flex-wrap:wrap;gap:8px}
 .caps a{display:inline-block;padding:9px 12px;border:1px solid #3a3a52;border-radius:8px;font-size:14px}
 .caps a.on{background:#2459d7;border-color:#5b8cf0;color:#fff}
 .cols{display:flex;gap:16px;flex-wrap:wrap} .cols>div{flex:1 1 420px;min-width:0}
 .well{background:#0b0b12;border:1px solid #333;border-radius:8px;padding:8px;overflow:auto;max-height:560px}
 table{border-collapse:collapse;width:100%;font-family:Consolas,Menlo,monospace;font-size:13px}
 td{padding:2px 6px;vertical-align:top;white-space:pre}
 td.n{color:#667;text-align:right} td.k{font-family:system-ui,Segoe UI,Arial;font-size:11px;font-weight:bold;letter-spacing:.05em}
 td.s button{font-size:11px;padding:2px 6px;border:1px solid #444;border-radius:5px;background:#24243a;color:#ccd;cursor:pointer}
 pre{margin:0;font-family:Consolas,Menlo,monospace;font-size:14px;white-space:pre-wrap;word-break:break-word}
 .k-Order{color:#7cc4ff}.k-Item{color:#fffdf5}.k-ItemCont{color:#c9cdd2}.k-Modifier{color:#f2a65a}
 .k-Destination{color:#8ed081}.k-Seat{color:#54d6f0}.k-Remake{color:#ff8a8a}.k-Footer{color:#8a939c}
 .k-Stripped{color:#c58af9;text-decoration:line-through}.k-Skipped,.k-Empty{color:#56606a}
 label{display:block;margin:10px 0 4px;color:#aab;font-size:13px}
 input[type=number]{width:120px;padding:9px;border-radius:6px;border:1px solid #444;background:#12121c;color:#fff;font-size:16px}
 textarea{width:100%;box-sizing:border-box;min-height:110px;padding:9px;border-radius:6px;border:1px solid #444;background:#12121c;color:#fff;font:14px Consolas,Menlo,monospace}
 .sw{display:flex;align-items:center;gap:8px;margin:10px 0}.sw input{width:20px;height:20px}
 .btns{display:flex;gap:10px;flex-wrap:wrap;margin-top:14px}
 button.b{padding:12px 18px;border:0;border-radius:8px;color:#fff;font-size:16px;font-weight:bold;cursor:pointer}
 .b.pv{background:#2f4f8f}.b.sv{background:#1b7a3e}.b.rs{background:transparent;border:1px solid #844;color:#f99;font-size:14px}
</style></head><body>
""");

        sb.Append("<div class=\"card\"><h1>LineBoard &mdash; Ticket Format</h1>")
          .Append("<div class=\"hint\">Pick a ticket this KDS has received, compare the raw printout with what the board makes of it, ")
          .Append("then tune the rules, preview, and save. Saved rules apply from the next ticket; no restart.</div>")
          .Append("<div class=\"hint\" style=\"margin-top:6px\">Rules in use: ")
          .Append(live is null ? "built-in defaults (no rules.json)" : "this station's rules.json")
          .Append(" &middot; <a href=\"/\">&larr; Settings</a> &middot; <a href=\"/logs\">Diagnostics</a></div></div>");

        sb.Append("<div class=\"card\">");
        if (note is not null) sb.Append("<div class=\"note\">").Append(H(note)).Append("</div>");
        foreach (var e in errors) sb.Append("<div class=\"err\">").Append(H(e)).Append("</div>");
        if (preview is not null)
            sb.Append("<div class=\"prev\">PREVIEW: these rules are not saved yet. The board is still using the rules in use.")
              .Append(errors.Count == 0 ? " Save them below if the parsed ticket reads right." : " Fix the problem above, then preview again.")
              .Append("</div>");

        sb.Append("<h2>RECENT CAPTURED TICKETS</h2>");
        if (captures.Count == 0)
            sb.Append("<div class=\"hint\">No tickets captured yet. Every ticket the POS prints to this KDS is kept here (the newest 200).</div>");
        else
        {
            sb.Append("<div class=\"caps\">");
            foreach (var c in captures)
                sb.Append("<a href=\"/tickets?f=").Append(H(Uri.EscapeDataString(c.Name))).Append('"')
                  .Append(c == pick ? " class=\"on\"" : "").Append(" title=\"").Append(H(c.Name)).Append("\">")
                  .Append(H(c.WhenDisplay)).Append("</a>");
            sb.Append("</div>");
        }
        sb.Append("</div>");

        if (pick is not null)
        {
            sb.Append("<div class=\"card\"><div class=\"cols\">");
            if (data is null)
                sb.Append("<div><div class=\"err\">Could not read ").Append(H(pick.Name)).Append(".</div></div>");
            else
            {
                var trace = EscPosParser.Trace(data, tct, shown);
                sb.Append("<div><h2>RAW TICKET &mdash; ").Append(H(pick.Name)).Append("</h2><div class=\"well\"><table>");
                foreach (var l in trace.DisplayLines)
                {
                    var cls = "k-" + l.Kind;
                    sb.Append("<tr><td class=\"n\">").Append(l.Index).Append("</td><td class=\"k ").Append(cls).Append("\">")
                      .Append(l.Kind == TicketLineKind.Empty ? "" : l.Kind.ToString().ToUpperInvariant())
                      .Append("</td><td class=\"").Append(cls).Append("\">").Append(H(l.Raw)).Append("</td><td class=\"s\">");
                    var t = l.Raw.Trim();
                    if (t.Length > 0 && t.Length <= TicketRules.MaxStripPatternLength && l.Kind != TicketLineKind.Stripped)
                        sb.Append("<button type=\"button\" data-t=\"").Append(H(t)).Append("\" title=\"Add to strip lines\">strip</button>");
                    sb.Append("</td></tr>");
                }
                sb.Append("</table></div></div>");

                sb.Append("<div><h2>").Append(preview is null ? "PARSED &mdash; WHAT THE BOARD SHOWS" : "PARSED WITH THE PREVIEW RULES")
                  .Append("</h2><div class=\"well\"><pre>").Append(H(TicketPreview.Render(trace.Order))).Append("</pre></div>");
                if (preview is not null)
                    sb.Append("<h2 style=\"margin-top:14px\">PARSED WITH THE RULES IN USE NOW</h2><div class=\"well\"><pre>")
                      .Append(H(TicketPreview.Render(EscPosParser.Parse(data, tct, live)))).Append("</pre></div>");
                sb.Append("</div>");
            }
            sb.Append("</div></div>");
        }

        // Rules form. SAVE only appears on a clean preview: the page always shows the result first.
        string Chk(bool b) => b ? " checked" : "";
        sb.Append("<form method=\"post\" action=\"/tickets/preview\" class=\"card\" id=\"rules\"><h2>PARSE RULES</h2>")
          .Append("<input type=\"hidden\" name=\"f\" value=\"").Append(H(pick?.Name)).Append("\">")
          .Append("<label>Modifier indent (spaces before a line that make it a modifier, ")
          .Append(TicketRules.MinModifierIndent).Append('-').Append(TicketRules.MaxModifierIndent).Append(")</label>")
          .Append("<input type=\"number\" name=\"modifierIndent\" min=\"").Append(TicketRules.MinModifierIndent)
          .Append("\" max=\"").Append(TicketRules.MaxModifierIndent).Append("\" value=\"").Append(shown.ModifierIndent).Append("\">")
          .Append("<div class=\"sw\"><input type=\"checkbox\" name=\"stripPrices\" id=\"sp\"").Append(Chk(shown.StripPrices)).Append("><label for=\"sp\" style=\"margin:0\">Strip prices (the trailing &middot; $X.XX)</label></div>")
          .Append("<div class=\"sw\"><input type=\"checkbox\" name=\"keepSectionHeaders\" id=\"kh\"").Append(Chk(shown.KeepSectionHeaders)).Append("><label for=\"kh\" style=\"margin:0\">Keep section headers (--- Whole ---)</label></div>")
          .Append("<div class=\"sw\"><input type=\"checkbox\" name=\"skipEqualsLines\" id=\"se\"").Append(Chk(shown.SkipEqualsLines)).Append("><label for=\"se\" style=\"margin:0\">Skip '=' lines (FIRE banners)</label></div>")
          .Append("<div class=\"sw\"><input type=\"checkbox\" name=\"skipSeparatorDashes\" id=\"sd\"").Append(Chk(shown.SkipSeparatorDashes)).Append("><label for=\"sd\" style=\"margin:0\">Skip '-' separator lines</label></div>")
          .Append("<label>Strip lines (one per line; a ticket line exactly matching one is dropped. Tap <b>strip</b> beside a raw line to add it.)</label>")
          .Append("<textarea name=\"customStrip\" id=\"cs\" spellcheck=\"false\">")
          .Append(H(string.Join("\n", shown.CustomStripPatterns))).Append("</textarea>")
          .Append("<div class=\"btns\"><button class=\"b pv\" type=\"submit\">PREVIEW</button>");
        if (preview is not null && errors.Count == 0)
            sb.Append("<button class=\"b sv\" id=\"save\" type=\"submit\" formaction=\"/tickets/save\">SAVE THESE RULES &mdash; LIVE FROM THE NEXT TICKET</button>")
              .Append("<span class=\"hint\" id=\"stale\" style=\"display:none;align-self:center\">Changed since the preview: PREVIEW again to save.</span>");
        sb.Append("</div><div class=\"hint\" style=\"margin-top:8px\">Saved to ").Append(H(_rules?.RulesPath)).Append(".</div></form>");

        if (live is not null)
            sb.Append("<form method=\"post\" action=\"/tickets/reset\" class=\"card\" onsubmit=\"return confirm('Remove this station\\u2019s rules and go back to the built-in parsing?')\">")
              .Append("<input type=\"hidden\" name=\"f\" value=\"").Append(H(pick?.Name)).Append("\">")
              .Append("<button class=\"b rs\" type=\"submit\">Back to built-in rules</button></form>");

        sb.Append("""
<script>
 // SAVE posts the form as it is now, so any edit after a preview hides it until PREVIEW again:
 // nothing reaches the kitchen that was not previewed.
 function stale(){const s=document.getElementById('save');if(s){s.style.display='none';document.getElementById('stale').style.display='';}}
 document.getElementById('rules').addEventListener('input',stale);
 document.getElementById('rules').addEventListener('change',stale);
 document.querySelectorAll('td.s button').forEach(b=>b.addEventListener('click',()=>{
  stale();
  const cs=document.getElementById('cs');const t=b.dataset.t;
  const have=cs.value.split('\n').map(x=>x.trim().toLowerCase());
  if(!have.includes(t.toLowerCase()))cs.value=(cs.value.trim()?cs.value.replace(/\s+$/,'')+'\n':'')+t;
  cs.scrollIntoView({block:'center'});
 }));
</script></body></html>
""");
        return sb.ToString();
    }
}
