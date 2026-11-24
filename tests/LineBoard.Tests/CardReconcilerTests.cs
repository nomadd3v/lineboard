using System.Collections.ObjectModel;
using LineBoard.Core.Enums;
using LineBoard.Core.Models;
using LineBoard.Core.Settings;
using LineBoard.Core.ViewModels;

namespace LineBoard.Tests;

/// <summary>
/// Invariants the arrival-wedge perf win rests on: reconcile RETAINS card instances across arrivals
/// (so an arrival costs ~1 new card, not N rebuilds), keeps the pane ordered correctly through
/// arrivals / reorders / cross-pane moves, and honours the render cap. A future refactor that breaks
/// retention would silently reintroduce the wedge — these tests catch it without an on-box run.
/// </summary>
public class CardReconcilerTests
{
    private readonly KdsSettings _s = new();

    private static KdsOrder Order(string number, int minutesAgo = 0, OrderStatus status = OrderStatus.New) => new()
    {
        OrderNumber = number,
        CreatedAt   = DateTime.UtcNow.AddMinutes(-minutesAgo),
        Status      = status,
        Items       = [new OrderItem { Name = "Burger" }],
    };

    private static Dictionary<Guid, int> ByArrivalNumber(IEnumerable<KdsOrder> orders)
    {
        var list = orders.OrderBy(o => o.CreatedAt).ToList();
        var d = new Dictionary<Guid, int>();
        for (int i = 0; i < list.Count; i++) d[list[i].Id] = i + 1;
        return d;
    }

    private int Reconcile(ObservableCollection<OrderCardViewModel> target, IReadOnlyList<KdsOrder> desired,
        Guid? selected = null, int max = int.MaxValue)
        => CardReconciler.Reconcile(target, desired, selected, -1,
            new Dictionary<Guid, int>(), ByArrivalNumber(desired), desired.Count, _s, max);

    [Fact]
    public void Arrival_AddsOneCard_AndRetainsExistingInstances()
    {
        var target = new ObservableCollection<OrderCardViewModel>();
        var o1 = Order("1", minutesAgo: 2);
        var o2 = Order("2", minutesAgo: 1);
        Reconcile(target, [o1, o2]);
        Assert.Equal(2, target.Count);
        var card1 = target[0];
        var card2 = target[1];

        // A third ticket arrives. The two existing cards must be the SAME instances (retention =
        // the whole point); only one new card is created.
        var o3 = Order("3", minutesAgo: 0);
        Reconcile(target, [o1, o2, o3]);

        Assert.Equal(3, target.Count);
        Assert.Same(card1, target[0]);
        Assert.Same(card2, target[1]);
        Assert.Equal("3", target[2].OrderNumber);
        // Renumber landed in place on the retained cards.
        Assert.Equal("3/3", target[2].CardPositionDisplay);
    }

    [Fact]
    public void Bump_RemovesOneCard_LeavesRestRetainedAndRenumbered()
    {
        var target = new ObservableCollection<OrderCardViewModel>();
        var o1 = Order("1", minutesAgo: 2);
        var o2 = Order("2", minutesAgo: 1);
        var o3 = Order("3", minutesAgo: 0);
        Reconcile(target, [o1, o2, o3]);
        var card2 = target[1];
        var card3 = target[2];

        // o1 bumped → drops out. Remaining cards retained, numbers compact 2/3,3/3 → 1/2,2/2.
        Reconcile(target, [o2, o3]);

        Assert.Equal(2, target.Count);
        Assert.Same(card2, target[0]);
        Assert.Same(card3, target[1]);
        Assert.Equal("1/2", target[0].CardPositionDisplay);
        Assert.Equal("2/2", target[1].CardPositionDisplay);
    }

    [Fact]
    public void RushInsert_ReordersInPlace_WithoutRecreating()
    {
        var target = new ObservableCollection<OrderCardViewModel>();
        var o1 = Order("1", minutesAgo: 2);
        var o2 = Order("2", minutesAgo: 1);
        Reconcile(target, [o1, o2]);
        var card1 = target[0];
        var card2 = target[1];

        // A rush order jumps to the front (desired order now [rush, o1, o2]). The existing cards are
        // moved, not rebuilt.
        var rush = Order("R", minutesAgo: 0);
        Reconcile(target, [rush, o1, o2]);

        Assert.Equal(3, target.Count);
        Assert.Equal("R", target[0].OrderNumber);
        Assert.Same(card1, target[1]);
        Assert.Same(card2, target[2]);
    }

    [Fact]
    public void CrossPaneMove_MarkInProgress_MovesCardBetweenPanes()
    {
        var queue = new ObservableCollection<OrderCardViewModel>();
        var pinned = new ObservableCollection<OrderCardViewModel>();
        var o1 = Order("1", minutesAgo: 2);
        var o2 = Order("2", minutesAgo: 1);
        Reconcile(pinned, []);            // nothing in-progress yet
        Reconcile(queue, [o1, o2]);
        Assert.Equal(2, queue.Count);
        Assert.Empty(pinned);

        // o1 marked in-progress: SplitOn reconciles pinned first (creates the card), then queue
        // (drops it). The card is never in both collections at once.
        o1.Status = OrderStatus.InProgress;
        Reconcile(pinned, [o1]);
        Reconcile(queue, [o2]);

        Assert.Single(pinned);
        Assert.Equal("1", pinned[0].OrderNumber);
        Assert.Single(queue);
        Assert.Equal("2", queue[0].OrderNumber);
        Assert.DoesNotContain(queue, c => c.Id == o1.Id);
    }

    [Fact]
    public void RenderCap_LimitsRealizedCards_AndReportsHidden()
    {
        var target = new ObservableCollection<OrderCardViewModel>();
        var orders = Enumerable.Range(1, 25).Select(i => Order(i.ToString(), minutesAgo: 25 - i)).ToList();

        int hidden = Reconcile(target, orders, max: 20);

        Assert.Equal(20, target.Count);        // only the cap is realized
        Assert.Equal(5, hidden);               // the rest counted for "+N more"
    }

    [Fact]
    public void NoStructuralChange_RetainsEveryInstance()
    {
        var target = new ObservableCollection<OrderCardViewModel>();
        var orders = new[] { Order("1", 2), Order("2", 1), Order("3", 0) };
        Reconcile(target, orders);
        var snapshot = target.ToArray();

        // Re-running with the identical set (the per-tick case) must not recreate or reorder anything.
        Reconcile(target, orders);

        Assert.Equal(3, target.Count);
        for (int i = 0; i < 3; i++) Assert.Same(snapshot[i], target[i]);
    }

    [Fact]
    public void Reconcile_RetainsKitchenAndExpoStagesOnExistingCard()
    {
        var target = new ObservableCollection<OrderCardViewModel>();
        var order = Order("S");
        order.Items[0].Modifiers = "No onion";
        Reconcile(target, [order]);
        var retained = target[0];

        order.Items[0].CompletionStage = 2;
        order.Items[0].ModifierCompletionStages.Add(1);
        Reconcile(target, [order]);
        retained.UpdateState(false, 0, -1);

        Assert.Same(retained, target[0]);
        Assert.True(target[0].AllItems[0].IsExpoVerified);
        Assert.True(target[0].AllItems[0].Modifiers[0].IsKitchenDone);
    }
}
