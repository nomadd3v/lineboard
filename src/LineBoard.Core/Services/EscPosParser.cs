using System.Text;
using System.Text.RegularExpressions;
using LineBoard.Core.Models;
using LineBoard.Core.Settings;

namespace LineBoard.Core.Services;

/// <summary>
/// Parses raw ESC/POS kitchen ticket bytes into a KdsOrder.
/// </summary>
public static class EscPosParser
{
    private const byte ESC = 0x1B;
    private const byte GS  = 0x1D;

    // Tickets without GS B markers (e.g. the POS) render items at a shallow
    // indent and modifiers indented well beyond it (observed: items at 2, modifiers
    // at 7). Windows Generic/Text can compress that to three columns on the RAW
    // stream, so accept three or more while an item is active.
    private const int ModifierIndent = 3;

    // HARD CAPS on untrusted printer input, so a malformed/adversarial/garbage stream can't
    // produce a value that wedges the display. A single ~1 MB line without a newline made a
    // wrapping TextBlock hang the UI thread permanently (a one-ticket DoS). A real receipt line
    // is <=48 chars, a real ticket a few dozen lines/items — these caps sit far above anything
    // legitimate while bounding worst-case work/memory. Truncating at the LINE level covers every
    // downstream string (item name, server, order #, destination, modifiers all derive from lines).
    private const int MaxLineLength = 256;   // chars kept per line; excess printable bytes are dropped
    private const int MaxLines      = 4000;  // stop after this many lines (flood of newlines)
    private const int MaxItems      = 1000;  // stop adding items to one order

    /// <param name="rules">
    /// Per-site parsing RuleSet saved by the Ticket Format Tool (Settings > PRINTER, or the LAN
    /// admin page's Ticket Format page; see LineBoard.Core.Settings.RuleSet). When
    /// null (the default), parsing uses exactly the hardcoded behaviour below; a RuleSet with every field at
    /// its default reproduces that hardcoded behaviour too (see RuleSetParityTests). Metadata
    /// tags not covered by RuleSet — seat headers, REMAKE markers, cooktime/round tags, the
    /// fire-at timestamp, ticket-complete matching — are never affected by rules.
    /// </param>
    public static KdsOrder? Parse(byte[] data, string ticketCompleteText = "", RuleSet? rules = null)
    {
        var (lines, modifierFlags) = ExtractLines(data);
        return ParseLines(lines, modifierFlags, ticketCompleteText, rules);
    }

    /// <summary>
    /// The Ticket Format Tool's view of a ticket: <see cref="Parse"/>'s exact result plus, for
    /// every decoded line, the decision the parser made about it. The labels come from hooks
    /// inside the one real parse (not a second classifier), so what the tool shows is what the
    /// listener does with the same bytes and rules.
    /// </summary>
    public static TicketTrace Trace(byte[] data, string ticketCompleteText = "", RuleSet? rules = null)
    {
        var (lines, modifierFlags) = ExtractLines(data);
        var kinds = new TicketLineKind[lines.Count];   // default Empty
        var order = ParseLines(lines, modifierFlags, ticketCompleteText, rules, (i, k) => kinds[i] = k);
        var traced = new List<TicketLine>(lines.Count);
        for (int i = 0; i < lines.Count; i++)
        {
            var raw = lines[i];
            traced.Add(new TicketLine(i, raw, raw.Length - raw.TrimStart(' ').Length, modifierFlags[i], kinds[i]));
        }
        return new TicketTrace(traced, order);
    }

    // ── Step 1: strip ESC/POS control bytes, tag modifier lines ──────────────

    private static (List<string> lines, List<bool> modifierFlags) ExtractLines(byte[] data)
    {
        var lines    = new List<string>();
        var flags    = new List<bool>();
        var current  = new StringBuilder();
        bool inMod   = false;
        int i        = 0;

        void Flush()
        {
            lines.Add(current.ToString());
            flags.Add(inMod);
            current.Clear();
        }

        while (i < data.Length)
        {
            if (lines.Count >= MaxLines) break;   // bound total lines from an adversarial stream

            byte b = data[i];

            // ESC sequences: ESC + 1-byte command + 1-byte param (all known commands here are 3 bytes)
            if (b == ESC && i + 2 < data.Length)
            {
                i += 3;
                continue;
            }

            // GS sequences
            if (b == GS && i + 2 < data.Length)
            {
                byte cmd = data[i + 1];
                if (cmd == (byte)'B')
                {
                    inMod = data[i + 2] == 1;
                    i += 3;
                }
                else if (cmd == (byte)'V')
                {
                    i += 4; // GS V B n
                }
                else
                {
                    i += 3;
                }
                continue;
            }

            // CRLF
            if (b == 0x0D && i + 1 < data.Length && data[i + 1] == 0x0A)
            {
                Flush();
                i += 2;
                continue;
            }

            // Some Windows Generic/Text jobs use a bare carriage return for each
            // receipt row. Treat it as a line boundary instead of collapsing the
            // entire job into one unparseable line.
            if (b == 0x0D)
            {
                Flush();
                i++;
                continue;
            }

            // LF
            if (b == 0x0A)
            {
                Flush();
                i++;
                continue;
            }

            // Printable byte — but never let one line grow past the cap (a single unbounded
            // line is what hung the layout). Excess printable bytes are consumed and dropped.
            if (b >= 0x20 && current.Length < MaxLineLength)
                current.Append((char)b);

            i++;
        }

        if (current.Length > 0)
            Flush();

        return (lines, flags);
    }

    // ── Step 2: parse annotated lines into KdsOrder ───────────────────────────

    private static readonly Regex OrderLineRx = new(
        @"(?:Order|Orden):\s*(\S+)\s+(?:Server|Servidor):\s*(.+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ItemLineRx = new(
        @"^(\d+)\s+(.+)", RegexOptions.Compiled);

    // Rules-path defaults/fallbacks — used when a RuleSet is supplied but is missing a field
    // (a null list from a hand-edited rules.json) or the field's pattern fails to compile. These
    // mirror the hardcoded checks above exactly, so falling back to them is never a regression.
    private static readonly List<string> DefaultHeaderSkipKeywords  = ["KDS", "Station 1"];
    private static readonly List<string> DefaultFooterStartKeywords = ["Sent:", "Ticket:", "Enviado:", "Tiquet:"];

    /// <summary>Compiles a technician-supplied regex pattern defensively: null/empty/invalid
    /// syntax all return null (caller falls back to the hardcoded regex) rather than throwing.
    /// Timeout guards against a pathological pattern hanging on adversarial/garbage ticket
    /// bytes, same rationale as PriceSuffixRx below.</summary>
    private static Regex? TryRegex(string? pattern)
    {
        if (string.IsNullOrEmpty(pattern)) return null;
        try { return new Regex(pattern, RegexOptions.None, TimeSpan.FromMilliseconds(100)); }
        catch (ArgumentException) { return null; }   // invalid regex syntax in a hand-edited rules.json
    }

    private static readonly Regex CookTimeTagRx    = new(@"<cooktime\s+(\d+)>",     RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex CookTimeBracketRx = new(@"\[(\d+)\s+COOK\s*TIME\]", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex RoundTagRx        = new(@"<ROUND\s+(\d+)>",        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex MultiSpaceRx      = new(@"\s{2,}",                   RegexOptions.Compiled);

    /// <summary>
    /// Remove the cook-time / round tags from display text and collapse the whitespace they
    /// leave behind. Their MEANING is still applied: the ticket-level scan over the raw text
    /// sets CookTimeMinutes / RoundNumber regardless of which line the tag was printed on.
    /// </summary>
    public static string StripMetaTags(string text)
    {
        if (string.IsNullOrEmpty(text) || (text.IndexOf('<') < 0 && text.IndexOf('[') < 0)) return text;
        var t = CookTimeTagRx.Replace(text, " ");
        t = CookTimeBracketRx.Replace(t, " ");
        t = RoundTagRx.Replace(t, " ");
        return MultiSpaceRx.Replace(t, " ").Trim();
    }
    private static readonly Regex UnixTimestampRx   = new(@"\b(\d{10})\b",           RegexOptions.Compiled);

    // Seat grouping header. Deliberately ANCHORED and label-only ("SEAT 2", "Seat 2:",
    // "*** SEAT 2 ***", "ASIENTO 2") so it can never swallow a real menu line that merely
    // mentions a seat. Decorative asterisks/dashes are common on POS receipts.
    private static readonly Regex SeatLineRx = new(
        @"^[\s*\-=]*(?:SEAT|ASIENTO)\s*#?\s*([A-Za-z0-9]{1,8})\s*[:\-]?[\s*\-=]*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Standalone remake marker on its own line. Same anchoring rule: an item literally named
    // "REMAKE SPECIAL" must stay an item, so the line has to be nothing BUT the marker.
    private static readonly Regex RemakeLineRx = new(
        @"^[\s*\-=<\[]*REMAKE[\s*\-=>\]]*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// Turns decoded lines into an order. A pre-scan finds the header fields (server, table) and
    /// the footer ticket number; the main pass then walks the lines in order, grouping an item
    /// line with the name continuations and modifier lines that follow it (modifiers are marked
    /// by GS B tags when the stream has any, otherwise by print indent), tracking seat headers
    /// and remake markers, and skipping header/footer/separator noise. Returns null when no order
    /// number can be found, or when the ticket has no items and is not a ticket-complete notice.
    /// <paramref name="mark"/>, when given, is told how each line was classified (used by Trace).
    /// </summary>
    private static KdsOrder? ParseLines(List<string> lines, List<bool> modifierFlags,
        string ticketCompleteText = "", RuleSet? rules = null, Action<int, TicketLineKind>? mark = null)
    {
        string? orderNumber = null;
        string? serverName  = null;
        var destParts        = new List<string>();
        var items            = new List<OrderItem>();

        OrderItem?    currentItem      = null;
        List<string>  itemNameParts    = [];
        List<string>  modifierLines    = [];
        string?       currentSeat      = null;   // set by a SEAT header, applied to following items
        bool          isRemake         = false;
        bool          orderLineSeen    = false;

        // GS B markers tag modifiers explicitly (ESC/POS tickets). Tickets without
        // any GS B (e.g. POS) denote modifiers purely by indentation, and each
        // such line is already a complete modifier (no 16-char word-wrap).
        bool gsbMods = modifierFlags.Contains(true);

        // ── Standard POS header: "Server: NAME" + footer "Ticket: N" (+ "Table: X") ────
        // This is what a stock POS KDS printer template prints — the order number is the
        // ticket counter in the footer and the server is on its own header line. An
        // "Order: N   Server: NAME" line (some templates add it) is an OPTIONAL override:
        // when present it wins for both fields; when absent nothing is lost. The parser
        // does not require the Order: line, because stock tickets do not print one.
        const StringComparison OIC = StringComparison.OrdinalIgnoreCase;
        string? hdrServer = null, hdrTicket = null, hdrTable = null;
        int serverLineIndex = -1;   // the ONE line consumed as the header; only it is skipped below
        bool hasItemLine = false;
        for (int i = 0; i < lines.Count; i++)
        {
            var t = lines[i].Trim();
            if (t.Length == 0) continue;
            if (t.StartsWith("Order:", OIC) || t.StartsWith("Orden:", OIC)) continue;   // handled in the loop

            // Server:/Table: are HEADER fields - they only count before the first item line. A
            // "Server: no onions" note further down the ticket is content, not the header, and
            // must reach the item it belongs to. Ticket:/Tiquet: is the FOOTER counter, so it is
            // read anywhere in the payload.
            if (hdrTicket == null && (t.StartsWith("Ticket:", OIC) || t.StartsWith("Tiquet:", OIC)))
                hdrTicket = t[(t.IndexOf(':') + 1)..].Trim();
            else if (char.IsDigit(t[0]))
                hasItemLine = true;
            else if (!hasItemLine && hdrServer == null
                     && (t.StartsWith("Server:", OIC) || t.StartsWith("Servidor:", OIC)))
            {
                hdrServer = t[(t.IndexOf(':') + 1)..].Trim();
                serverLineIndex = i;
            }
            else if (!hasItemLine && hdrTable == null
                     && (t.StartsWith("Table:", OIC) || t.StartsWith("Mesa:", OIC)))
                hdrTable = t[(t.IndexOf(':') + 1)..].Trim();
        }

        // "Ticket: N" is a real POS footer, so it alone identifies a ticket. "Table: X" is much
        // weaker - a customer check copy or a stray payload misrouted to :9100 can carry one - so
        // it only names an order when the payload also looks like a ticket (has an item line).
        // Without this guard any text containing "Table: 5" produced a ghost card on the board.
        var hdrOrder = !string.IsNullOrEmpty(hdrTicket) ? hdrTicket
                     : (hasItemLine ? hdrTable : null);
        if (!string.IsNullOrEmpty(hdrOrder))
        {
            orderNumber = hdrOrder;
            serverName  = string.IsNullOrEmpty(hdrServer) ? null : hdrServer;
        }

        // ── Effective rules-path knobs ──────────────────────────────────────────
        // Every one of these defaults to EscPosParser's own hardcoded behaviour when rules is
        // null OR a field on rules is missing/invalid, so "no rules.json for this site" and
        // "rules.json present but malformed" degrade to the exact same parsing (see
        // RuleSetParityTests + RulesServiceTests). Seat/remake/cooktime/round/timestamp/
        // ticket-complete detection below is NOT covered by any of these — RuleSet has no knobs
        // for them, they are POS-embedded metadata, not per-site format variance.
        int    effModifierIndent      = rules?.ModifierIndent ?? ModifierIndent;
        bool   effStripPrices         = rules?.StripPrices ?? true;
        bool   effKeepSectionHeaders  = rules?.KeepSectionHeaders ?? true;
        bool   effSkipEqualsLines     = rules?.SkipEqualsLines ?? true;
        bool   effSkipSeparatorDashes = rules?.SkipSeparatorDashes ?? true;
        var    effHeaderSkipKeywords  = rules?.HeaderSkipKeywords ?? DefaultHeaderSkipKeywords;
        var    effFooterStartKeywords = rules?.FooterStartKeywords ?? DefaultFooterStartKeywords;
        var    effCustomStrip         = rules?.CustomStripPatterns ?? [];
        Regex  effOrderRx             = (rules != null ? TryRegex(rules.OrderLineRegex) : null) ?? OrderLineRx;
        Regex  effItemRx              = (rules != null ? TryRegex(rules.ItemLineRegex)  : null) ?? ItemLineRx;

        // Price-strip regex: fall back to the hardcoded PriceSuffixRx (and its '·'-presence
        // fast path, safe only for that exact pattern) unless rules supplies a genuinely
        // different pattern.
        bool  usingDefaultPriceRegex = rules == null
            || string.IsNullOrEmpty(rules.PriceRegex)
            || rules.PriceRegex == DefaultPriceRegexPattern;
        Regex? effPriceRx = usingDefaultPriceRegex ? PriceSuffixRx : (TryRegex(rules!.PriceRegex) ?? PriceSuffixRx);

        string StripPriceEffective(string s)
        {
            if (!effStripPrices) return s;
            // The fast path below is only correct for the hardcoded default pattern, which
            // always requires the middle-dot — a custom PriceRegex may not, so it must always
            // run the regex.
            if (usingDefaultPriceRegex && s.IndexOf('·') < 0) return s;
            try   { return effPriceRx!.Replace(s, "").TrimEnd(); }
            catch (RegexMatchTimeoutException) { return s; }   // pathological input → keep raw, never hang
        }

        // A custom OrderLineRegex/ItemLineRegex can compile cleanly (valid syntax) yet still be
        // pathological at MATCH time — e.g. a classic catastrophic-backtracking shape like
        // "(a+)+$" — which TryRegex's compile-time try/catch can never catch. Every regex used on
        // untrusted ticket text needs this same match-time guard StripPriceEffective already has
        // for PriceRegex: on timeout, fall back to the hardcoded pattern (which is simple enough,
        // and the line length is capped, that it is not expected to itself time out) rather than
        // letting the exception propagate out of Parse() and drop the whole ticket.
        static Match SafeMatch(Regex primary, Regex fallback, string input)
        {
            try { return primary.Match(input); }
            catch (RegexMatchTimeoutException)
            {
                try { return fallback.Match(input); }
                catch (RegexMatchTimeoutException) { return Match.Empty; }
            }
        }

        // Indent-style: each indented line is already a complete modifier — keep them
        // one per line so they render as separate (secondary-coloured) modifier rows.
        string? JoinModifiersEffective(List<string> raw)
        {
            var mods = raw.Select(m => StripMetaTags(StripPriceEffective(m.Trim()))).Where(m => m.Length > 0).ToList();
            return mods.Count == 0 ? null : string.Join("\n", mods);
        }

        void FinalizeItem()
        {
            if (currentItem == null) return;
            // Cook-time / round tags carry ticket meaning (picked up by the raw-text scan below)
            // but are not part of any dish's name - a POS that prints "<cooktime 8>" on the item
            // line, or on a bare line after the last item, would stay in the name and wrap
            // the row ("Onion Rings <cooktime 6>"). Strip them wherever they sit.
            currentItem.Name      = StripMetaTags(string.Join(" ", itemNameParts.Select(p => p.Trim()))).Trim();
            // One modifier per line, for both GS B and indent-marked tickets — each line the
            // POS emits is its own modifier. (Rejoining 16-char printer word-wraps
            // for GS B tickets is deliberately not done: it false-merges distinct short modifiers
            // like "Med Rare" + "Add Mushrooms" onto one line.)
            currentItem.Modifiers = JoinModifiersEffective(modifierLines);
            currentItem.SeatLabel = currentSeat;
            if (items.Count < MaxItems)          // bound items per order (defense-in-depth)
                items.Add(currentItem);
            currentItem   = null;
            itemNameParts = [];
            modifierLines = [];
        }

        for (int i = 0; i < lines.Count; i++)
        {
            var raw     = lines[i];
            var trimmed = raw.Trim();
            bool isMod  = modifierFlags[i];

            if (trimmed.Length == 0)                                                    continue;
            if (effSkipSeparatorDashes && trimmed.All(c => c == '-'))                    { mark?.Invoke(i, TicketLineKind.Skipped); continue; } // separator
            // NB: dash-wrapped section headers ("--- Whole ---", "--- 1st Half ---") are, by
            // default, intentionally KEPT as modifier lines (the UI colours them distinctly) —
            // see the KeepSectionHeaders check below, after the custom-strip check.
            if (effHeaderSkipKeywords.Any(k => k.Length > 0 && trimmed.Contains(k)))     { mark?.Invoke(i, TicketLineKind.Skipped); continue; } // header
            if (effFooterStartKeywords.Any(k => k.Length > 0
                    && trimmed.StartsWith(k, StringComparison.OrdinalIgnoreCase)))
            {
                if (mark is not null)   // footer: everything from here on is ignored
                    for (int f = i; f < lines.Count; f++)
                        if (lines[f].Trim().Length > 0) mark(f, TicketLineKind.Footer);
                break;
            }
            if (effSkipEqualsLines && trimmed.All(c => c == '='))                        { mark?.Invoke(i, TicketLineKind.Skipped); continue; } // FIRE banner / divider

            // Technician-marked exact-text lines to drop for this site (rules-path only —
            // empty/absent by default, so this is a no-op without a RuleSet).
            if (effCustomStrip.Any(p => p.Length > 0 && trimmed.Equals(p, StringComparison.OrdinalIgnoreCase)))
            { mark?.Invoke(i, TicketLineKind.Stripped); continue; }

            // Dash-wrapped section header ("--- Whole ---"): only a rules-path with
            // KeepSectionHeaders explicitly OFF strips these; the hardcoded/default behaviour
            // always keeps them (they simply flow through as a modifier/name-continuation line
            // below, the same as with no rules).
            if (!effKeepSectionHeaders)
            {
                bool dashHeader = trimmed.StartsWith("-") && trimmed.EndsWith("-") && trimmed.Any(char.IsLetter);
                if (dashHeader) { mark?.Invoke(i, TicketLineKind.Stripped); continue; }
            }

            // Modifier line — attach to current item
            if (isMod)
            {
                modifierLines.Add(trimmed);
                mark?.Invoke(i, TicketLineKind.Modifier);
                continue;
            }

            // Standalone remake marker. Consumed here so it can never land in an item name,
            // a modifier list, or the destination (otherwise it becomes an item-name part
            // whenever it appears after the first item).
            if (RemakeLineRx.IsMatch(trimmed))
            {
                isRemake = true;
                mark?.Invoke(i, TicketLineKind.Remake);
                continue;
            }

            // Seat grouping header — a HEADER, not a menu line. Close the item in progress so
            // the seat applies from the next item onward.
            var seatMatch = SeatLineRx.Match(trimmed);
            if (seatMatch.Success)
            {
                FinalizeItem();
                currentSeat = $"SEAT {seatMatch.Groups[1].Value.ToUpperInvariant()}";
                mark?.Invoke(i, TicketLineKind.Seat);
                continue;
            }

            // Optional "Order: N   Server: NAME" line — overrides the standard header fields.
            if (!orderLineSeen
                && (trimmed.StartsWith("Order:", OIC) || trimmed.StartsWith("Orden:", OIC)))
            {
                orderLineSeen = true;
                var m = SafeMatch(effOrderRx, OrderLineRx, trimmed);
                if (m.Success)
                {
                    orderNumber = m.Groups[1].Value;
                    serverName  = m.Groups[2].Value.Trim();
                }
                mark?.Invoke(i, TicketLineKind.Order);
                continue;
            }

            if (orderNumber == null) { mark?.Invoke(i, TicketLineKind.Skipped); continue; } // skip pre-header noise

            // Skip ONLY the exact header line the pre-scan consumed as the server name. Matching
            // every "Server:"-prefixed line here ate legitimate body text - a kitchen note or
            // modifier reading "Server: no onions" vanished from the ticket.
            if (i == serverLineIndex) { mark?.Invoke(i, TicketLineKind.Order); continue; }

            // POS modifiers are identified by their deeper print-column indent,
            // including modifiers whose text begins with a number ("3 Piece",
            // "1 Patty"). Honor that structural signal BEFORE the generic quantity
            // rule below or those lines incorrectly start new menu items.
            if (currentItem != null && !gsbMods)
            {
                int indent = raw.Length - raw.TrimStart(' ').Length;
                if (indent >= effModifierIndent)
                {
                    modifierLines.Add(trimmed);
                    mark?.Invoke(i, TicketLineKind.Modifier);
                    continue;
                }
            }

            // Item line: starts with digit (qty)
            if (char.IsDigit(trimmed[0]))
            {
                FinalizeItem();
                var m = SafeMatch(effItemRx, ItemLineRx, trimmed);
                if (m.Success)
                {
                    int qty     = int.TryParse(m.Groups[1].Value, out var q) ? q : 1;
                    currentItem = new OrderItem { Name = "", Quantity = qty };
                    itemNameParts.Add(m.Groups[2].Value.Trim());
                }
                mark?.Invoke(i, m.Success ? TicketLineKind.Item : TicketLineKind.Skipped);
                continue;
            }

            // Indented line under an item. GS B tickets carry modifiers via the
            // isMod flag above, so a bare line here is a wrapped item-name part.
            // Non-GS B tickets (POS) mark modifiers only by deeper indentation —
            // a clearly-indented line is a modifier, not a name continuation.
            if (currentItem != null)
            {
                itemNameParts.Add(trimmed);
                mark?.Invoke(i, TicketLineKind.ItemCont);
                continue;
            }

            // Destination line (after order header, before any items)
            if (!trimmed.StartsWith("Guests:", StringComparison.OrdinalIgnoreCase)
                && !trimmed.StartsWith("Invitados:", StringComparison.OrdinalIgnoreCase))
            {
                destParts.Add(trimmed);
                mark?.Invoke(i, TicketLineKind.Destination);
            }
            else mark?.Invoke(i, TicketLineKind.Skipped);
        }

        FinalizeItem();

        if (orderNumber == null) return null;

        // Scan raw text for metadata tags
        var rawText = string.Join("\n", lines);

        int? cookTime = null;
        var ctTag = CookTimeTagRx.Match(rawText);
        if (ctTag.Success && int.TryParse(ctTag.Groups[1].Value, out var ct1)) cookTime = ct1;
        if (cookTime == null)
        {
            var ctBracket = CookTimeBracketRx.Match(rawText);
            if (ctBracket.Success && int.TryParse(ctBracket.Groups[1].Value, out var ct2)) cookTime = ct2;
        }

        int? roundNumber = null;
        var roundMatch = RoundTagRx.Match(rawText);
        if (roundMatch.Success && int.TryParse(roundMatch.Groups[1].Value, out var rn)) roundNumber = rn;

        DateTime? fireAt = null;
        var tsMatch = UnixTimestampRx.Match(rawText);
        if (tsMatch.Success && long.TryParse(tsMatch.Groups[1].Value, out var unixSec))
            fireAt = DateTimeOffset.FromUnixTimeSeconds(unixSec).UtcDateTime;

        bool isComplete = !string.IsNullOrEmpty(ticketCompleteText)
            && rawText.Contains(ticketCompleteText, StringComparison.OrdinalIgnoreCase);

        // A ticket that yielded NO items is not something the kitchen can cook. A real case:
        // a POS VOID reprint prints its line as
        // "VOIDED - 1  HUEVOS RANCHEROS", which no item rule matches, so the payload produced a
        // card with a valid footer number and zero items — and because that empty card stayed
        // active, the next real ticket for the same number was dropped as a duplicate. Same class
        // as the "Table: X" ghost-card guard above, which only covered the Table-derived number.
        // A ticket-complete payload legitimately carries no items, so it is exempt.
        if (items.Count == 0 && !isComplete) return null;

        return new KdsOrder
        {
            OrderNumber      = orderNumber,
            ServerName       = serverName,
            Destination      = destParts.Count > 0 ? string.Join(" - ", destParts) : null,
            Items            = items,
            CookTimeMinutes  = cookTime,
            RoundNumber      = roundNumber,
            FireAtUtc        = fireAt,
            IsTicketComplete = isComplete,
            IsRemake         = isRemake,
        };
    }

    // ── Modifier price-stripping ──────────────────────────────────────────────
    // POS appends a price to each topping/modifier ("PEPPERONI · $2.50"); the
    // middle-dot is 0x00B7. The kitchen doesn't need the price — strip a trailing
    // " · $<amount>" (the topping name, incl. any */= prefix, is kept).
    //
    // The '·'-presence fast path in StripPriceEffective (in ParseLines above) is only safe for
    // this exact hardcoded pattern — it always requires the middle-dot, so a line without one
    // provably can't match and the regex is skipped entirely (this is also the ReDoS guard: the
    // pattern's leading \s* before the required '·' backtracks quadratically on interior
    // whitespace, so it must never run on a line that can't match). A rules-path PriceRegex
    // that differs from this pattern cannot rely on that fast path — see usingDefaultPriceRegex.
    private const string DefaultPriceRegexPattern = @"\s*·\s*\$\s*\d+(?:\.\d+)?\s*$";

    private static readonly Regex PriceSuffixRx = new(
        DefaultPriceRegexPattern, RegexOptions.Compiled, TimeSpan.FromMilliseconds(100));
}
