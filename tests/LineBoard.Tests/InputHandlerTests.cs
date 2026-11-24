using LineBoard.Core.Enums;
using LineBoard.Core.Models;
using LineBoard.Core.Services;
using LineBoard.Core.Settings;
using LineBoard.Core.ViewModels;

namespace LineBoard.Tests;

file sealed class StubSettings : ISettingsService
{
    public KdsSettings Current { get; } = new();
    public void Save() { }
    public void Reload() { }
}

public class InputHandlerTests
{
    private readonly OrderService _orderService = new(new StubSettings());

    private static KdsOrder MakeOrder(string number = "100", OrderPriority priority = OrderPriority.Normal,
        int minutesAgo = 0) => new()
    {
        OrderNumber = number,
        Priority    = priority,
        CreatedAt   = DateTime.UtcNow.AddMinutes(-minutesAgo),
        Items       = [new OrderItem { Name = "Burger" }, new OrderItem { Name = "Fries" }]
    };

    // ── Selection ────────────────────────────────────────────────────────────

    [Fact]
    public void BumpSelected_CompletesFirstOrder_WhenNoneExplicitlySelected()
    {
        var o1 = MakeOrder("1");
        var o2 = MakeOrder("2");
        _orderService.AddOrder(o1);
        _orderService.AddOrder(o2);

        // Simulate: service selects first automatically, then bumps it
        _orderService.BumpOrder(o1.Id);

        Assert.Single(_orderService.GetActiveOrders());
        Assert.Equal("2", _orderService.GetActiveOrders()[0].OrderNumber);
    }

    [Fact]
    public void DeleteOrder_MovesToDeletedList()
    {
        var order = MakeOrder();
        _orderService.AddOrder(order);

        _orderService.DeleteOrder(order.Id);

        Assert.Empty(_orderService.GetActiveOrders());
        Assert.Single(_orderService.GetDeletedOrders());
        Assert.Equal(OrderStatus.Cancelled, _orderService.GetDeletedOrders()[0].Status);
    }

    [Fact]
    public void DeleteOrder_IgnoresUnknownId()
    {
        _orderService.DeleteOrder(Guid.NewGuid()); // should not throw
    }

    [Fact]
    public void GetDeletedOrders_ReturnsAllDeleted()
    {
        var o1 = MakeOrder("1");
        var o2 = MakeOrder("2");
        _orderService.AddOrder(o1);
        _orderService.AddOrder(o2);

        _orderService.DeleteOrder(o1.Id);
        _orderService.DeleteOrder(o2.Id);

        Assert.Equal(2, _orderService.GetDeletedOrders().Count);
    }

    // ── Scroll / VisibleItems ────────────────────────────────────────────────

    [Fact]
    public void AllItems_ReturnsEveryItem_AndScrollButtonsReflectLength()
    {
        var order = new KdsOrder
        {
            OrderNumber = "1",
            Items = Enumerable.Range(1, 10)
                .Select(i => new OrderItem { Name = $"Item {i}" })
                .ToList()
        };

        // The ListBox owns scrolling now, so AllItems is the full, un-windowed list.
        var vm = new OrderCardViewModel(order, scrollOffset: 0);

        Assert.Equal(10, vm.AllItems.Count);
        Assert.Equal("Item 1", vm.AllItems[0].Item.Name);
        Assert.False(vm.CanScrollUp);
        Assert.True(vm.CanScrollDown);
    }

    [Fact]
    public void ScrollOffset_DrivesScrollButtonState()
    {
        var order = new KdsOrder
        {
            OrderNumber = "1",
            Items = Enumerable.Range(1, 10)
                .Select(i => new OrderItem { Name = $"Item {i}" })
                .ToList()
        };

        var vm = new OrderCardViewModel(order, scrollOffset: 3);

        Assert.True(vm.CanScrollUp);     // scrolled down from the top
        Assert.False(vm.CanScrollDown);  // 10 items, window 8, offset 3 → last window on screen
    }

    [Fact]
    public void AllItems_AllPresent_WhenFewItems()
    {
        var order = MakeOrder();
        var vm = new OrderCardViewModel(order);

        Assert.Equal(2, vm.AllItems.Count);
        Assert.False(vm.CanScrollUp);
        Assert.False(vm.CanScrollDown);
    }

    [Fact]
    public void AllItems_IsStableReference_AndReflectsBumpAfterRefresh()
    {
        var order = MakeOrder();               // 2 items
        var vm = new OrderCardViewModel(order);

        var before = vm.AllItems;              // capture the reference
        Assert.False(vm.AllItems[0].IsBumped);

        order.Items[0].IsBumped = true;        // model-side bump (as OrderService.BumpItem does)
        vm.UpdateState(isSelected: true, scrollOffset: 0, selectedItemIndex: 0);  // in-place, no rebind

        Assert.Same(before, vm.AllItems);      // same list instance — the ListBox keeps its containers
        Assert.True(vm.AllItems[0].IsBumped);  // strike/opacity binding re-evaluates via the line's own notify
        Assert.Equal(1, vm.BumpedItemCount);
    }

    // ── Key map ──────────────────────────────────────────────────────────────

    [Fact]
    public void DefaultMappings_HasEntryForEveryAction()
    {
        var mappings = KdsSettings.DefaultMappings();
        foreach (var action in Enum.GetValues<KdsAction>())
            Assert.True(mappings.ContainsKey(action), $"No default key mapping for {action}");
    }

    [Fact]
    public void DefaultMappings_ValuesAreNonEmpty()
    {
        var mappings = KdsSettings.DefaultMappings();
        foreach (var (action, keyName) in mappings)
            Assert.False(string.IsNullOrWhiteSpace(keyName), $"Empty key name for {action}");
    }

    // ── Two-touch bump ───────────────────────────────────────────────────────

    [Fact]
    public void TwoTouchBump_FirstBump_SetsInProgress()
    {
        var order = MakeOrder();
        _orderService.AddOrder(order);

        // Simulate first bump with two-touch enabled: mark as InProgress
        _orderService.UpdateStatus(order.Id, OrderStatus.InProgress);

        Assert.Equal(OrderStatus.InProgress, order.Status);
        Assert.Single(_orderService.GetActiveOrders());
    }

    [Fact]
    public void TwoTouchBump_SecondBump_SetsCompleted()
    {
        var order = MakeOrder();
        _orderService.AddOrder(order);
        _orderService.UpdateStatus(order.Id, OrderStatus.InProgress);

        // Second bump completes the order
        _orderService.BumpOrder(order.Id);

        Assert.Equal(OrderStatus.Completed, order.Status);
        Assert.Empty(_orderService.GetActiveOrders());
    }

}
