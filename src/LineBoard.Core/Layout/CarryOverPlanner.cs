using LineBoard.Core.Models;
using LineBoard.Core.ViewModels;

namespace LineBoard.Core.Layout;

/// <summary>The measured board geometry the plan is made against.</summary>
public readonly record struct BoardGeometry(double PaneHeight, double SlotWidth, int SlotsPerPage, bool ColumnFlow)
{
    public bool IsKnown => PaneHeight > 0 && SlotWidth > 0;
}

/// <summary>
/// Turns a pane's tickets into the cards it should render under LONG TICKETS: CARRY OVER -
/// each ticket split by <see cref="TicketSplitter"/> against the pane height, then placed by
/// <see cref="BoardPagePlanner"/>. Pure: the same orders, measurements and geometry always give
/// the same plan.
/// </summary>
public static class CarryOverPlanner
{
    /// <summary>
    /// Keep a split ticket on one page by pushing it to the next page with empty spacer slots.
    /// OFF (the owner, 2026-10-05: "ALLOW CROSSING"): a split ticket may cross a page boundary, so
    /// there are no empty slots and the most tickets fit per page. A part that lands on the next
    /// page still reads CONT'D n/N, and every part still acts on the whole ticket. The spacer
    /// machinery stays (and is tested) in case this is ever turned back on; no setting.
    /// </summary>
    public const bool KeepSplitTicketsTogether = false;

    public static IReadOnlyList<CardPlan> Plan(IReadOnlyList<KdsOrder> orders,
        IReadOnlyDictionary<Guid, TicketMeasure> measures, BoardGeometry geometry,
        bool keepTogether = KeepSplitTicketsTogether)
    {
        if (!geometry.IsKnown) return orders.Select(CardPlan.Whole).ToList();

        var partsPerTicket = new List<IReadOnlyList<TicketPart>>(orders.Count);
        var heights = new List<IReadOnlyList<double>>(orders.Count);
        foreach (var order in orders)
        {
            if (measures.TryGetValue(order.Id, out var m) && Matches(m, order))
            {
                var parts = TicketSplitter.Split(m, geometry.PaneHeight);
                partsPerTicket.Add(parts);
                heights.Add(parts.Select((p, k) => TicketSplitter.PartHeight(m, p, k)).ToList());
            }
            else
            {
                // Not measured yet (just arrived) or its lines changed: one card until the view
                // reports its real heights on the next layout pass.
                partsPerTicket.Add(TicketSplitter.Whole(order.Items.Select(i => i.ModifierList.Length).ToList()));
                heights.Add([0]);
            }
        }

        var slots = keepTogether
            ? BoardPagePlanner.Place(heights, geometry.PaneHeight, geometry.SlotsPerPage, geometry.ColumnFlow)
            : BoardPagePlanner.Place(heights, geometry.PaneHeight, int.MaxValue, geometry.ColumnFlow);

        var plans = new List<CardPlan>(slots.Count);
        int spacer = 0;
        foreach (var slot in slots)
        {
            if (slot.IsSpacer)
            {
                // Keyed by the ticket it pushes, so a stable board keeps the same spacer cards.
                int next = NextTicket(slots, plans.Count);
                var key = next >= 0 ? $"spacer:{orders[next].Id:N}:{spacer++}" : $"spacer:end:{spacer++}";
                plans.Add(CardPlan.Spacer(key, geometry.SlotWidth, slot.Height));
                continue;
            }
            spacer = 0;
            var order = orders[slot.Ticket];
            plans.Add(CardPlan.ForPart(order, partsPerTicket[slot.Ticket][slot.Part], slot.Part, slot.PartCount));
        }
        return plans;
    }

    /// <summary>A plan fingerprint: re-plan only when this moves.</summary>
    public static string Signature(IReadOnlyList<CardPlan> plans)
        => string.Join("|", plans.Select(p => p.IsSpacer
            ? $"{p.Key}:{p.SpacerWidth:0}x{p.SpacerHeight:0}"
            : $"{p.Key}/{p.PartCount}:{p.Part?.Signature}"));

    /// <summary>
    /// Cap a pane's plan at about <paramref name="maxCards"/> cards, whole tickets only (a part never
    /// renders without its siblings). The window starts at the first ticket unless
    /// <paramref name="keepId"/> names a ticket further down: then it slides so that ticket is built
    /// (the D-pad can walk past the cap on a TV, and the board must follow the selection). Returns the
    /// kept plans with trailing spacers trimmed, plus how many distinct tickets were left unbuilt.
    /// </summary>
    public static (IReadOnlyList<CardPlan> Plans, int DroppedTickets) CapCards(IReadOnlyList<CardPlan> plans, int maxCards, Guid? keepId = null)
    {
        if (maxCards <= 0 || plans.Count <= maxCards) return (plans, 0);
        // One run per ticket: the spacers that push it, then its parts.
        var runs = new List<(int Start, int End, Guid Id)>();
        int i = 0;
        while (i < plans.Count)
        {
            int end = i;
            while (end < plans.Count && plans[end].IsSpacer) end++;
            if (end >= plans.Count) break;
            var id = plans[end].Order!.Id;
            while (end < plans.Count && !plans[end].IsSpacer && plans[end].Order!.Id == id) end++;
            runs.Add((i, end, id));
            i = end;
        }
        int first = 0, last = -1, count = 0;
        int keep = keepId is { } kid ? runs.FindIndex(r => r.Id == kid) : -1;
        if (keep > 0)
        {
            // Grow backwards from the selected ticket, then forwards: the selection is always built.
            last = keep; count = runs[keep].End - runs[keep].Start; first = keep;
            while (first > 0 && count + (runs[first - 1].End - runs[first - 1].Start) <= maxCards)
            { first--; count += runs[first].End - runs[first].Start; }
        }
        while (last + 1 < runs.Count && (last < 0 || count + (runs[last + 1].End - runs[last + 1].Start) <= maxCards))
        { last++; count += runs[last].End - runs[last].Start; }
        var kept = new List<CardPlan>(count);
        for (int r = first; r <= last; r++)
            for (int k = runs[r].Start; k < runs[r].End; k++) kept.Add(plans[k]);
        while (kept.Count > 0 && kept[0].IsSpacer) kept.RemoveAt(0);
        while (kept.Count > 0 && kept[^1].IsSpacer) kept.RemoveAt(kept.Count - 1);
        return (kept, runs.Count - (last - first + 1));
    }

    /// <summary>
    /// Low-end heads (Fire TV, 2026-10-16): building a card - template + first measure - costs
    /// ~3-5 ms per control, so a bump that admits a 4-part ticket into the render window spent
    /// 0.6-1.3 s inside the bump's own layout pass. Admit at most <paramref name="maxNew"/>
    /// not-yet-rendered cards per pass (board order; spacers are free and always kept; the
    /// <paramref name="mustBuild"/> keys - the selection's first part and the part holding the
    /// selected item - are always built, but NOT every part of the selected ticket: a 9-part
    /// ticket at the front of the queue was exactly the 0.8 s pass) and report whether more are
    /// waiting so the caller can admit the rest on idle passes, one at a time.
    /// </summary>
    public static (IReadOnlyList<CardPlan> Plans, bool Deferred) StaggerAdmissions(
        IReadOnlyList<CardPlan> plans, ISet<string> renderedKeys, int maxNew, ISet<string>? mustBuild = null)
    {
        if (maxNew < 0) maxNew = 0;
        int admitted = 0;
        List<CardPlan>? kept = null;
        for (int i = 0; i < plans.Count; i++)
        {
            var plan = plans[i];
            bool keep = plan.IsSpacer || renderedKeys.Contains(plan.Key) || (mustBuild?.Contains(plan.Key) ?? false);
            if (!keep && admitted < maxNew) { keep = true; admitted++; }
            if (keep) kept?.Add(plan);
            else kept ??= new List<CardPlan>(plans.Take(i));
        }
        return kept is null ? (plans, false) : (kept, true);
    }

    /// <summary>True when a measurement still describes this order (same lines, same modifier counts).</summary>
    public static bool Matches(TicketMeasure m, KdsOrder order)
    {
        if (m.Items.Count != order.Items.Count) return false;
        for (int i = 0; i < order.Items.Count; i++)
            if (m.Items[i].ModifierCount != order.Items[i].ModifierList.Length) return false;
        return true;
    }

    private static int NextTicket(IReadOnlyList<BoardSlot> slots, int from)
    {
        for (int i = from; i < slots.Count; i++)
            if (!slots[i].IsSpacer) return slots[i].Ticket;
        return -1;
    }
}
