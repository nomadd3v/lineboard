using System.Collections.ObjectModel;
using System.Linq;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LineBoard.Core.Enums;
using LineBoard.Core.Layout;
using LineBoard.Core.Licensing;
using LineBoard.Core.Models;
using LineBoard.Core.Services;
using LineBoard.Core.Settings;
using LineBoard.Core.ViewModels;

namespace LineBoard.UI.ViewModels;

// Rebuild of the board when orders change outside its own commands, and the carry-over measure -> plan loop.
public partial class KdsViewModel
{
    // ── Changes that arrive from outside this board's own commands ──────────
    // The per-second tick only rebuilds when the set of ids/statuses moves, so an item tap made
    // somewhere else (a browser board through the relay, or the relay mirror on the browser
    // side) would sit unseen. These are called on the UI thread by whoever saw the change.

    /// <summary>Reconcile the board against the order service now.</summary>
    public void RefreshBoard() => RefreshOrders();

    /// <summary>Settings were replaced underneath the view-model (browser board mirror): re-read
    /// every setting-driven binding and re-apply skin, templates and key map.</summary>
    public void ApplyExternalSettings()
    {
        NotifySettingsChanged();
        SettingsApplied?.Invoke();
    }

    /// <summary>Re-read the licence now instead of waiting for the once-a-minute check.</summary>
    public void RefreshLicense() => UpdateLicense();

    /// <summary>Re-read the listener / connection fault banner now.</summary>
    public void RefreshHealth() => UpdateListenerHealth();

    private void RebuildFrom(IReadOnlyList<KdsOrder> active)
    {
        var _rebuildSw = System.Diagnostics.Stopwatch.StartNew();
        ActiveOrderCount = active.Count;

        // Orders can leave the board without passing through a UI command (the auto-bump sweep,
        // a ticket-complete print), and each of those used to leave its scroll offset behind
        // forever. Prune against the live set instead of trusting every caller to remember.
        if (_scrollOffsets.Count > active.Count)
        {
            var live = new HashSet<Guid>(active.Select(o => o.Id));
            foreach (var stale in _scrollOffsets.Keys.Where(k => !live.Contains(k)).ToList())
                _scrollOffsets.Remove(stale);
        }

        var selIdx = IndexOf(active, _selectedOrderId);
        if (selIdx < 0 && active.Count > 0)
        {
            selIdx             = 0;
            _selectedOrderId   = active[0].Id;
            _selectedItemIndex = -1;
        }
        else if (active.Count == 0)
        {
            _selectedOrderId   = null;
            _selectedItemIndex = -1;
        }

        var s = _settingsService.Current;

        // Stable numbering by arrival (CreatedAt). MARKING an order in-progress keeps it
        // in the active set, so its number — and every other card's number — is unchanged;
        // the card just moves to the frozen pane. Only BUMPING removes an order, which
        // compacts the numbers (the queue refactors). This is the "marking is an override"
        // behaviour the user asked for.
        var byArrival = active.OrderBy(o => o.CreatedAt).ToList();
        var number = new Dictionary<Guid, int>(byArrival.Count);
        for (var i = 0; i < byArrival.Count; i++)
            number[byArrival[i].Id] = i + 1;
        int total = byArrival.Count;

        // Reconcile the frozen pane first: a card marked in-progress is CREATED there and then
        // dropped from the queue, so it's never a member of both collections at once. Each pane's
        // cards come from PlanPanes: one card per ticket, or - LONG TICKETS: CARRY OVER - one card
        // per PART of a ticket too tall for the pane, plus page spacers.
        long tPlan0 = _rebuildSw.ElapsedMilliseconds;
        var (pinnedPlans, queuePlans, hidden) = PlanPanes(active);
        long tPlan = _rebuildSw.ElapsedMilliseconds - tPlan0;
        var pinNow = pinnedPlans;
        var admitNow = queuePlans;
        if (RenderBudget.AdmitPerPass > 0)
        {
            // Low-end heads: build at most N new cards per pane in this pass; the rest arrive on
            // idle passes (a ticket marked in-progress moves panes, i.e. is a new card over there).
            bool deferQ, deferP;
            (pinNow, deferP) = CarryOverPlanner.StaggerAdmissions(pinnedPlans,
                new HashSet<string>(PinnedOrders.Select(c => c.CardKey)), RenderBudget.AdmitPerPass,
                MustBuildKeys(pinnedPlans, _selectedOrderId, _selectedItemIndex));
            (admitNow, deferQ) = CarryOverPlanner.StaggerAdmissions(queuePlans,
                new HashSet<string>(Orders.Select(c => c.CardKey)), RenderBudget.AdmitPerPass,
                MustBuildKeys(queuePlans, _selectedOrderId, _selectedItemIndex));
            if ((deferQ || deferP) && !_admitPending)
            {
                _admitPending = true;
                Dispatcher.UIThread.Post(() => { _admitPending = false; RefreshOrders(); }, DispatcherPriority.Background);
            }
        }
        long tRec0 = _rebuildSw.ElapsedMilliseconds;
        CardReconciler.ResetTicks();
        CardReconciler.ReconcileCards(PinnedOrders, pinNow, _selectedOrderId, _selectedItemIndex,
            _scrollOffsets, number, total, s);
        CardReconciler.ReconcileCards(Orders, admitNow, _selectedOrderId, _selectedItemIndex,
            _scrollOffsets, number, total, s);
        long tRec = _rebuildSw.ElapsedMilliseconds - tRec0;
        if (RenderBudget.DeferTeardown && !_purgePending
            && (Orders.Any(c => c.IsRetired) || PinnedOrders.Any(c => c.IsRetired)))
        {
            _purgePending = true;
            Dispatcher.UIThread.Post(PurgeRetired, DispatcherPriority.Background);
        }
        HiddenOrderCount = hidden;
        _carryPlanSignature = PlanSignature(pinnedPlans, queuePlans);

        // Measurements of tickets that left the board are dead weight.
        if (_carryMeasures.Count > active.Count)
        {
            var liveIds = new HashSet<Guid>(active.Select(o => o.Id));
            foreach (var gone in _carryMeasures.Keys.Where(k => !liveIds.Contains(k)).ToList())
                _carryMeasures.Remove(gone);
        }

        if (ShowTrash)
        {
            var deleted = _orderService.GetDeletedOrders();
            DeletedOrders.Clear();
            foreach (var o in deleted.OrderByDescending(o => o.CreatedAt))
                DeletedOrders.Add(new OrderCardViewModel(o,
                    warningMinutes: s.WarningMinutes, overdueMinutes: s.OverdueMinutes));
        }

        // The compact bottom rail always displays All Day counts. Keeping this collection
        // live is cheap and avoids a decorative control that depends on keyboard-only state.
        long tDay0 = _rebuildSw.ElapsedMilliseconds;
        RefreshAllDay();
        long tDay = _rebuildSw.ElapsedMilliseconds - tDay0;

        OnPropertyChanged(nameof(OpenOrderCount));
        OnPropertyChanged(nameof(IsBoardEmpty));
        if (IsBoardEmpty)
        {
            OnPropertyChanged(nameof(WallClockDisplay));
            OnPropertyChanged(nameof(WallDateDisplay));
        }

        _lastSignature = Signature(active);

        _rebuildSw.Stop();
        if (_rebuildSw.ElapsedMilliseconds > 50)
            DiagnosticsLog.Info("perf", $"RebuildFrom {_rebuildSw.ElapsedMilliseconds}ms rendered={Orders.Count + PinnedOrders.Count} active={active.Count} managedMB={GC.GetTotalMemory(false) / 1048576} plan={tPlan} reconcile={tRec} (insert={CardReconciler.Ms(CardReconciler.InsertTicks):0} move={CardReconciler.Ms(CardReconciler.MoveTicks):0} sync={CardReconciler.Ms(CardReconciler.SyncTicks):0}) allday={tDay}");
            BoardRebuilt?.Invoke();
    }

    /// <summary>
    /// Which tickets each pane shows, as cards. Sticky split ON: active is In-Progress-first, then
    /// arrival (see OrderService), so the Where()s preserve arrival order within each pane; nav
    /// order == display order. OFF: ONE scrolling list (Rush-first, then arrival — same as
    /// DisplayOrder so nav stays in sync); marking a card only highlights it in place. Each pane is
    /// capped (see MaxQueueCards / MaxPinnedCards); the overflow is reported as hidden.
    /// </summary>
    private (IReadOnlyList<CardPlan> Pinned, IReadOnlyList<CardPlan> Queue, int Hidden) PlanPanes(IReadOnlyList<KdsOrder> active)
    {
        List<KdsOrder> pinned, queue;
        if (SplitOn && IsCompactNarrow)
        {
            // Phone portrait has no room for a side pane: in-progress tickets lead the one column.
            pinned = [];
            queue  = active.Where(o => o.Status == OrderStatus.InProgress)
                           .Concat(active.Where(o => o.Status == OrderStatus.New)).ToList();
        }
        else if (SplitOn)
        {
            pinned = active.Where(o => o.Status == OrderStatus.InProgress).ToList();
            queue  = active.Where(o => o.Status == OrderStatus.New).ToList();
        }
        else
        {
            pinned = [];
            queue  = DisplayOrder(active);
        }
        int hidden = Math.Max(0, pinned.Count - MaxPinnedCards) + Math.Max(0, queue.Count - MaxQueueCards);
        if (pinned.Count > MaxPinnedCards) pinned = pinned.Take(MaxPinnedCards).ToList();
        if (queue.Count > MaxQueueCards)   queue  = queue.Take(MaxQueueCards).ToList();
        // The pinned pane is one horizontal strip with no pages, so it never needs spacers.
        var queuePlans = PlanCards(queue, _queueGeometry, keepTogether: CarryOverPlanner.KeepSplitTicketsTogether);
        if (LineBoard.Core.Layout.RenderBudget.Pages is { } pages && _queueGeometry is { IsKnown: true, SlotsPerPage: > 0 and < int.MaxValue } g)
        {
            int maxCards = Math.Max(4, (int)Math.Ceiling(g.SlotsPerPage * pages * 2));
            var (capped, dropped) = CarryOverPlanner.CapCards(queuePlans, maxCards, _selectedOrderId);
            queuePlans = capped;
            hidden += dropped;
        }
        return (PlanCards(pinned, _pinnedGeometry, keepTogether: false), queuePlans, hidden);
    }

    /// <summary>
    /// LEVER C: the view's TextLayout pre-measure for a ticket no card has rendered yet (lean cards
    /// only; null = not available). The result enters the cache like a reading and is merged over
    /// by the real walk later.
    /// </summary>
    public Func<KdsOrder, TicketMeasure?>? PreMeasure { get; set; }
    public string CarryEpoch => _carryEpoch;
    public int PreMeasured { get; private set; }

    private IReadOnlyList<CardPlan> PlanCards(IReadOnlyList<KdsOrder> orders, BoardGeometry geometry, bool keepTogether)
    {
        if (!IsCarryOver) return orders.Select(CardPlan.Whole).ToList();
        if (PreMeasure is { } pre && geometry.IsKnown)
            foreach (var o in orders)
                if (!_carryMeasures.ContainsKey(o.Id) && pre(o) is { } m)
                {
                    _carryMeasures[o.Id] = m; PreMeasured++;
                    DiagnosticsLog.Info("perf", $"premeasure {o.Id.ToString("N")[..6]} lines={m.Items.Count} blocks={m.Items.Sum(i => i.Block):0}");
                }
        return CarryOverPlanner.Plan(orders, _carryMeasures, geometry, keepTogether);
    }

    private static string PlanSignature(IReadOnlyList<CardPlan> pinned, IReadOnlyList<CardPlan> queue)
        => CarryOverPlanner.Signature(pinned) + "||" + CarryOverPlanner.Signature(queue);

    // ── Long tickets carry over: the measure -> plan loop ───────────────────────────────────
    // The view measures what it actually rendered (MainView.MeasureCarryOver) and reports it here.
    // The plan is a pure function of these numbers (CarryOverPlanner), so the board re-plans only
    // when the plan's signature moves - a new ticket measured, a width / text-size change - and a
    // second report of the same numbers is free.
    private readonly Dictionary<Guid, TicketMeasure> _carryMeasures = new();
    private string _carryEpoch = "";
    private BoardGeometry _queueGeometry;
    private BoardGeometry _pinnedGeometry;
    private string _carryPlanSignature = "";
    private bool _admitPending;
    private bool _purgePending;

    // LEVER B: one retired card's teardown per idle pass, re-posted while any remain.
    private void PurgeRetired()
    {
        _purgePending = false;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        bool more = CardReconciler.PurgeRetired(Orders) | CardReconciler.PurgeRetired(PinnedOrders);
        if (sw.ElapsedMilliseconds >= 20) DiagnosticsLog.Info("perf", $"purge retired {sw.ElapsedMilliseconds}ms");
        if (more && !_purgePending)
        {
            _purgePending = true;
            Dispatcher.UIThread.Post(PurgeRetired, DispatcherPriority.Background);
        }
    }

    /// <summary>The cards a staggered pass may never defer: the selection's first part (it carries
    /// the highlight the operator just moved) and the part showing the selected item.</summary>
    private static HashSet<string>? MustBuildKeys(IReadOnlyList<CardPlan> plans, Guid? selectedId, int selectedItem)
    {
        if (selectedId is not { } id) return null;
        var keys = new HashSet<string> { CardPlan.KeyFor(id, 0) };
        if (selectedItem >= 0)
            foreach (var plan in plans)
                if (!plan.IsSpacer && plan.Order!.Id == id && plan.Part is { } part
                    && part.Segments.Any(seg => seg.ItemIndex == selectedItem))
                    keys.Add(plan.Key);
        return keys;
    }

    /// <summary>The plan the board currently renders (for the render harness's settle loop).</summary>
    public string CarryPlanSignature => _carryPlanSignature;

    /// <summary>How many times a measurement changed the carry-over plan (diagnostics / render harness).</summary>
    public int CarryReplans { get; private set; }

    /// <summary>
    /// Fresh measurements from the view. <paramref name="epoch"/> names everything a measurement
    /// depends on (skin, card width, text sizes, zoom, flow); a new epoch discards the cache.
    /// Returns true when the plan changed and the board was re-reconciled.
    /// </summary>
    public bool ReportCarryMeasurements(string epoch, BoardGeometry queue, BoardGeometry pinned,
        IReadOnlyDictionary<Guid, TicketMeasure> readings)
    {
        if (!IsCarryOver) return false;
        if (epoch != _carryEpoch)
        {
            _carryMeasures.Clear();
            _carryEpoch = epoch;
        }
        foreach (var (id, reading) in readings)
        {
            if (_carryMeasures.TryGetValue(id, out var old))
            {
                double ob = old.Items.Sum(i => i.Block), nb = reading.Items.Sum(i => i.Block);
                if (Math.Abs(ob - nb) >= 1)
                    DiagnosticsLog.Info("perf", $"remeasure {id.ToString("N")[..6]} blocks {ob:0} -> {nb:0}");
                _carryMeasures[id] = TicketMeasure.Merge(old, reading);
            }
            else _carryMeasures[id] = reading;
        }
        _queueGeometry = queue;
        _pinnedGeometry = pinned;

        var (pinnedPlans, queuePlans, _) = PlanPanes(_orderService.GetActiveOrders());
        if (PlanSignature(pinnedPlans, queuePlans) == _carryPlanSignature) return false;
        CarryReplans++;
        RefreshOrders();
        return true;
    }

    private void RefreshAllDay()
    {
        var items = _orderService.GetAllDayItems();
        AllDayItems.Clear();
        foreach (var (name, count) in items)
            AllDayItems.Add(new AllDayItemViewModel(name, count));
        OnPropertyChanged(nameof(AllDaySummaryItems));
    }

    private static int IndexOf(IReadOnlyList<KdsOrder> orders, Guid? id)
    {
        if (id is null) return -1;
        for (var i = 0; i < orders.Count; i++)
            if (orders[i].Id == id) return i;
        return -1;
    }

    // The rendered card VM for an order (scrolling queue or frozen pane), or null if it isn't
    // currently rendered. Used for in-place updates so a single-card interaction doesn't rebuild all.
    private OrderCardViewModel? FindCard(Guid id) => FindCards(id).FirstOrDefault();

    // Every card an order renders as: one, or each part of a carried-over ticket.
    private IEnumerable<OrderCardViewModel> FindCards(Guid id)
        => CardReconciler.PartsOf(Orders, id).Concat(CardReconciler.PartsOf(PinnedOrders, id));
}
