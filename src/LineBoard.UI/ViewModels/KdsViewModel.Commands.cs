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

// Bump-bar, rail and touch commands, and card selection.
public partial class KdsViewModel
{
    // ── Bump bar entry point ─────────────────────────────────────────────────

    public void HandleAction(KdsAction action)
    {
        if (LicenseBlocked) return;   // display is locked (license expired past its grace window)

        // PERF INSTRUMENTATION (measurement build): time the WHOLE keypress. If a press is slow
        // AND a RebuildFrom line was logged for it, the rebuild is the cost; if it's slow with NO
        // rebuild line, the cost is in the in-place UpdateState/AllItems path. This discriminates
        // the wedge without guessing. Logged only when a press exceeds 50ms (real interactions are <5ms).
        var _perfSw = System.Diagnostics.Stopwatch.StartNew();
        switch (action)
        {
            case KdsAction.PrevCard:      SelectPrev();             break;
            case KdsAction.NextCard:      SelectNext();             break;
            case KdsAction.ScrollUp:      ScrollSelected(-1);       break;
            case KdsAction.ScrollDown:    ScrollSelected(1);        break;
            case KdsAction.Bump:          BumpSelected();           break;
            case KdsAction.Recall:        RecallOrder();            break;
            case KdsAction.InProgress:    if (_settingsService.Current.EnableInProgress) MarkSelectedInProgress(); break;
            case KdsAction.Delete:        DeleteSelected();         break;
            case KdsAction.ToggleTrash:   if (_settingsService.Current.EnableTrash) ShowTrash = !ShowTrash; break;
            case KdsAction.ToggleCounter: if (_settingsService.Current.EnableCounter) CycleCounter(); break;
            case KdsAction.BumpItem:      BumpFocusedItem();        break;
        }
        _perfSw.Stop();
        if (_perfSw.ElapsedMilliseconds > 50)
            DiagnosticsLog.Info("perf", $"action {action} {_perfSw.ElapsedMilliseconds}ms rendered={Orders.Count + PinnedOrders.Count}");
    }

    // ── Rail commands (operate on the CURRENT board selection) ───────────────
    // The rebuilt shells are touch-first: every skin's rail has to be able to drive the
    // board without a bump bar or keyboard, so these mirror the bump-bar actions exactly
    // (same HandleAction path, same licence gate, same perf instrumentation).

    [RelayCommand] private void BumpBoardSelection() => HandleAction(KdsAction.Bump);
    [RelayCommand] private void HoldBoardSelection() => HandleAction(KdsAction.InProgress);
    [RelayCommand] private void SelectPrevCard()     => HandleAction(KdsAction.PrevCard);
    [RelayCommand] private void SelectNextCard()     => HandleAction(KdsAction.NextCard);

    // ── Touch / mouse commands (operate on explicit order ID) ────────────────

    [RelayCommand]
    private void SelectOrder(Guid orderId)
    {
        _selectedOrderId  = orderId;
        _selectedItemIndex = -1;
        RefreshOrders();
    }

    [RelayCommand]
    private void BumpOrder(Guid orderId)
    {
        _orderService.BumpOrder(orderId);
        _scrollOffsets.Remove(orderId);
        if (_selectedOrderId == orderId)
        {
            _selectedOrderId   = null;
            _selectedItemIndex = -1;
        }
        RefreshOrders();
    }

    [RelayCommand]
    private void RecallOrder()
    {
        _orderService.RecallLastBumped();
        RefreshOrders();
    }

    [RelayCommand]
    private void MarkInProgress(Guid orderId)
    {
        _orderService.UpdateStatus(orderId, OrderStatus.InProgress);
        RefreshOrders();
    }

    [RelayCommand]
    private void TouchItem(ItemLineViewModel? line)
    {
        if (line is null) return;
        _orderService.AdvanceItemCompletion(line.OrderId, line.Index, IsExpoStation);
        RefreshTicket(line.OrderId);
    }

    [RelayCommand]
    private void TouchModifier(ModifierLineViewModel? line)
    {
        if (line is null) return;
        _orderService.AdvanceModifierCompletion(
            line.OrderId, line.ItemIndex, line.ModifierIndex, IsExpoStation);
        RefreshTicket(line.OrderId);
    }

    private bool IsExpoStation => StationRoleLabels.IsExpo(_settingsService.Current.StationRole);

    /// <summary>
    /// Re-read one ticket's state into EVERY card it renders as. A carried-over ticket's BUMP is
    /// on its last part, so a tick on part 1 must reach the last part's CanBumpOrder too.
    /// </summary>
    private void RefreshTicket(Guid orderId)
    {
        bool selected = _selectedOrderId == orderId;
        foreach (var card in FindCards(orderId))
            card.UpdateState(selected, _scrollOffsets.GetValueOrDefault(orderId), selected ? _selectedItemIndex : -1);
    }

    [RelayCommand]
    private void ScrollCardUp(Guid orderId) => ScrollCardById(orderId, -1);

    [RelayCommand]
    private void ScrollCardDown(Guid orderId) => ScrollCardById(orderId, 1);

    private void ScrollCardById(Guid id, int delta)
    {
        var order = _orderService.GetOrder(id);
        if (order is null) return;
        var current   = _scrollOffsets.TryGetValue(id, out var offset) ? offset : 0;
        // Page by a window that keeps a full card of items on screen; the last page shows the
        // final window-full (last item at the bottom), not a single item with blank space below.
        var maxOffset = Math.Max(0, order.Items.Count - OrderCardViewModel.MaxVisibleItems);
        _scrollOffsets[id] = Math.Clamp(current + delta, 0, maxOffset);
        RefreshOrders();
    }

    // ── Selection ────────────────────────────────────────────────────────────

    /// <summary>
    /// The on-screen left-to-right order of cards. With the sticky split ON this is
    /// In-Progress-first (frozen pane) then the queue; with it OFF it's pure arrival
    /// order so marking a card only highlights it in place (it does not jump to front).
    /// Navigation and display both use this so the arrows always match what's shown.
    /// </summary>
    // Sticky split is only active when BOTH the feature is enabled for this deployment
    // AND the user toggle is on.
    private bool SplitOn => _settingsService.Current.EnableStickySplit
                         && _settingsService.Current.FrozenPaneEnabled;

    private List<KdsOrder> DisplayOrder() => DisplayOrder(_orderService.GetActiveOrders());

    private List<KdsOrder> DisplayOrder(IReadOnlyList<KdsOrder> active)  // active: In-Progress-first, Rush, then arrival
    {
        // Split OFF: one list ordered by Rush then arrival — deliberately IGNORING
        // In-Progress status so marking a card only highlights it in place (never reorders).
        return SplitOn
            ? active.ToList()
            : active.OrderBy(o => o.Priority == OrderPriority.Rush ? 0 : 1)
                    .ThenBy(o => o.CreatedAt)
                    .ToList();
    }

    private void SelectPrev() => MoveSelection(-1);
    private void SelectNext() => MoveSelection(+1);

    // Move the order selection by ±1. Navigation doesn't change the order SET (only which card is
    // highlighted), so we update the two affected cards IN PLACE instead of rebuilding the whole
    // board — the old full rebuild on every arrow press was a primary wedge and also churned all
    // ~20 nested item-ListBoxes each keystroke.
    private void MoveSelection(int delta)
    {
        var active = DisplayOrder();
        if (active.Count == 0) return;

        var oldId    = _selectedOrderId;
        var idx      = IndexOf(active, oldId);
        int newIndex = idx < 0
            ? (delta > 0 ? 0 : active.Count - 1)
            : ((idx + delta) % active.Count + active.Count) % active.Count;
        var newId = active[newIndex].Id;

        _selectedOrderId   = newId;
        _selectedItemIndex = -1;

        if (FindCard(newId) is null)
        {
            // Target isn't currently rendered (it's beyond the queue cap) — fall back to a rebuild
            // so it can surface, exactly as before. Rare: only when arrowing past the cap.
            RefreshOrders();
            return;
        }
        // Every part of a carried-over ticket highlights together.
        if (oldId is { } o && o != newId)
            foreach (var card in FindCards(o))
                card.UpdateState(isSelected: false, scrollOffset: _scrollOffsets.GetValueOrDefault(o), selectedItemIndex: -1);
        foreach (var card in FindCards(newId))
            card.UpdateState(isSelected: true, scrollOffset: _scrollOffsets.GetValueOrDefault(newId), selectedItemIndex: -1);
    }

    private void ScrollSelected(int delta)
    {
        if (_selectedOrderId is not { } id) return;
        var order = _orderService.GetOrder(id);
        if (order is null) return;

        int itemCount = order.Items.Count;
        if (itemCount == 0) return;

        _selectedItemIndex = Math.Clamp(_selectedItemIndex + delta, 0, itemCount - 1);

        // Minimal "scroll into view": only move the list when the focused item crosses the
        // top or bottom edge of the visible window. Arrowing within the window just moves the
        // highlight and the card stays put (no full-list scroll on every press).
        _scrollOffsets[id] = WindowOffset(id, _selectedItemIndex, itemCount);

        // Update ONLY the selected ticket's cards in place — never rebuild the whole board just to
        // move item focus (that pegged the kiosk at ~50 active on every Down press).
        RefreshTicket(id);
    }

    // Keep the focused item inside the [offset, offset+window-1] visible window, scrolling
    // by the minimum needed. Returns the offset that shows a full window with the focused
    // item at whichever edge it just crossed (top when scrolling up, bottom when down).
    private int WindowOffset(Guid id, int focusIndex, int itemCount)
    {
        int window = OrderCardViewModel.MaxVisibleItems;
        int offset = _scrollOffsets.TryGetValue(id, out var cur) ? cur : 0;
        if (focusIndex < offset)                       offset = focusIndex;
        else if (focusIndex > offset + window - 1)     offset = focusIndex - window + 1;
        return Math.Clamp(offset, 0, Math.Max(0, itemCount - window));
    }

    private void BumpSelected()
    {
        if (_selectedOrderId is not { } id) return;
        var order = _orderService.GetOrder(id);

        // The completion gate is a workflow setting, not a per-skin decoration: when a site turns
        // RequireAllItemsToBump on, the bump bar and the rail tile must respect it exactly like
        // the card's own BUMP button does. Otherwise the setting only governs one input method.
        if (_settingsService.Current.RequireAllItemsToBump && order is not null
            && !CanBumpNow(order))
        {
            DiagnosticsLog.Info("perf", $"Bump blocked on {order.OrderNumber}: items not all checked");
            return;
        }

        if (_settingsService.Current.EnableTwoTouchBump
            && _settingsService.Current.TwoTouchBump && order?.Status == OrderStatus.New)
        {
            _orderService.UpdateStatus(id, OrderStatus.InProgress);
        }
        else
        {
            _orderService.BumpOrder(id);
            _scrollOffsets.Remove(id);
            _selectedItemIndex = -1;
            _selectedOrderId   = null;
        }
        RefreshOrders();
    }

    /// <summary>The same rule the card's BUMP button uses, evaluated against the live order.</summary>
    private bool CanBumpNow(KdsOrder order)
    {
        if (order.Items.Count == 0) return true;
        bool expo = IsExpoStation;
        return order.Items.All(i =>
            (expo ? i.CompletionStage == 2 : i.CompletionStage >= 1)
            && Enumerable.Range(0, i.ModifierList.Length).All(m =>
                m < i.ModifierCompletionStages.Count
                && (expo ? i.ModifierCompletionStages[m] == 2 : i.ModifierCompletionStages[m] >= 1)));
    }

    private void BumpFocusedItem()
    {
        if (_selectedOrderId is not { } id) return;
        if (_settingsService.Current.ItemByItemBump) { BumpNextItem(id); return; }
        if (_selectedItemIndex < 0) return;

        int bumpedIdx = _selectedItemIndex;
        _orderService.BumpItem(id, bumpedIdx);

        var order = _orderService.GetOrder(id);
        // Did the bump actually take? Tells "render regression" (flipped=true but no strike) apart from
        // "the key never ran / was eaten by the wedge" (flipped=false).
        DiagnosticsLog.Info("perf", $"BumpItem idx={bumpedIdx} flipped={order?.Items.ElementAtOrDefault(bumpedIdx)?.IsBumped}");
        if (order != null)
        {
            // Auto-advance focus to the next un-bumped item so repeated presses bump a run
            // of items in a row. Wrap past the end back to the first remaining un-bumped item.
            int count = order.Items.Count;
            int next = -1;
            for (int step = 1; step <= count; step++)
            {
                int candidate = (_selectedItemIndex + step) % count;
                if (!order.Items[candidate].IsBumped) { next = candidate; break; }
            }
            if (next >= 0)
            {
                _selectedItemIndex = next;
                _scrollOffsets[id] = WindowOffset(id, next, count);
            }
            // Even when every line is done, the ticket remains until the operator explicitly
            // bumps it. This prevents a stray line tap from clearing a live ticket.
            RefreshTicket(id);
        }
    }

    private void MarkSelectedInProgress()
    {
        if (_selectedOrderId is not { } id) return;
        var order = _orderService.GetOrder(id);
        if (order is null) return;
        // Toggle: In Progress -> back to New on a second press.
        var next = order.Status == OrderStatus.InProgress ? OrderStatus.New : OrderStatus.InProgress;
        _orderService.UpdateStatus(id, next);
        RefreshOrders();
    }

    // ITEM-BY-ITEM BUMP: each press strikes the ticket's next open line, top-down, whatever
    // line has focus. OrderService completes the ticket when the last open line is struck (that
    // rule lives there so the browser board's relay gets it too); here we only follow along.
    private void BumpNextItem(Guid id)
    {
        var order = _orderService.GetOrder(id);
        if (order is null) return;

        int idx = OrderService.NextItemToBump(order);
        if (idx < 0)
        {
            // Every line was already struck (by touch, say): one more press finishes the
            // ticket through the normal bump path, gates and all.
            BumpSelected();
            return;
        }

        _orderService.BumpItem(id, idx);
        var after = _orderService.GetOrder(id);
        DiagnosticsLog.Info("perf", $"BumpItem (item-by-item) idx={idx} completed={after is null}");
        if (after is null)
        {
            // The last open line finished the ticket; it is on the recall stack now.
            _scrollOffsets.Remove(id);
            _selectedItemIndex = -1;
            _selectedOrderId   = null;
            RefreshOrders();
            return;
        }

        int next = OrderService.NextItemToBump(after);
        _selectedItemIndex = next >= 0 ? next : idx;
        _scrollOffsets[id] = WindowOffset(id, _selectedItemIndex, after.Items.Count);
        RefreshTicket(id);
    }

    private void DeleteSelected()
    {
        if (_selectedOrderId is not { } id) return;
        _orderService.DeleteOrder(id);
        _scrollOffsets.Remove(id);
        _selectedItemIndex = -1;
        _selectedOrderId   = null;
        RefreshOrders();
    }

    private void CycleCounter()
    {
        ActiveCounterIndex = ActiveCounterIndex switch
        {
            -1 => 0,
             0 => 1,
             _  => -1,
        };
        RefreshAllDay();
    }

    private string _lastSignature = "";

    // PERF INSTRUMENTATION (measurement build). Measures UI-thread starvation directly: a
    // DispatcherTimer can't fire while the thread is blocked, so an inter-tick gap far over the
    // nominal 1s means a keypress/rebuild is monopolising the thread — the exact "wedge" signature.
    private readonly System.Diagnostics.Stopwatch _tickClock = System.Diagnostics.Stopwatch.StartNew();
    private long _lastTickMs;
    private int _checkpointTick;

    /// <summary>Seconds since the refresh timer last fired. A wedged UI thread keeps every
    /// background service alive, so this is the only way to tell a live board from a frozen one.</summary>
    public double SecondsSinceLastTick => (_tickClock.ElapsedMilliseconds - _lastTickMs) / 1000.0;

    /// <summary>Licence state name for the health endpoint.</summary>
    public string LicenseStateName => _licenseService.Current.State.ToString();

    // Hard cap on rendered queue cards. A real board never needs this many visible, and capping it
    // keeps BOTH the layout cost and the per-tick RefreshElapsed bounded — so a flood of hundreds of
    // orders can't saturate the UI thread. Orders beyond the cap are still tracked (and bumped as the
    // front clears); the header shows a "+N more" count so nothing is hidden silently.
    private const int MaxQueueCards = 20;

    // The pinned/in-progress pane renders in a NON-virtualized panel, so every card in it is fully
    // realized. Left uncapped, a site that leans on "mark in-progress" could force a layout pass
    // over dozens of complete card trees in one tick - seconds of frozen board on kiosk hardware.
    private const int MaxPinnedCards = 12;

    [ObservableProperty] private int _hiddenOrderCount;
    public bool HasHiddenOrders => HiddenOrderCount > 0;
    partial void OnHiddenOrderCountChanged(int value)
    {
        OnPropertyChanged(nameof(HasHiddenOrders));
        OnPropertyChanged(nameof(OpenOrderCount));
        OnPropertyChanged(nameof(ServiceSummaryDisplay));
    }

    // Cheap fingerprint of the active set (ids + statuses, in display order). If it hasn't
    // changed between ticks, nothing structural happened and we can skip the full rebuild.
    private static string Signature(IReadOnlyList<KdsOrder> active)
        => string.Join("|", active.Select(o => $"{o.Id:N}:{(int)o.Status}"));

    // Per-second timer entry: only rebuild the card collection when the order SET actually
    // changed (new ticket, bump, auto-bump); otherwise just refresh timers/colours in place.
    private void OnTick()
    {
        UpdateListenerHealth();

        // Starvation probe: how long since the previous tick actually fired? Nominal is 1000ms; a
        // large gap means the UI thread was blocked in between (the wedge). Logged, not acted on.
        long nowMs = _tickClock.ElapsedMilliseconds;
        if (_lastTickMs > 0)
        {
            long gap = nowMs - _lastTickMs;
            if (gap > 1500) DiagnosticsLog.Info("perf", $"UI starved: {gap}ms between ticks (nominal 1000)");
        }
        _lastTickMs = nowMs;

        // Re-verify the license ~once a minute (kiosks run for days; expiry must surface without a restart).
        if (++_licenseTick >= 60) { _licenseTick = 0; UpdateLicense(); }

        // Checkpoint off the UI thread - disk I/O must never be in the tick path (see DiagnosticsLog).
        if (++_checkpointTick >= 5)
        {
            _checkpointTick = 0;
            var svc = _orderService;
            Task.Run(() => { try { svc.Checkpoint(); } catch { /* never break the board */ } });
        }

        var active = _orderService.GetActiveOrders();   // also runs the auto-bump sweep
        if (Signature(active) != _lastSignature)
        {
            RebuildFrom(active);
        }
        else
        {
            foreach (var c in Orders)       c.RefreshElapsed();
            foreach (var c in PinnedOrders) c.RefreshElapsed();
        }
        if (IsBoardEmpty)
        {
            OnPropertyChanged(nameof(WallClockDisplay));
            OnPropertyChanged(nameof(WallDateDisplay));
        }
    }

    // User actions call this — always rebuilds (selection/scroll/set may have changed).
    private void RefreshOrders() => RebuildFrom(_orderService.GetActiveOrders());
}
