using System.Collections.ObjectModel;
using LineBoard.Core.Layout;
using LineBoard.Core.Models;
using LineBoard.Core.Services;
using LineBoard.Core.Settings;

namespace LineBoard.Core.ViewModels;

/// <summary>
/// One card the pane should show: a part of a ticket (the whole ticket when it is not split), or
/// a spacer slot. <see cref="Key"/> is what a rendered card is matched on across reconciles.
/// </summary>
public readonly record struct CardPlan(KdsOrder? Order, TicketPart? Part, int PartIndex, int PartCount,
    string Key, double SpacerWidth = 0, double SpacerHeight = 0)
{
    public bool IsSpacer => Order is null;

    /// <summary>The whole ticket on one card (no carry-over).</summary>
    public static CardPlan Whole(KdsOrder order) => new(order, null, 0, 1, KeyFor(order.Id, 0));

    public static CardPlan ForPart(KdsOrder order, TicketPart? part, int index, int count)
        => new(order, count > 1 ? part : null, index, count, KeyFor(order.Id, index));

    public static CardPlan Spacer(string key, double width, double height)
        => new(null, null, 0, 0, key, width, height);

    public static string KeyFor(Guid orderId, int partIndex) => $"{orderId:N}#{partIndex}";
}

/// <summary>
/// The incremental card-pane reconcile — the core of the arrival-wedge fix, extracted here (Avalonia-
/// free) so the invariants the perf win rests on are unit-testable, not just "verified by reading".
///
/// Mirrors low-end tablet's per-card retained-view model: a ticket owns its card for life; an arrival adds
/// ONE card, a bump removes ONE, and everything else mutates in place via <see cref="OrderCardViewModel.SyncFrom"/>.
/// This replaced a Clear()+recreate-all rebuild that cost 50-138ms and scaled with card count on the
/// Atom kiosk, stalling the UI thread every second under a ~1/sec arrival storm.
///
/// Long tickets carry over (2026-10-05): a ticket may render as several PART cards, so cards are
/// matched on <see cref="OrderCardViewModel.CardKey"/> (order + part), not on the order id. Part 0
/// of a ticket keeps its card when the ticket splits or merges back, so its prods do not reset.
/// </summary>
public static class CardReconciler
{
    /// <summary>
    /// Reconcile <paramref name="target"/> to render exactly <paramref name="desired"/> (in order,
    /// capped at <paramref name="max"/>), one whole card per order, reusing the cards already
    /// present. Returns how many orders were left un-rendered beyond the cap (for a "+N more" indicator).
    /// </summary>
    public static int Reconcile(
        ObservableCollection<OrderCardViewModel> target,
        IReadOnlyList<KdsOrder> desired,
        Guid? selectedOrderId,
        int selectedItemIndex,
        IReadOnlyDictionary<Guid, int> scrollOffsets,
        IReadOnlyDictionary<Guid, int> number,
        int total,
        KdsSettings s,
        int max = int.MaxValue)
    {
        int renderCount = Math.Min(desired.Count, max);
        var plans = new List<CardPlan>(renderCount);
        for (int i = 0; i < renderCount; i++) plans.Add(CardPlan.Whole(desired[i]));
        ReconcileCards(target, plans, selectedOrderId, selectedItemIndex, scrollOffsets, number, total, s);
        return desired.Count - renderCount;
    }

    /// <summary>
    /// Reconcile <paramref name="target"/> to render exactly <paramref name="desired"/> cards in
    /// order - ticket parts and spacers - reusing every card whose key is already rendered.
    /// </summary>
    // PERF INSTRUMENTATION (2026-10-17, Fire TV lever B): where a reconcile spends its time.
    // Accumulated across the two panes of one rebuild; KdsViewModel reads and resets them.
    public static long InsertTicks, MoveTicks, SyncTicks;
    public static void ResetTicks() => InsertTicks = MoveTicks = SyncTicks = 0;
    public static double Ms(long ticks) => ticks * 1000.0 / System.Diagnostics.Stopwatch.Frequency;

    public static void ReconcileCards(
        ObservableCollection<OrderCardViewModel> target,
        IReadOnlyList<CardPlan> desired,
        Guid? selectedOrderId,
        int selectedItemIndex,
        IReadOnlyDictionary<Guid, int> scrollOffsets,
        IReadOnlyDictionary<Guid, int> number,
        int total,
        KdsSettings s)
    {
        // 1) Drop cards this pane no longer wants: bumped/deleted, moved to the other pane (mark
        //    in-progress), pushed past the render cap, or a part / spacer the plan no longer has.
        //    Reverse walk so RemoveAt indices stay valid. LEVER B (RenderBudget.DeferTeardown):
        //    retire the card in place instead - hidden now, removed by PurgeRetired on an idle pass.
        var keep = new HashSet<string>(desired.Count);
        foreach (var plan in desired) keep.Add(plan.Key);
        for (int i = target.Count - 1; i >= 0; i--)
        {
            if (keep.Contains(target[i].CardKey)) continue;
            if (RenderBudget.DeferTeardown) target[i].IsRetired = true;
            else target.RemoveAt(i);
        }

        // 2) Put each wanted card at its slot — reuse the one already rendered, move it if it drifted
        //    (rush jumped the queue), or create a single new card (arrival / cross-pane move / new
        //    part) — then sync per-rebuild state in place. Common case (no structural change)
        //    inserts/moves nothing. Live slots [0..i-1] are already locked to desired[0..i-1], so a
        //    found card is always past the slot and Move(cur, t) only shifts not-yet-placed elements.
        //    Retired cards (hidden) stay where they are and are skipped: `t` is the live slot's
        //    index in the collection. A key that comes back (recall) revives its retired card.
        int timerPop = s.TimerPopEnabled ? TicketProds.ClampTimerPopSeconds(s.TimerPopSeconds) : 0;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        int t = 0;
        for (int i = 0; i < desired.Count; i++, t++)
        {
            var plan = desired[i];
            while (t < target.Count && target[t].IsRetired && target[t].CardKey != plan.Key) t++;
            if (!(t < target.Count && target[t].CardKey == plan.Key))
            {
                long t0 = sw.ElapsedTicks;
                int cur = IndexOf(target, plan.Key);
                if (cur >= 0) { target.Move(cur, t); MoveTicks += sw.ElapsedTicks - t0; }              // already rendered, just reorder
                else { target.Insert(t, plan.IsSpacer
                    ? OrderCardViewModel.Spacer(plan.Key, plan.SpacerWidth, plan.SpacerHeight)
                    : new OrderCardViewModel(                   // new arrival, moved-in, or a new part
                        plan.Order!,
                        warningMinutes: s.WarningMinutes,
                        overdueMinutes: s.OverdueMinutes,
                        isTwoTouchBump: s.TwoTouchBump,
                        stationRole: s.StationRole,
                        requireAllItemsToBump: s.RequireAllItemsToBump,
                        timerPopSeconds: timerPop,
                        ageFlashEnabled: s.AgeFlashEnabled,
                        part: plan.Part, partIndex: plan.PartIndex, partCount: plan.PartCount)); InsertTicks += sw.ElapsedTicks - t0; }
            }

            long t1 = sw.ElapsedTicks;
            var card = target[t];
            card.IsRetired = false;
            if (plan.IsSpacer)
            {
                card.ResizeSpacer(plan.SpacerWidth, plan.SpacerHeight);
                continue;
            }

            var order = plan.Order!;
            card.ApplyPart(plan.Part, plan.PartIndex, plan.PartCount);
            bool sel = order.Id == selectedOrderId;
            card.SyncFrom(
                isSelected:        sel,
                scrollOffset:      scrollOffsets.TryGetValue(order.Id, out var off) ? off : 0,
                selectedItemIndex: sel ? selectedItemIndex : -1,
                cardNumber:        number.TryGetValue(order.Id, out var n) ? n : 0,
                totalCards:        total,
                warningMinutes:    s.WarningMinutes,
                overdueMinutes:    s.OverdueMinutes,
                isTwoTouchBump:    s.TwoTouchBump,
                stationRole:       s.StationRole,
                requireAllItemsToBump: s.RequireAllItemsToBump,
                timerPopSeconds:   timerPop,
                ageFlashEnabled:   s.AgeFlashEnabled);
            SyncTicks += sw.ElapsedTicks - t1;
        }
    }

    /// <summary>
    /// LEVER B: tear down ONE retired card (the expensive part of leaving the board), off the
    /// critical path. Returns true when more remain.
    /// </summary>
    public static bool PurgeRetired(ObservableCollection<OrderCardViewModel> target)
    {
        for (int i = target.Count - 1; i >= 0; i--)
        {
            if (!target[i].IsRetired) continue;
            target.RemoveAt(i);
            for (int j = i - 1; j >= 0; j--) if (target[j].IsRetired) return true;
            return false;
        }
        return false;
    }

    /// <summary>Every rendered card (every part) of one order in a pane.</summary>
    public static IEnumerable<OrderCardViewModel> PartsOf(IEnumerable<OrderCardViewModel> pane, Guid orderId)
        => pane.Where(c => !c.IsSpacer && !c.IsRetired && c.Id == orderId);

    /// <summary>How many distinct tickets a pane renders (parts, spacers and retired cards are not tickets).</summary>
    public static int TicketCount(IEnumerable<OrderCardViewModel> pane)
        => pane.Where(c => !c.IsSpacer && !c.IsRetired).Select(c => c.Id).Distinct().Count();

    private static int IndexOf(ObservableCollection<OrderCardViewModel> c, string key)
    {
        for (var i = 0; i < c.Count; i++)
            if (c[i].CardKey == key) return i;
        return -1;
    }
}
