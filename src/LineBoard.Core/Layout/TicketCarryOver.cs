namespace LineBoard.Core.Layout;

// ════════════════════════════════════════════════════════════════════════════════════════════
// LONG TICKETS CARRY OVER (the owner, 2026-10-05).
//
// A ticket whose items do not fit the card height is split into continuation cards in
// consecutive board slots instead of scrolling inside its card. This file is the whole
// decision, kept pure (no Avalonia) so it is unit-tested: the view MEASURES the real rendered
// heights (item blocks, modifier rows, header / footer chrome) and hands them in; the split and
// the page placement below are a function of those numbers and nothing else. Same numbers in,
// same plan out - which is what stops the measure -> re-plan -> measure loop from oscillating.
// ════════════════════════════════════════════════════════════════════════════════════════════

/// <summary>Measured height of one dish block, as rendered on this skin at this card width.</summary>
public sealed class ItemMeasure
{
    /// <summary>
    /// The block minus its modifier rows: qty + name (wrapped), a seat header above it when it
    /// opens a seat run, and the gap to the next block. When <see cref="Modifiers"/> is null
    /// this is the WHOLE block (the rows were not measured individually).
    /// </summary>
    public double Head { get; init; }

    /// <summary>Per-modifier row heights, or null when only the whole block was measured.</summary>
    public IReadOnlyList<double>? Modifiers { get; init; }

    /// <summary>How many modifiers the item has (known even when the rows were not measured).</summary>
    public int ModifierCount { get; init; }

    /// <summary>Head of a "(cont.)" segment - the name repeated - once one has been rendered.</summary>
    public double? ContinuationHead { get; init; }

    public double Block => Head + (Modifiers?.Sum() ?? 0);

    /// <summary>True when the rows were measured, so the block can be split between modifiers.</summary>
    public bool CanSplit => Modifiers is { Count: > 1 } && Modifiers.Count == ModifierCount;

    public double ContHead => ContinuationHead ?? Head;
}

/// <summary>Measured chrome + item blocks of one ticket.</summary>
public sealed class TicketMeasure
{
    /// <summary>Card top (outer margin included) down to the top of the item list: the header band.</summary>
    public double HeadChrome { get; init; }

    /// <summary>
    /// The same span on a CONTINUATION part. Skins that drop the band on parts 2..n (a slim
    /// "continued" strip instead - the owner, 2026-10-17: a repeated header "makes it look like 2
    /// different tickets") measure less here; NaN = same as <see cref="HeadChrome"/>.
    /// </summary>
    public double ContHeadChrome { get; init; } = double.NaN;

    /// <summary>The item list's own padding / border (list height minus its rows).</summary>
    public double ListChrome { get; init; }

    /// <summary>The BUMP footer as rendered (0 on a skin without a ticket footer).</summary>
    public double Footer { get; init; }

    /// <summary>Below the footer: grid margin, card border and outer margin.</summary>
    public double BottomChrome { get; init; }

    public IReadOnlyList<ItemMeasure> Items { get; init; } = [];

    /// <summary>Card height for these blocks, with or without the footer.</summary>
    public double CardHeight(double blocks, bool withFooter, bool continuation = false)
        => (continuation && !double.IsNaN(ContHeadChrome) ? ContHeadChrome : HeadChrome)
           + ListChrome + blocks + BottomChrome + (withFooter && !double.IsNaN(Footer) ? Footer : 0);

    /// <summary>
    /// Fold a fresh reading into what is already known. A reading only sees what is on screen
    /// right now: a footer that is hidden (the ticket is split and this is not its last part) is
    /// NaN, a dish whose rows were not measured individually has no <see cref="ItemMeasure.Modifiers"/>,
    /// and a "(cont.)" head exists only while the dish is cut. Those keep their last known value;
    /// everything the reading did measure wins.
    /// </summary>
    public static TicketMeasure Merge(TicketMeasure old, TicketMeasure reading)
    {
        if (old.Items.Count != reading.Items.Count) return reading;
        var items = new List<ItemMeasure>(reading.Items.Count);
        for (int i = 0; i < reading.Items.Count; i++)
        {
            var o = old.Items[i];
            var r = reading.Items[i];
            if (o.ModifierCount != r.ModifierCount) { items.Add(r); continue; }
            // Same block, measured whole this time: keep the finer row-by-row reading.
            var keepRows = r.Modifiers is null && o.Modifiers is not null
                           && Math.Abs(r.Head - o.Block) < TicketSplitter.Epsilon;
            items.Add(new ItemMeasure
            {
                Head = keepRows ? o.Head : r.Head,
                Modifiers = keepRows ? o.Modifiers : r.Modifiers,
                ModifierCount = r.ModifierCount,
                ContinuationHead = r.ContinuationHead ?? o.ContinuationHead,
            });
        }
        return new TicketMeasure
        {
            HeadChrome = double.IsNaN(reading.HeadChrome) ? old.HeadChrome : reading.HeadChrome,
            ContHeadChrome = double.IsNaN(reading.ContHeadChrome) ? old.ContHeadChrome : reading.ContHeadChrome,
            ListChrome = double.IsNaN(reading.ListChrome) ? old.ListChrome : reading.ListChrome,
            Footer = double.IsNaN(reading.Footer) ? old.Footer : reading.Footer,
            BottomChrome = double.IsNaN(reading.BottomChrome) ? old.BottomChrome : reading.BottomChrome,
            Items = items,
        };
    }
}

/// <summary>
/// One run of a ticket inside a part: item <see cref="ItemIndex"/> with modifiers
/// [<see cref="ModifierStart"/>, +<see cref="ModifierCount"/>). A whole dish is
/// (i, 0, all, false); a dish too tall for one card is cut between modifier rows and every piece
/// after the first is a continuation, which repeats the dish name with "(cont.)".
/// </summary>
public readonly record struct TicketSegment(int ItemIndex, int ModifierStart, int ModifierCount, bool IsContinuation);

/// <summary>One card's worth of a ticket. Only the last part carries the BUMP footer.</summary>
public sealed record TicketPart(IReadOnlyList<TicketSegment> Segments, bool IsLast)
{
    public string Signature => string.Join(",", Segments.Select(s =>
        $"{s.ItemIndex}.{s.ModifierStart}.{s.ModifierCount}{(s.IsContinuation ? "c" : "")}"));
}

public static class TicketSplitter
{
    /// <summary>Tolerance for "fits", so sub-pixel measuring noise cannot flip a decision.</summary>
    public const double Epsilon = 0.5;

    /// <summary>The one-part plan: every dish whole, footer on.</summary>
    public static IReadOnlyList<TicketPart> Whole(IReadOnlyList<int> modifierCounts)
        => [new TicketPart(modifierCounts.Select((n, i) => new TicketSegment(i, 0, n, false)).ToList(), true)];

    /// <summary>
    /// Split a ticket into parts that each fit <paramref name="available"/> (the pane height a card
    /// may occupy, outer margin included). Rules, in order:
    /// <list type="number">
    /// <item>It fits whole: one part, footer on.</item>
    /// <item>Cut only BETWEEN dish blocks - a dish and its modifiers stay together.</item>
    /// <item>A single dish taller than a card is cut between its modifier rows; each later piece
    ///       repeats the dish name with "(cont.)".</item>
    /// <item>Only the last part has the BUMP footer, so it is the only part whose budget pays for
    ///       it; the earlier parts end flush. The last part is never empty.</item>
    /// </list>
    /// A block that cannot be cut (no modifier rows measured, or a name alone taller than a card)
    /// takes a part of its own and may still clip - the only case that does.
    /// </summary>
    public static IReadOnlyList<TicketPart> Split(TicketMeasure m, double available)
    {
        var items = m.Items;
        if (items.Count == 0) return [new TicketPart([], true)];

        var total = items.Sum(i => i.Block);
        if (m.CardHeight(total, withFooter: true) <= available + Epsilon)
            return Whole(items.Select(i => i.ModifierCount).ToList());

        // The first part carries the band; parts 2..n may carry a slimmer strip (ContHeadChrome).
        var budgetMid  = available - m.CardHeight(0, withFooter: false);   // a part without the footer
        var budgetLast = available - m.CardHeight(0, withFooter: true);    // the last part, footer on
        var budgetMidCont  = available - m.CardHeight(0, withFooter: false, continuation: true);
        var budgetLastCont = available - m.CardHeight(0, withFooter: true,  continuation: true);
        if (budgetMid <= 0) return Whole(items.Select(i => i.ModifierCount).ToList());   // degenerate pane

        var parts = new List<TicketPart>();
        var cur = new List<TicketSegment>();
        double used = 0;

        int i = 0, modStart = 0;
        bool cont = false;

        double SegHeight(int item, int from, int count, bool isCont)
        {
            var it = items[item];
            if (it.Modifiers is null || !it.CanSplit) return it.Block;   // only ever whole
            double h = isCont ? it.ContHead : it.Head;
            for (int k = from; k < from + count; k++) h += it.Modifiers[k];
            return h;
        }

        double Rest(int item, int from, bool isCont)
        {
            double h = SegHeight(item, from, items[item].ModifierCount - from, isCont);
            for (int k = item + 1; k < items.Count; k++) h += items[k].Block;
            return h;
        }

        void Close(bool last)
        {
            parts.Add(new TicketPart(cur, last));
            cur = [];
            used = 0;
            budgetMid = budgetMidCont;      // every part after the first is a continuation part
            budgetLast = budgetLastCont;
        }

        while (i < items.Count)
        {
            var it = items[i];
            int remainingMods = it.ModifierCount - modStart;

            // Everything left fits under the footer: this is the last part.
            if (used + Rest(i, modStart, cont) <= budgetLast + Epsilon)
            {
                cur.Add(new TicketSegment(i, modStart, remainingMods, cont));
                for (int k = i + 1; k < items.Count; k++)
                    cur.Add(new TicketSegment(k, 0, items[k].ModifierCount, false));
                Close(last: true);
                return parts;
            }

            var h = SegHeight(i, modStart, remainingMods, cont);
            bool isLastItem = i == items.Count - 1;

            // The rest of this dish fits the current (non-final) part. Take it - unless it is the
            // very last dish, which must go to a part that can carry the footer.
            if (!isLastItem && used + h <= budgetMid + Epsilon)
            {
                cur.Add(new TicketSegment(i, modStart, remainingMods, cont));
                used += h;
                i++; modStart = 0; cont = false;
                continue;
            }

            // Does not fit here, but the part already holds something: start the next part.
            if (cur.Count > 0)
            {
                Close(last: false);
                continue;
            }

            // Alone on a part and still too tall (or the last dish, too tall for the footer part):
            // cut between modifier rows.
            if (!it.CanSplit || remainingMods <= 1)
            {
                // Cannot cut. Give it the part to itself; if it is the last dish it IS the last part.
                cur.Add(new TicketSegment(i, modStart, remainingMods, cont));
                if (isLastItem) { Close(last: true); return parts; }
                Close(last: false);
                i++; modStart = 0; cont = false;
                continue;
            }

            double head = cont ? it.ContHead : it.Head;
            double acc = head;
            int take = 0;
            // Leave at least one row for the next piece (otherwise a last dish could leave an
            // empty footer-only part), and always take at least one row so the loop advances.
            int maxTake = remainingMods - 1;
            while (take < maxTake && acc + it.Modifiers![modStart + take] <= budgetMid + Epsilon)
            {
                acc += it.Modifiers[modStart + take];
                take++;
            }
            if (take == 0) take = 1;
            cur.Add(new TicketSegment(i, modStart, take, cont));
            Close(last: false);
            modStart += take;
            cont = true;
        }

        // Unreachable in practice (the loop returns on the last dish); keep a valid plan anyway.
        if (cur.Count > 0) Close(last: true);
        else if (parts.Count > 0) parts[^1] = parts[^1] with { IsLast = true };
        return parts;
    }

    /// <summary>The predicted card height of one part; <paramref name="partIndex"/> 0 is the part with the band.</summary>
    public static double PartHeight(TicketMeasure m, TicketPart part, int partIndex = 0)
    {
        double blocks = 0;
        foreach (var s in part.Segments)
        {
            if (s.ItemIndex >= m.Items.Count) continue;
            var it = m.Items[s.ItemIndex];
            if (it.Modifiers is null || !it.CanSplit || (s.ModifierStart == 0 && s.ModifierCount == it.ModifierCount && !s.IsContinuation))
            {
                blocks += it.Block;
                continue;
            }
            blocks += s.IsContinuation ? it.ContHead : it.Head;
            for (int k = s.ModifierStart; k < s.ModifierStart + s.ModifierCount && k < it.Modifiers.Count; k++)
                blocks += it.Modifiers[k];
        }
        return m.CardHeight(blocks, part.IsLast, continuation: partIndex > 0);
    }
}

/// <summary>One slot on the board: a ticket part, or an invisible spacer that pushes the next ticket to a new page.</summary>
public readonly record struct BoardSlot(int Ticket, int Part, int PartCount, double Height, bool IsSpacer)
{
    public static BoardSlot Spacer(double height) => new(-1, -1, 0, height, true);
}

/// <summary>
/// Where the parts land, and the keep-together rule: when a split ticket fits on one page but
/// would straddle a page boundary, spacers push it to start on the next page.
///
/// COLUMN flow (the default; sideways paging): the vertical WrapPanel is simulated exactly -
/// a card goes under the previous one when it fits the column, else it starts the next column.
/// A page is <c>slotsPerPage</c> columns (the whole cards that fit the width). A spacer is one
/// slot wide and a whole column tall, so each spacer ends the column it lands in.
/// ROW flow (board scrolls down): every card is one slot, a page is one row of
/// <c>slotsPerPage</c> slots, and a spacer is an empty slot.
/// </summary>
public static class BoardPagePlanner
{
    private const double Fit = 0.01;

    private struct Cursor
    {
        public int Column;
        public double Used;
        public int Slot;
    }

    public static IReadOnlyList<BoardSlot> Place(IReadOnlyList<IReadOnlyList<double>> ticketPartHeights,
        double paneHeight, int slotsPerPage, bool columnFlow)
    {
        var slots = new List<BoardSlot>();
        var c = new Cursor();
        slotsPerPage = Math.Max(1, slotsPerPage);

        for (int t = 0; t < ticketPartHeights.Count; t++)
        {
            var parts = ticketPartHeights[t];
            int k = parts.Count;

            if (k > 1 && k <= slotsPerPage && paneHeight > 0)
            {
                // Spacers until the whole ticket lands on one page (bounded: at most a page of them).
                for (int guard = 0; guard < slotsPerPage; guard++)
                {
                    var (first, last) = Span(c, parts, paneHeight, columnFlow);
                    if (first / slotsPerPage == last / slotsPerPage) break;
                    var spacer = columnFlow ? paneHeight : 0;
                    Advance(ref c, spacer, paneHeight, columnFlow);
                    slots.Add(BoardSlot.Spacer(spacer));
                }
            }

            for (int p = 0; p < k; p++)
            {
                Advance(ref c, parts[p], paneHeight, columnFlow);
                slots.Add(new BoardSlot(t, p, k, parts[p], false));
            }
        }
        return slots;
    }

    /// <summary>The page index (column / row) each slot lands in, for tests and the harness.</summary>
    public static IReadOnlyList<int> Positions(IReadOnlyList<BoardSlot> slots, double paneHeight, bool columnFlow)
    {
        var c = new Cursor();
        var result = new List<int>(slots.Count);
        foreach (var s in slots) result.Add(Advance(ref c, s.Height, paneHeight, columnFlow));
        return result;
    }

    private static (int First, int Last) Span(Cursor c, IReadOnlyList<double> parts, double paneHeight, bool columnFlow)
    {
        int first = -1, last = -1;
        foreach (var h in parts)
        {
            var at = Advance(ref c, h, paneHeight, columnFlow);
            if (first < 0) first = at;
            last = at;
        }
        return (first, last);
    }

    /// <summary>Place one card; returns its column (column flow) or slot index (row flow).</summary>
    private static int Advance(ref Cursor c, double height, double paneHeight, bool columnFlow)
    {
        if (!columnFlow) return c.Slot++;
        if (c.Used > 0 && c.Used + height > paneHeight + Fit)
        {
            c.Column++;
            c.Used = 0;
        }
        c.Used += height;
        return c.Column;
    }
}
