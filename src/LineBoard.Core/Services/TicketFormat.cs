using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using LineBoard.Core.Models;
using LineBoard.Core.Settings;

namespace LineBoard.Core.Services;

// Ticket Format Tool, shared core (2026-10-05, the owner: "i want the ticket tool built into the kds
// and accessible from admin panel"). The in-app tool (Settings > PRINTER) and the LAN admin page
// (/tickets) both sit on these helpers, so they list the same captures, trace a ticket through
// the same parser and save rules the same way.

/// <summary>What the parser did with one decoded ticket line.</summary>
public enum TicketLineKind
{
    /// <summary>Blank line.</summary>
    Empty,
    /// <summary>Order number / server header line.</summary>
    Order,
    /// <summary>A dish: quantity + name.</summary>
    Item,
    /// <summary>Wrapped continuation of the dish name above.</summary>
    ItemCont,
    /// <summary>Modifier of the dish above (GS B marker or deeper indent).</summary>
    Modifier,
    /// <summary>Destination / table text before the first dish.</summary>
    Destination,
    /// <summary>"SEAT 2" grouping header.</summary>
    Seat,
    /// <summary>Standalone REMAKE marker.</summary>
    Remake,
    /// <summary>Dropped by a rule the technician set (custom strip, section headers off).</summary>
    Stripped,
    /// <summary>Dropped by a built-in rule (separators, header keywords, pre-header noise, Guests:).</summary>
    Skipped,
    /// <summary>Footer and everything after it: ignored.</summary>
    Footer,
}

/// <summary>One decoded line of a captured ticket and what the parser did with it.</summary>
public sealed record TicketLine(int Index, string Raw, int Indent, bool GsbModifier, TicketLineKind Kind);

/// <summary>Every decoded line plus the order the board would receive (null = no card).</summary>
public sealed record TicketTrace(IReadOnlyList<TicketLine> Lines, KdsOrder? Order)
{
    /// <summary>The lines without the blank feed lines a printer job ends with (for display).</summary>
    public IEnumerable<TicketLine> DisplayLines
    {
        get
        {
            int last = Lines.Count - 1;
            while (last >= 0 && Lines[last].Kind == TicketLineKind.Empty) last--;
            return Lines.Take(last + 1);
        }
    }
}

/// <summary>A captured ticket on disk (PrinterListenerService saves every job it receives).</summary>
public sealed record CaptureInfo(string Name, string FullPath, DateTime WrittenLocal, long Length)
{
    public string WhenDisplay => WrittenLocal.ToString("MMM d, h:mm:ss tt", System.Globalization.CultureInfo.InvariantCulture);
}

/// <summary>Listing and reading captured tickets, by enumerated name only (never a built path).</summary>
public static class TicketCaptures
{
    /// <summary>Largest capture the tool will read. Real tickets are a few KB.</summary>
    public const int MaxCaptureBytes = 512 * 1024;

    // ticket_20261005_141530_123.bin, as PrinterListenerService.SaveCapture names them.
    private static readonly Regex NameRx = new(@"^ticket_[0-9_]{1,40}\.bin$", RegexOptions.CultureInvariant);

    /// <summary>True when <paramref name="name"/> looks like a capture file name (no path parts).</summary>
    public static bool IsCaptureName(string? name) => name is not null && NameRx.IsMatch(name);

    /// <summary>Newest first (the names sort by time). Missing folder = empty list, never an error.</summary>
    public static IReadOnlyList<CaptureInfo> List(string dir, int max = 200)
    {
        try
        {
            var d = new DirectoryInfo(dir);
            if (!d.Exists) return [];
            return d.GetFiles("ticket_*.bin")
                .Where(f => IsCaptureName(f.Name))
                .OrderByDescending(f => f.Name, StringComparer.Ordinal)
                .Take(Math.Max(0, max))
                .Select(f => new CaptureInfo(f.Name, f.FullName, f.LastWriteTime, f.Length))
                .ToList();
        }
        catch { return []; }
    }

    /// <summary>
    /// The bytes of the capture called <paramref name="name"/>, or null. The name is looked up in
    /// the folder's own listing, so "..", rooted paths and encoded tricks resolve to nothing.
    /// </summary>
    public static byte[]? Read(string dir, string? name)
    {
        if (!IsCaptureName(name)) return null;
        try
        {
            var d = new DirectoryInfo(dir);
            if (!d.Exists) return null;
            var f = d.GetFiles("ticket_*.bin").FirstOrDefault(x => x.Name == name);
            if (f is null || f.Length > MaxCaptureBytes) return null;
            return File.ReadAllBytes(f.FullName);
        }
        catch { return null; }
    }
}

/// <summary>Plain-text rendering of a parsed order, the same for the in-app tool and the web page.</summary>
public static class TicketPreview
{
    public const string NoOrder =
        "(no card) The board would not show this ticket: no order number (\"Ticket:\" footer or " +
        "\"Order:\" line) or no dish lines were found.";

    public static string Render(KdsOrder? order)
    {
        if (order is null) return NoOrder;
        var sb = new StringBuilder();
        sb.Append('#').Append(order.OrderNumber);
        if (!string.IsNullOrWhiteSpace(order.ServerName)) sb.Append("    ").Append(order.ServerName);
        sb.AppendLine();
        if (!string.IsNullOrWhiteSpace(order.Destination)) sb.AppendLine(order.Destination);
        if (order.IsRemake) sb.AppendLine("REMAKE");
        if (order.RoundNumber is { } round) sb.AppendLine($"ROUND {round}");
        if (order.CookTimeMinutes is { } cook) sb.AppendLine($"COOK TIME {cook} min");
        if (order.IsTicketComplete) sb.AppendLine("(ticket-complete message)");
        sb.AppendLine(new string('-', 30));
        string? seat = null;
        foreach (var it in order.Items)
        {
            if (it.SeatLabel != seat && it.SeatLabel is not null) sb.AppendLine($"[{it.SeatLabel}]");
            seat = it.SeatLabel;
            sb.Append(it.Quantity).Append(" x ").AppendLine(it.Name);
            foreach (var m in it.ModifierList) sb.Append("      ").AppendLine(m);
        }
        return sb.ToString().TrimEnd();
    }
}

/// <summary>
/// The rule knobs both tool surfaces edit, and the copy/validate logic behind them. Editing
/// always starts from the site's CURRENT rules (or the built-in defaults), so fields the tool has
/// no control for (the regexes and keyword lists) carry over untouched when it saves.
/// </summary>
public static class TicketRules
{
    public const int MinModifierIndent = 1, MaxModifierIndent = 20;
    public const int MaxStripPatterns = 50, MaxStripPatternLength = 120;

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    /// <summary>A deep copy (the listener must never share an instance an editor is changing).</summary>
    public static RuleSet Clone(RuleSet? rules)
        => rules is null ? new RuleSet() : JsonSerializer.Deserialize<RuleSet>(JsonSerializer.Serialize(rules, Json), Json) ?? new RuleSet();

    public static string ToJson(RuleSet rules) => JsonSerializer.Serialize(rules, Json);

    /// <summary>
    /// Clean a list of custom strip lines: trimmed, no blanks, no duplicates (case-insensitive,
    /// as the parser compares them), each at most <see cref="MaxStripPatternLength"/> chars.
    /// Errors name what was dropped; nothing here throws.
    /// </summary>
    public static List<string> CleanStripPatterns(IEnumerable<string> raw, List<string> errors)
    {
        var list = new List<string>();
        foreach (var line in raw)
        {
            var t = line.Trim();
            if (t.Length == 0) continue;
            if (t.Length > MaxStripPatternLength) { errors.Add($"A strip line longer than {MaxStripPatternLength} characters was ignored."); continue; }
            if (list.Any(x => x.Equals(t, StringComparison.OrdinalIgnoreCase))) continue;
            if (list.Count >= MaxStripPatterns) { errors.Add($"Only the first {MaxStripPatterns} strip lines are kept."); break; }
            list.Add(t);
        }
        return list;
    }

    /// <summary>
    /// Apply a posted form (the LAN page) on top of <paramref name="baseRules"/>. Field names:
    /// modifierIndent, stripPrices, keepSectionHeaders, skipEqualsLines, skipSeparatorDashes
    /// (checkboxes: present = on) and customStrip (one line per pattern). Returns a new RuleSet;
    /// a bad indent keeps the base value and adds an error.
    /// </summary>
    public static RuleSet FromForm(RuleSet? baseRules, IReadOnlyDictionary<string, string> form, List<string> errors)
    {
        var r = Clone(baseRules);
        if (form.TryGetValue("modifierIndent", out var ind))
        {
            if (int.TryParse(ind.Trim(), out var n) && n >= MinModifierIndent && n <= MaxModifierIndent) r.ModifierIndent = n;
            else errors.Add($"Modifier indent must be a whole number from {MinModifierIndent} to {MaxModifierIndent}; kept {r.ModifierIndent}.");
        }
        r.StripPrices         = form.ContainsKey("stripPrices");
        r.KeepSectionHeaders  = form.ContainsKey("keepSectionHeaders");
        r.SkipEqualsLines     = form.ContainsKey("skipEqualsLines");
        r.SkipSeparatorDashes = form.ContainsKey("skipSeparatorDashes");
        var strips = form.TryGetValue("customStrip", out var cs) ? cs : "";
        r.CustomStripPatterns = CleanStripPatterns(strips.Replace("\r", "").Split('\n'), errors);
        return r;
    }
}
