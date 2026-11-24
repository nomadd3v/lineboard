namespace LineBoard.Core.Settings;

/// <summary>
/// The configurable knobs that drive ESC/POS ticket parsing. These mirror exactly the
/// decision points hard-coded in <see cref="Services.EscPosParser"/>, so a saved
/// <c>rules.json</c> (from the built-in Ticket Format Tool, see Services.TicketRules) can feed
/// <see cref="Services.EscPosParser.Parse"/> directly.
///
/// Every default below is deliberately set to match EscPosParser's own hardcoded constants
/// exactly — a brand-new <c>RuleSet()</c> must parse every ticket format identically to
/// <c>EscPosParser.Parse(data)</c> called with no RuleSet at all (see
/// <c>tests/LineBoard.Tests/RuleSetParityTests.cs</c>, which asserts this over every real fixture,
/// including the Spanish POS contract and the seat/remake markers). That parity is what makes
/// "load a rules.json, or fall back to the hardcoded behaviour" a genuinely zero-regression
/// default rather than a per-site format regression waiting to happen.
///
/// NOT covered by this RuleSet (kept structurally hardcoded regardless, because the technician
/// tool has no knobs for them and they are not per-site format variance — they are metadata the
/// POS itself embeds): seat-grouping headers, standalone REMAKE markers, `&lt;cooktime&gt;` /
/// `[N COOK TIME]` tags, `&lt;ROUND n&gt;` tags, the unix-timestamp fire-at tag, and the
/// ticket-complete text match.
/// </summary>
public class RuleSet
{
    /// <summary>Indent (spaces) at/over which a line under an item is treated as a modifier
    /// (for tickets without GS B markers, e.g. POS). Matches EscPosParser's hardcoded
    /// <c>ModifierIndent = 3</c> (tickets at indent 2, modifiers at indent 7+; Windows
    /// Generic/Text can compress that down to three columns, hence 3 not a larger value).</summary>
    public int ModifierIndent { get; set; } = 3;

    /// <summary>Historical: the field width the POS used to word-wrap GS B modifiers at, once
    /// used to rejoin wrapped lines. EscPosParser no longer rejoins wrapped modifiers (each
    /// printed line is kept as its own modifier — rejoining false-merged distinct short
    /// modifiers), so this value is currently unused by the parser. Kept for rules.json schema
    /// stability; do not wire it to new rejoin logic without re-reading EscPosParser's comment
    /// on why that was removed.</summary>
    public int ModifierFieldWidth { get; set; } = 16;

    /// <summary>Strip a trailing price (e.g. " · $2.50") from modifier lines.</summary>
    public bool StripPrices { get; set; } = true;

    /// <summary>Matches EscPosParser's hardcoded PriceSuffixRx exactly.</summary>
    public string PriceRegex { get; set; } = @"\s*·\s*\$\s*\d+(?:\.\d+)?\s*$";

    /// <summary>Keep dash-wrapped section headers ("--- Whole ---") as (distinctly-coloured)
    /// lines rather than stripping them. EscPosParser's hardcoded path always keeps them (they
    /// simply flow through as ordinary modifier/name-continuation lines); this flag lets a
    /// rules-path parse explicitly drop them for a site that doesn't want them.</summary>
    public bool KeepSectionHeaders { get; set; } = true;

    /// <summary>Skip lines that are entirely '=' (FIRE banners / dividers).</summary>
    public bool SkipEqualsLines { get; set; } = true;

    /// <summary>Skip lines that are entirely '-' (separators).</summary>
    public bool SkipSeparatorDashes { get; set; } = true;

    /// <summary>Matches EscPosParser's hardcoded OrderLineRx exactly: bilingual
    /// (English/Spanish) and case-insensitive via the inline <c>(?i)</c> flag. Only applies to
    /// the OPTIONAL "Order: N  Server: NAME" line — the standard POS ticket has none, and the
    /// parser takes the order number from the footer "Ticket: N" and the server from the
    /// standalone "Server:" header line instead.</summary>
    public string OrderLineRegex { get; set; } = @"(?i)(?:Order|Orden):\s*(\S+)\s+(?:Server|Servidor):\s*(.+)";

    /// <summary>Matches EscPosParser's hardcoded ItemLineRx exactly.</summary>
    public string ItemLineRegex { get; set; } = @"^(\d+)\s+(.+)";

    /// <summary>Lines containing any of these are dropped as printer headers. Matches
    /// EscPosParser's hardcoded check exactly.</summary>
    public List<string> HeaderSkipKeywords { get; set; } = new() { "KDS", "Station 1" };

    /// <summary>Parsing stops when a line starts with any of these (footer). Matches
    /// EscPosParser's hardcoded English+Spanish set exactly (Sent:/Ticket:/Enviado:/Tiquet:).</summary>
    public List<string> FooterStartKeywords { get; set; } = new() { "Sent:", "Ticket:", "Enviado:", "Tiquet:" };

    /// <summary>Extra exact-text (trimmed) lines the technician marked to strip. Additive —
    /// empty by default, so it never changes hardcoded behaviour on its own.</summary>
    public List<string> CustomStripPatterns { get; set; } = new();
}
