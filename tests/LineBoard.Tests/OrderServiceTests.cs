using LineBoard.Core.Enums;
using LineBoard.Core.Models;
using LineBoard.Core.Services;
using LineBoard.Core.Settings;

namespace LineBoard.Tests;

// Minimal ISettingsService stub — returns default settings, AutoBumpSeconds = 0.
file sealed class StubSettings : ISettingsService
{
    public KdsSettings Current { get; } = new();
    public void Save() { }
    public void Reload() { }
}

public class OrderServiceTests
{
    private readonly OrderService _sut = new(new StubSettings());

    private static KdsOrder MakeOrder(string number = "100", OrderPriority priority = OrderPriority.Normal)
    {
        return new KdsOrder
        {
            OrderNumber = number,
            Priority = priority,
            Items = [new OrderItem { Name = "Burger" }]
        };
    }

    private static KdsOrder MakeFeedOrder(string number, string posOrderId, params (string Id, string Name)[] items)
    {
        return new KdsOrder
        {
            OrderNumber = number,
            PosOrderId = posOrderId,
            FromDbFeed = true,
            OrderTypeLabel = "DINE-IN",
            Items = items.Select(i => new OrderItem { PosItemId = i.Id, Name = i.Name }).ToList()
        };
    }

    [Fact]
    public void ReconcileFeed_EnrichesPrinterTicketWithoutDuplicatingIt()
    {
        var printer = MakeOrder("501");
        _sut.AddOrder(printer);

        _sut.ReconcileFeed([MakeFeedOrder("501", "order-a", ("item-a", "Burger"))]);

        var active = Assert.Single(_sut.GetActiveOrders());
        Assert.Same(printer, active);
        Assert.True(active.FromDbFeed);
        Assert.Equal("order-a", active.PosOrderId);
        Assert.Equal("DINE-IN", active.OrderTypeLabel);
    }

    [Fact]
    public void PrinterTicket_AfterDbSnapshot_DoesNotCreateDuplicate()
    {
        _sut.ReconcileFeed([MakeFeedOrder("502", "order-b", ("item-b", "Fries"))]);
        _sut.AddOrder(MakeOrder("502"));

        Assert.Single(_sut.GetActiveOrders());
    }

    [Fact]
    public void ReconcileFeed_PreservesCompletionByStableItemIdWhenRowsReorder()
    {
        _sut.ReconcileFeed([MakeFeedOrder("503", "order-c", ("item-a", "Burger"), ("item-b", "Fries"))]);
        var order = Assert.Single(_sut.GetActiveOrders());
        _sut.AdvanceItemCompletion(order.Id, 0, isExpoStation: false);

        _sut.ReconcileFeed([MakeFeedOrder("503", "order-c", ("item-b", "Fries"), ("item-a", "Burger"))]);

        order = Assert.Single(_sut.GetActiveOrders());
        Assert.Equal("item-b", order.Items[0].PosItemId);
        Assert.Equal(0, order.Items[0].CompletionStage);
        Assert.Equal("item-a", order.Items[1].PosItemId);
        Assert.Equal(1, order.Items[1].CompletionStage);
    }

    [Fact]
    public void ReconcileFeed_RemovesLinkedTicketWhenItLeavesSnapshot()
    {
        var printer = MakeOrder("504");
        _sut.AddOrder(printer);
        _sut.ReconcileFeed([MakeFeedOrder("504", "order-d", ("item-d", "Pizza"))]);

        // An empty snapshot is only believed on the SECOND consecutive poll - one empty result is
        // equally a transient join race and used to wipe live tickets off the board.
        _sut.ReconcileFeed([]);
        Assert.Single(_sut.GetActiveOrders());

        _sut.ReconcileFeed([]);
        Assert.Empty(_sut.GetActiveOrders());
    }

    [Fact]
    public void ReconcileFeed_SingleEmptySnapshot_DoesNotWipeTheBoard()
    {
        var printer = MakeOrder("505");
        _sut.AddOrder(printer);
        _sut.ReconcileFeed([MakeFeedOrder("505", "order-e", ("item-e", "Wings"))]);

        _sut.ReconcileFeed([]);                     // one blip
        Assert.Single(_sut.GetActiveOrders());

        // A snapshot that comes back populated clears the suspicion entirely.
        _sut.ReconcileFeed([MakeFeedOrder("505", "order-e", ("item-e", "Wings"))]);
        _sut.ReconcileFeed([]);
        Assert.Single(_sut.GetActiveOrders());
    }

    [Fact]
    public void Checkpoint_ThenRestore_BringsBackARecentBoard()
    {
        var order = MakeOrder("606");
        _sut.AddOrder(order);
        _sut.Checkpoint();

        var fresh = new OrderService(new StubSettings());   // simulate a crash + relaunch
        int restored = fresh.RestoreSnapshot();

        Assert.Equal(1, restored);
        Assert.Equal("606", Assert.Single(fresh.GetActiveOrders()).OrderNumber);
    }

    [Fact]
    public void RestoreSnapshot_IgnoresAStaleBoard()
    {
        var old = MakeOrder("607");
        old.CreatedAt = DateTime.UtcNow.AddHours(-12);      // yesterday's service
        _sut.AddOrder(old);
        _sut.Checkpoint();

        var fresh = new OrderService(new StubSettings());
        Assert.Equal(0, fresh.RestoreSnapshot());
        Assert.Empty(fresh.GetActiveOrders());
    }

    [Fact]
    public void AddOrder_AppearsInActiveOrders()
    {
        var order = MakeOrder();
        _sut.AddOrder(order);

        var active = _sut.GetActiveOrders();
        Assert.Single(active);
        Assert.Equal(order.Id, active[0].Id);
    }

    // ── Flood handling: never refuse a ticket; bound memory by trimming history ──
    [Fact]
    public void AddOrder_NeverRefuses_KeepsAcceptingUnderFlood()
    {
        for (int i = 0; i < 600; i++) _sut.AddOrder(MakeOrder(i.ToString()));
        Assert.Equal(600, _sut.GetActiveOrders().Count);   // every ticket accepted, none dropped
    }

    [Fact]
    public void Bumping_ManyOrders_RecallStillWorks_NoBlowup()
    {
        // Bump a large run (exercises the completed-history trim); Recall must still restore.
        for (int i = 0; i < 50; i++)
        {
            var o = MakeOrder(i.ToString());
            _sut.AddOrder(o);
            _sut.BumpOrder(o.Id);
        }
        Assert.Empty(_sut.GetActiveOrders());

        _sut.RecallLastBumped();                            // restores the most recently bumped (#49)
        var active = _sut.GetActiveOrders();
        Assert.Single(active);
        Assert.Equal("49", active[0].OrderNumber);
    }

    [Fact]
    public void BumpOrder_RemovesFromActive()
    {
        var order = MakeOrder();
        _sut.AddOrder(order);

        _sut.BumpOrder(order.Id);

        Assert.Empty(_sut.GetActiveOrders());
        Assert.Equal(OrderStatus.Completed, order.Status);
        Assert.NotNull(order.BumpedAt);
    }

    [Fact]
    public void RecallLastBumped_RestoresOrder()
    {
        var order = MakeOrder();
        _sut.AddOrder(order);
        _sut.BumpOrder(order.Id);

        _sut.RecallLastBumped();

        Assert.Single(_sut.GetActiveOrders());
        Assert.Equal(OrderStatus.InProgress, order.Status);
    }

    [Fact]
    public void RushOrders_AppearFirst()
    {
        var normal = MakeOrder("200", OrderPriority.Normal);
        var rush   = MakeOrder("201", OrderPriority.Rush);

        _sut.AddOrder(normal);
        _sut.AddOrder(rush);

        var active = _sut.GetActiveOrders();
        Assert.Equal("201", active[0].OrderNumber);
        Assert.Equal("200", active[1].OrderNumber);
    }

    [Fact]
    public void UpdateStatus_ChangesOrderStatus()
    {
        var order = MakeOrder();
        _sut.AddOrder(order);

        _sut.UpdateStatus(order.Id, OrderStatus.InProgress);

        Assert.Equal(OrderStatus.InProgress, order.Status);
    }

    [Fact]
    public void GetOrder_ReturnsNullForUnknownId()
    {
        Assert.Null(_sut.GetOrder(Guid.NewGuid()));
    }

    [Fact]
    public void BumpOrder_IgnoresUnknownId()
    {
        _sut.BumpOrder(Guid.NewGuid()); // should not throw
    }

    [Fact]
    public void RecallLastBumped_WhenEmpty_DoesNothing()
    {
        _sut.RecallLastBumped(); // should not throw
    }

    [Fact]
    public void CancelledOrders_NotInActiveList()
    {
        var order = MakeOrder();
        _sut.AddOrder(order);
        _sut.UpdateStatus(order.Id, OrderStatus.Cancelled);

        Assert.Empty(_sut.GetActiveOrders());
    }

    // ── New: BumpItem ────────────────────────────────────────────────────────

    [Fact]
    public void BumpItem_SetsItemIsBumped()
    {
        var order = MakeOrder();
        _sut.AddOrder(order);

        _sut.BumpItem(order.Id, 0);

        Assert.True(order.Items[0].IsBumped);
    }

    [Fact]
    public void BumpItem_OutOfRange_DoesNothing()
    {
        var order = MakeOrder();
        _sut.AddOrder(order);

        _sut.BumpItem(order.Id, 99); // should not throw
        Assert.False(order.Items[0].IsBumped);
    }

    [Fact]
    public void KitchenTouch_TogglesKitchenDone_ButCannotDowngradeExpoVerified()
    {
        var order = MakeOrder();
        _sut.AddOrder(order);

        Assert.True(_sut.AdvanceItemCompletion(order.Id, 0, isExpoStation: false));
        Assert.Equal(1, order.Items[0].CompletionStage);
        Assert.True(order.Items[0].IsBumped);

        order.Items[0].CompletionStage = 2;
        Assert.False(_sut.AdvanceItemCompletion(order.Id, 0, isExpoStation: false));
        Assert.Equal(2, order.Items[0].CompletionStage);
    }

    [Fact]
    public void ExpoTouch_RequiresKitchenDone_AndCanToggleVerification()
    {
        var order = MakeOrder();
        _sut.AddOrder(order);

        Assert.False(_sut.AdvanceItemCompletion(order.Id, 0, isExpoStation: true));
        Assert.Equal(0, order.Items[0].CompletionStage);

        _sut.AdvanceItemCompletion(order.Id, 0, isExpoStation: false);
        Assert.True(_sut.AdvanceItemCompletion(order.Id, 0, isExpoStation: true));
        Assert.Equal(2, order.Items[0].CompletionStage);
        Assert.True(_sut.AdvanceItemCompletion(order.Id, 0, isExpoStation: true));
        Assert.Equal(1, order.Items[0].CompletionStage);
    }

    [Fact]
    public void ModifierTouch_UsesIndependentKitchenAndExpoStages()
    {
        var order = new KdsOrder
        {
            OrderNumber = "M1",
            Items = [new OrderItem { Name = "Burger", Modifiers = "No onion\nAdd cheese" }]
        };
        _sut.AddOrder(order);

        Assert.True(_sut.AdvanceModifierCompletion(order.Id, 0, 1, isExpoStation: false));
        Assert.Equal(new[] { 0, 1 }, order.Items[0].ModifierCompletionStages);
        Assert.Equal(0, order.Items[0].CompletionStage); // modifier never changes its parent

        Assert.False(_sut.AdvanceModifierCompletion(order.Id, 0, 0, isExpoStation: true));
        Assert.True(_sut.AdvanceModifierCompletion(order.Id, 0, 1, isExpoStation: true));
        Assert.Equal(new[] { 0, 2 }, order.Items[0].ModifierCompletionStages);
        Assert.False(_sut.AdvanceModifierCompletion(order.Id, 0, 1, isExpoStation: false));
        Assert.Equal(2, order.Items[0].ModifierCompletionStages[1]);
    }

    [Fact]
    public void CompletingEveryLine_DoesNotBumpTicket_ExplicitBumpStillRequired()
    {
        var order = new KdsOrder
        {
            OrderNumber = "ALL",
            Items =
            [
                new OrderItem { Name = "Burger", Modifiers = "No onion" },
                new OrderItem { Name = "Fries" }
            ]
        };
        _sut.AddOrder(order);

        _sut.AdvanceItemCompletion(order.Id, 0, isExpoStation: false);
        _sut.AdvanceModifierCompletion(order.Id, 0, 0, isExpoStation: false);
        _sut.AdvanceItemCompletion(order.Id, 1, isExpoStation: false);

        Assert.Contains(order, _sut.GetActiveOrders());
        Assert.Equal(OrderStatus.New, order.Status);

        _sut.BumpOrder(order.Id);
        Assert.DoesNotContain(order, _sut.GetActiveOrders());
    }

    // ── New: GetAllDayItems ──────────────────────────────────────────────────

    [Fact]
    public void GetAllDayItems_AggregatesAcrossOrders()
    {
        var o1 = new KdsOrder
        {
            OrderNumber = "1",
            Items = [new OrderItem { Name = "Burger", Quantity = 2 }, new OrderItem { Name = "Fries", Quantity = 1 }]
        };
        var o2 = new KdsOrder
        {
            OrderNumber = "2",
            Items = [new OrderItem { Name = "Burger", Quantity = 1 }]
        };
        _sut.AddOrder(o1);
        _sut.AddOrder(o2);

        var items = _sut.GetAllDayItems();
        var burger = items.First(i => i.Name == "Burger");
        Assert.Equal(3, burger.Count);
    }

    [Fact]
    public void GetAllDayItems_ExcludesBumpedItems()
    {
        var order = new KdsOrder
        {
            OrderNumber = "1",
            Items = [new OrderItem { Name = "Burger", Quantity = 1, IsBumped = true }]
        };
        _sut.AddOrder(order);

        var items = _sut.GetAllDayItems();
        Assert.Empty(items);
    }

    // ── New: AutoBump ────────────────────────────────────────────────────────

    [Fact]
    public void AutoBump_BumpsOrdersOverThreshold()
    {
        // Create a service with AutoBumpSeconds = 60
        var settings = new KdsSettings { AutoBumpSeconds = 60 };
        var stub = new StubSettings2(settings);
        var svc = new OrderService(stub);

        var old = new KdsOrder
        {
            OrderNumber = "OLD",
            CreatedAt   = DateTime.UtcNow.AddSeconds(-120),
            Items       = [new OrderItem { Name = "Item" }]
        };
        var fresh = new KdsOrder
        {
            OrderNumber = "NEW",
            CreatedAt   = DateTime.UtcNow.AddSeconds(-10),
            Items       = [new OrderItem { Name = "Item" }]
        };
        svc.AddOrder(old);
        svc.AddOrder(fresh);

        var active = svc.GetActiveOrders();

        Assert.Single(active);
        Assert.Equal("NEW", active[0].OrderNumber);
        Assert.Equal(OrderStatus.Completed, old.Status);
    }
}

file sealed class StubSettings2(KdsSettings s) : ISettingsService
{
    public KdsSettings Current => s;
    public void Save() { }
    public void Reload() { }
}
