using LineBoard.Core.Enums;
using LineBoard.Core.Models;

namespace LineBoard.Core.Services;

public interface IOrderService
{
    IReadOnlyList<KdsOrder> GetActiveOrders();
    KdsOrder? GetOrder(Guid id);
    void AddOrder(KdsOrder order);
    void BumpOrder(Guid id);
    void RecallLastBumped();
    void UpdateStatus(Guid id, OrderStatus status);
    void DeleteOrder(Guid id);
    IReadOnlyList<KdsOrder> GetDeletedOrders();
    void RestoreDeleted(Guid id);
    void ClearDeleted();
    void BumpItem(Guid orderId, int itemIndex);
    bool AdvanceItemCompletion(Guid orderId, int itemIndex, bool isExpoStation);
    bool AdvanceModifierCompletion(Guid orderId, int itemIndex, int modifierIndex, bool isExpoStation);
    IReadOnlyList<(string Name, int Count)> GetAllDayItems();

    /// <summary>
    /// Reconcile the board against the current open-order snapshot from the POS back channel:
    /// add new tickets, update DB-derived fields in place (type / paid / held / fired / void, and
    /// per-item void/print), and drop feed tickets that closed or voided upstream. Local kitchen/
    /// expo touch state (CompletionStage, IsBumped) is preserved. Printer-listener tickets are
    /// never touched.
    /// </summary>
    void ReconcileFeed(IReadOnlyList<KdsOrder> feedOrders);

    /// <summary>Write the active board to disk if it changed (crash recovery). Cheap when clean.</summary>
    void Checkpoint();

    /// <summary>Restore a recent board saved before a crash or restart. Returns how many returned.</summary>
    int RestoreSnapshot();
}
