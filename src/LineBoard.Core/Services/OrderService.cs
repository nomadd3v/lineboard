using LineBoard.Core.Enums;
using LineBoard.Core.Models;
using LineBoard.Core.Settings;

namespace LineBoard.Core.Services;

public class OrderService : IOrderService
{
    // Trim "cruft" (completed / deleted history) so the KDS can ALWAYS keep accepting new tickets
    // without memory growing without bound. Active orders are never dropped; only history is capped.
    private const int MaxBumpedHistory = 2000;   // completed orders kept for Recall + all-day counter
    private const int MaxDeletedHistory = 200;   // trashed orders kept for Restore

    private readonly List<KdsOrder> _orders = [];
    private int _consecutiveEmptyFeeds;
    private readonly List<KdsOrder> _bumpedOrders = [];   // newest at the end (acts as a stack for Recall)
    private readonly List<KdsOrder> _deletedOrders = [];
    private readonly object _lock = new();
    // Orders that ITEM-BY-ITEM BUMP completed, with the line that finished them and that line's
    // stage before the bump. Recall puts that one line back so the ticket returns one step short
    // of done, not fully struck. Kept here (not on KdsOrder) so it never reaches the board
    // snapshot or the relay JSON.
    private readonly Dictionary<Guid, (int ItemIndex, int PriorStage)> _itemBumpCompletions = [];
    private readonly ISettingsService _settings;

    public OrderService(ISettingsService settings)
    {
        _settings = settings;
    }

    // ── Crash recovery ───────────────────────────────────────────────────────────────────
    // Orders lived only in memory, so a crash or a restart lost the whole board and the kitchen
    // had to have every open ticket reprinted from the POS. The active set is now checkpointed to
    // disk and restored at startup. Only RECENT orders come back: restoring a day-old board would
    // be worse than restoring nothing.
    private static string SnapshotPath => Path.Combine(DiagnosticsLog.LogDir, "board.snapshot.json");
    private const int RestoreWindowHours = 6;
    private volatile bool _dirty;

    /// <summary>Mark the board changed; the checkpoint thread writes it out shortly after.</summary>
    private void MarkDirty() => _dirty = true;

    /// <summary>Write the active board to disk if it changed. Called off the UI thread.</summary>
    public void Checkpoint()
    {
        if (!_dirty) return;
        List<KdsOrder> snapshot;
        lock (_lock)
        {
            _dirty = false;
            snapshot = _orders.ToList();
        }
        try
        {
            Directory.CreateDirectory(DiagnosticsLog.LogDir);
            var tmp = SnapshotPath + ".tmp";
            File.WriteAllText(tmp, System.Text.Json.JsonSerializer.Serialize(snapshot));
            File.Move(tmp, SnapshotPath, overwrite: true);       // atomic swap; never a half file
        }
        catch (Exception ex) { DiagnosticsLog.Info("board", $"checkpoint failed: {ex.Message}"); }
    }

    /// <summary>Restore a recent board written before a crash/restart. Returns how many came back.</summary>
    public int RestoreSnapshot()
    {
        try
        {
            if (!File.Exists(SnapshotPath)) return 0;
            var saved = System.Text.Json.JsonSerializer.Deserialize<List<KdsOrder>>(File.ReadAllText(SnapshotPath));
            if (saved is null || saved.Count == 0) return 0;

            var cutoff = DateTime.UtcNow.AddHours(-RestoreWindowHours);
            var fresh  = saved.Where(o => o.CreatedAt > cutoff
                                          && o.Status is OrderStatus.New or OrderStatus.InProgress).ToList();
            lock (_lock)
            {
                foreach (var o in fresh)
                    if (!_orders.Any(e => e.Id == o.Id)) _orders.Add(o);
            }
            DiagnosticsLog.Info("board",
                $"restored {fresh.Count}/{saved.Count} orders from the snapshot (window {RestoreWindowHours}h)");
            return fresh.Count;
        }
        catch (Exception ex)
        {
            DiagnosticsLog.Info("board", $"restore failed: {ex.Message}");
            return 0;
        }
    }

    public IReadOnlyList<KdsOrder> GetActiveOrders()
    {
        lock (_lock)
        {
            // Auto-bump any orders that have exceeded the configured threshold
            int autoSecs = _settings.Current.AutoBumpSeconds;
            if (autoSecs > 0)
            {
                var toAutoBump = _orders
                    .Where(o => o.Status is OrderStatus.New or OrderStatus.InProgress
                                && o.Elapsed.TotalSeconds >= autoSecs)
                    .Select(o => o.Id)
                    .ToList();
                foreach (var id in toAutoBump)
                    BumpOrderCore(id);
            }

            return _orders
                .Where(o => o.Status is OrderStatus.New or OrderStatus.InProgress)
                // In-progress orders pin to the front (frozen pane); Rush jumps the queue
                // (expo priority); then strict arrival order. Card NUMBERS are computed
                // separately by arrival rank, so marking an order never changes any number.
                .OrderBy(o => o.Status == OrderStatus.InProgress ? 0 : 1)
                .ThenBy(o => o.Priority == OrderPriority.Rush ? 0 : 1)
                .ThenBy(o => o.CreatedAt)
                .ToList()
                .AsReadOnly();
        }
    }

    public KdsOrder? GetOrder(Guid id)
    {
        lock (_lock) return _orders.FirstOrDefault(o => o.Id == id);
    }

    public void AddOrder(KdsOrder order)
    {
        MarkDirty();
        // ALWAYS accept — a KDS must never refuse a ticket. Memory stays bounded because only a
        // small window of cards is ever rendered (the UI render cap) and completed/deleted history
        // is trimmed on the way out (see BumpOrderCore / DeleteOrder).
        lock (_lock)
        {
            // The printer and DB feeds race. If the DB snapshot arrived first, fold the physical
            // ticket metadata into that card instead of showing the same check twice.
            var linked = _orders.FirstOrDefault(o => o.FromDbFeed &&
                string.Equals(o.OrderNumber, order.OrderNumber, StringComparison.OrdinalIgnoreCase));
            if (linked is not null)
            {
                linked.IsRemake |= order.IsRemake;
                linked.CookTimeMinutes ??= order.CookTimeMinutes;
                linked.RoundNumber ??= order.RoundNumber;
                linked.FireAtUtc ??= order.FireAtUtc;
                if (string.IsNullOrWhiteSpace(linked.ServerName)) linked.ServerName = order.ServerName;
                if (string.IsNullOrWhiteSpace(linked.Destination)) linked.Destination = order.Destination;
                return;
            }
            _orders.Add(order);
        }
    }

    public void BumpOrder(Guid id)
    {
        lock (_lock) BumpOrderCore(id);
    }

    private void BumpOrderCore(Guid id)
    {
        var order = _orders.FirstOrDefault(o => o.Id == id);
        if (order is null) return;
        order.Status = OrderStatus.Completed;
        order.BumpedAt = DateTime.UtcNow;
        MarkDirty();
        // PERF: drop the completed order out of the active working set. Previously it was
        // left in _orders (just flagged Completed), so _orders grew for the whole shift and
        // the per-second GetActiveOrders scan/sort cost scaled with total tickets ever, not
        // with what's on screen. It now lives only in _bumpedOrders (for Recall / all-day).
        _orders.Remove(order);
        _bumpedOrders.Add(order);
        if (_bumpedOrders.Count > MaxBumpedHistory)                       // shed oldest completed cruft
        {
            int shed = _bumpedOrders.Count - MaxBumpedHistory;
            foreach (var gone in _bumpedOrders.Take(shed)) _itemBumpCompletions.Remove(gone.Id);
            _bumpedOrders.RemoveRange(0, shed);
        }
    }

    public void RecallLastBumped()
    {
        lock (_lock)
        {
            if (_bumpedOrders.Count > 0)
            {
                var order = _bumpedOrders[^1];              // newest bumped is at the end
                _bumpedOrders.RemoveAt(_bumpedOrders.Count - 1);
                order.Status = OrderStatus.InProgress;
                order.BumpedAt = null;
                // Finished by item-by-item bump: un-strike the line that finished it, so the
                // ticket comes back exactly one bump short of done.
                if (_itemBumpCompletions.Remove(order.Id, out var last)
                    && last.ItemIndex >= 0 && last.ItemIndex < order.Items.Count)
                {
                    order.Items[last.ItemIndex].IsBumped = false;
                    order.Items[last.ItemIndex].CompletionStage = last.PriorStage;
                }
                // Re-clock the arrival. A recalled order is by definition old (it lived long enough to
                // be bumped), so leaving CreatedAt stale meant the auto-bump sweep re-bumped it within
                // a second — Recall was unusable whenever AutoBumpSeconds was configured. A fresh timer
                // is also the sensible cook UX for an order re-entering the line.
                order.CreatedAt = DateTime.UtcNow;
                _orders.Add(order);   // back into the active working set
                MarkDirty();
            }
        }
    }

    public void UpdateStatus(Guid id, OrderStatus status)
    {
        MarkDirty();
        lock (_lock)
        {
            var order = _orders.FirstOrDefault(o => o.Id == id);
            if (order is null) return;
            order.Status = status;
        }
    }

    public void DeleteOrder(Guid id)
    {
        MarkDirty();
        lock (_lock)
        {
            var order = _orders.FirstOrDefault(o => o.Id == id);
            if (order is null) return;
            order.Status = OrderStatus.Cancelled;
            _deletedOrders.Add(order);
            if (_deletedOrders.Count > MaxDeletedHistory)                 // trash isn't kept forever
                _deletedOrders.RemoveRange(0, _deletedOrders.Count - MaxDeletedHistory);
            _orders.Remove(order);
        }
    }

    public IReadOnlyList<KdsOrder> GetDeletedOrders()
    {
        lock (_lock) return _deletedOrders.ToList().AsReadOnly();
    }

    public void RestoreDeleted(Guid id)
    {
        MarkDirty();
        lock (_lock)
        {
            var order = _deletedOrders.FirstOrDefault(o => o.Id == id);
            if (order is null) return;
            _deletedOrders.Remove(order);
            order.Status = OrderStatus.New;   // back into the live queue
            _orders.Add(order);
        }
    }

    public void ClearDeleted()
    {
        lock (_lock) _deletedOrders.Clear();
    }

    public void BumpItem(Guid orderId, int itemIndex)
    {
        MarkDirty();
        lock (_lock)
        {
            var order = _orders.FirstOrDefault(o => o.Id == orderId);
            if (order is null || itemIndex < 0 || itemIndex >= order.Items.Count) return;
            var item = order.Items[itemIndex];
            bool wasBumped = item.IsBumped;
            int priorStage = item.CompletionStage;
            item.IsBumped = true;
            // The legacy bump-bar action means "kitchen done". It must never erase an
            // expo verification that may already have arrived from another station.
            if (item.CompletionStage == 0) item.CompletionStage = 1;

            // ITEM-BY-ITEM BUMP (the owner, 2026-10-18): striking the last open line finishes the
            // ticket straight away - no extra confirm; Recall is the undo. Only a bump that
            // actually flipped a line counts, so a re-sent relay command on a line that was
            // already struck can never clear the ticket by itself.
            if (_settings.Current.ItemByItemBump && !wasBumped && AllItemsDone(order))
            {
                _itemBumpCompletions[order.Id] = (itemIndex, priorStage);
                BumpOrderCore(order.Id);
            }
        }
    }

    /// <summary>Every line is struck (voided lines count as done - there is nothing to cook).</summary>
    internal static bool AllItemsDone(KdsOrder order) => order.Items.All(i => i.IsBumped || i.IsVoided);

    /// <summary>
    /// The first line (top-down) still to bump on this ticket, or -1 when every line is done.
    /// Item-by-item bump walks this index; voided lines are skipped.
    /// </summary>
    public static int NextItemToBump(KdsOrder order)
    {
        for (int i = 0; i < order.Items.Count; i++)
            if (!order.Items[i].IsBumped && !order.Items[i].IsVoided) return i;
        return -1;
    }

    public bool AdvanceItemCompletion(Guid orderId, int itemIndex, bool isExpoStation)
    {
        MarkDirty();
        lock (_lock)
        {
            var order = _orders.FirstOrDefault(o => o.Id == orderId);
            if (order is null || itemIndex < 0 || itemIndex >= order.Items.Count) return false;
            var item = order.Items[itemIndex];
            int next = AdvanceStage(item.CompletionStage, isExpoStation);
            if (next == item.CompletionStage) return false;
            item.CompletionStage = next;
            item.IsBumped = next > 0;
            return true;
        }
    }

    public bool AdvanceModifierCompletion(Guid orderId, int itemIndex, int modifierIndex, bool isExpoStation)
    {
        MarkDirty();
        lock (_lock)
        {
            var order = _orders.FirstOrDefault(o => o.Id == orderId);
            var item = order?.Items.ElementAtOrDefault(itemIndex);
            if (item is null || modifierIndex < 0 || modifierIndex >= item.ModifierList.Length) return false;
            while (item.ModifierCompletionStages.Count <= modifierIndex)
                item.ModifierCompletionStages.Add(0);
            int current = item.ModifierCompletionStages[modifierIndex];
            int next = AdvanceStage(current, isExpoStation);
            if (next == current) return false;
            item.ModifierCompletionStages[modifierIndex] = next;
            return true;
        }
    }

    // Kitchen owns 0 <-> 1 and cannot overwrite stage 2. Expo owns 1 <-> 2 and
    // cannot verify a line kitchen has not completed.
    internal static int AdvanceStage(int current, bool isExpoStation) => isExpoStation
        ? current switch { 1 => 2, 2 => 1, _ => 0 }
        : current switch { 0 => 1, 1 => 0, _ => 2 };

    public IReadOnlyList<(string Name, int Count)> GetAllDayItems()
    {
        lock (_lock)
        {
            // _orders (active) and _bumpedOrders (completed) are disjoint — a bumped order is
            // removed from _orders — so this Concat no longer double-counts completed items.
            var allOrders = _orders.Concat(_bumpedOrders);
            return allOrders
                .SelectMany(o => o.Items)
                .Where(i => !i.IsBumped)
                .GroupBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
                .Select(g => (Name: g.Key, Count: g.Sum(i => i.Quantity)))
                .OrderByDescending(x => x.Count)
                .ThenBy(x => x.Name)
                .ToList()
                .AsReadOnly();
        }
    }

    public void ReconcileFeed(IReadOnlyList<KdsOrder> feedOrders)
    {
        MarkDirty();
        lock (_lock)
        {
            var desired = new Dictionary<string, KdsOrder>(StringComparer.OrdinalIgnoreCase);
            foreach (var o in feedOrders) desired[o.OrderNumber] = o;

            foreach (var (num, incoming) in desired)
            {
                // Prefer the stable POS id after first correlation. On the first pass, correlate
                // with the printer ticket by its displayed order number and convert it to a
                // hybrid card. This makes DB a back channel, not a second order source.
                // A ticket the operator already finished with must STAY finished. Bumped and
                // deleted orders live outside _orders, so matching only against _orders made the
                // next poll treat them as fresh arrivals and put them straight back on the board
                // (the upstream POS check is still open — a kitchen bump does not close it).
                bool Matches(KdsOrder o) =>
                    (!string.IsNullOrEmpty(incoming.PosOrderId) && o.PosOrderId == incoming.PosOrderId) ||
                    string.Equals(o.OrderNumber, num, StringComparison.OrdinalIgnoreCase);

                if (_bumpedOrders.Any(Matches) || _deletedOrders.Any(Matches)) continue;

                var existing = _orders.FirstOrDefault(Matches);
                if (existing is null)
                {
                    incoming.FromDbFeed = true;
                    _orders.Add(incoming);
                }
                else
                {
                    existing.FromDbFeed = true;
                    existing.PosOrderId = incoming.PosOrderId;
                    MergeFeedOrder(existing, incoming);
                }
            }

            // A feed ticket that vanished upstream was paid, voided or closed — clear it.
            //
            // EXCEPT when the whole snapshot came back empty while we were showing feed tickets:
            // that is equally the signature of a transient join race or a mis-set StationFilter,
            // and acting on it wipes live, unbumped tickets off a kitchen's screen with no signal.
            // Require two consecutive empty snapshots before believing the board is really clear.
            if (desired.Count == 0 && _orders.Any(o => o.FromDbFeed))
            {
                if (++_consecutiveEmptyFeeds < 2)
                {
                    DiagnosticsLog.Info("posdbfeed",
                        "empty snapshot while feed tickets are active - ignoring once (needs two in a row)");
                    return;
                }
            }
            else _consecutiveEmptyFeeds = 0;

            _orders.RemoveAll(o => o.FromDbFeed && !desired.ContainsKey(o.OrderNumber));
        }
    }

    // Refresh DB-derived state without destroying the operator's local kitchen/expo touch state.
    private static void MergeFeedOrder(KdsOrder target, KdsOrder src)
    {
        target.ServerName     = src.ServerName;
        target.Destination    = src.Destination;
        target.Priority       = src.Priority;
        target.OrderTypeLabel = src.OrderTypeLabel;
        target.IsPaid  = src.IsPaid;  target.IsHeld   = src.IsHeld;
        target.IsFired = src.IsFired; target.IsVoided = src.IsVoided;

        var existingByPosId = target.Items
            .Where(i => !string.IsNullOrEmpty(i.PosItemId))
            .ToDictionary(i => i.PosItemId!, StringComparer.OrdinalIgnoreCase);
        var merged   = new List<OrderItem>(src.Items.Count);
        var consumed = new HashSet<OrderItem>();
        for (int i = 0; i < src.Items.Count; i++)
        {
            var s = src.Items[i];
            OrderItem? t = null;
            if (!string.IsNullOrEmpty(s.PosItemId)) existingByPosId.TryGetValue(s.PosItemId, out t);
            // First DB correlation: printer items have no POS ids, so pair by occurrence/order.
            t ??= i < target.Items.Count ? target.Items[i] : null;
            if (t is not null && !consumed.Add(t)) t = null;   // never pair one line twice
            if (t is not null)
            {
                t.Name = s.Name; t.Quantity = s.Quantity; t.Modifiers = s.Modifiers;
                t.SeatLabel = s.SeatLabel;
                t.PosItemId = s.PosItemId;
                t.IsVoided = s.IsVoided; t.IsHeld = s.IsHeld; t.IsPrinted = s.IsPrinted;
                // t.CompletionStage / t.IsBumped are LOCAL touch state — deliberately preserved.
                merged.Add(t);
            }
            else
            {
                merged.Add(s);
            }
        }
        // Printer-parsed lines the snapshot did not include (a StationFilter narrows the DB rows,
        // for instance) are KEPT — silently dropping them would hide work the kitchen still owes.
        // A line that carries a PosItemId and is absent from the snapshot really was removed
        // upstream, so that one is allowed to go.
        foreach (var leftover in target.Items)
            if (!consumed.Contains(leftover) && string.IsNullOrEmpty(leftover.PosItemId))
                merged.Add(leftover);

        // Reference SWAP, not Clear()+AddRange. The UI thread reads order.Items unlocked on every
        // tick; clearing and refilling in place let it observe a half-empty ticket (or throw
        // "collection was modified" mid-render). Assigning the finished list is atomic, so a
        // reader sees either the previous list or the complete new one.
        target.Items = merged;
    }
}
