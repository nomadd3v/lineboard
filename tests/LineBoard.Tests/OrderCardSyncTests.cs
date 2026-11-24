using System.ComponentModel;
using LineBoard.Core.Enums;
using LineBoard.Core.Models;
using LineBoard.Core.ViewModels;

namespace LineBoard.Tests;

/// <summary>
/// Locks the contract the incremental reconcile depends on: a RETAINED OrderCardViewModel can be
/// brought fully up to date via SyncFrom (numbering, thresholds, status, selection) without being
/// recreated, and only raises PropertyChanged for values that actually moved. This is what lets an
/// arrival cost ~1 new card + N cheap text notifies instead of N card rebuilds (the arrival wedge).
/// </summary>
public class OrderCardSyncTests
{
    private static KdsOrder MakeOrder(string number = "1", int minutesAgo = 0) => new()
    {
        OrderNumber = number,
        CreatedAt   = DateTime.UtcNow.AddMinutes(-minutesAgo),
        Items       = [new OrderItem { Name = "Burger" }],
    };

    private static List<string> Track(INotifyPropertyChanged vm)
    {
        var names = new List<string>();
        vm.PropertyChanged += (_, e) => names.Add(e.PropertyName!);
        return names;
    }

    [Fact]
    public void SyncFrom_UpdatesNumbering_InPlace()
    {
        var vm = new OrderCardViewModel(MakeOrder(), cardNumber: 3, totalCards: 5);
        var raised = Track(vm);

        // An arrival renumbers every card: this one shifts 3/5 → 4/6.
        vm.SyncFrom(isSelected: false, scrollOffset: 0, selectedItemIndex: -1,
            cardNumber: 4, totalCards: 6, warningMinutes: 5, overdueMinutes: 10, isTwoTouchBump: false);

        Assert.Equal(4, vm.CardNumber);
        Assert.Equal(6, vm.TotalCards);
        Assert.Equal("4/6", vm.CardPositionDisplay);
        Assert.Contains(nameof(vm.CardPositionDisplay), raised);
    }

    [Fact]
    public void SyncFrom_NoChange_RaisesNothing()
    {
        var vm = new OrderCardViewModel(MakeOrder(), isSelected: true, cardNumber: 2, totalCards: 4);
        var raised = Track(vm);

        // Re-sync with identical state — the common per-tick case for an unchanged card. Must be free.
        vm.SyncFrom(isSelected: true, scrollOffset: 0, selectedItemIndex: -1,
            cardNumber: 2, totalCards: 4, warningMinutes: 5, overdueMinutes: 10, isTwoTouchBump: false);

        Assert.Empty(raised);
    }

    [Fact]
    public void SyncFrom_UpdatesWarningOverdue_WhenThresholdsChange()
    {
        var order = MakeOrder(minutesAgo: 6);                       // 6 min old
        var vm = new OrderCardViewModel(order, warningMinutes: 5, overdueMinutes: 10);
        Assert.True(vm.IsWarning);                                  // 6 ≥ 5 warn, < 10 overdue
        Assert.False(vm.IsOverdue);

        // Operator tightens overdue to 5 min via settings → this card is now overdue, in place.
        var raised = Track(vm);
        vm.SyncFrom(isSelected: false, scrollOffset: 0, selectedItemIndex: -1,
            cardNumber: 1, totalCards: 1, warningMinutes: 3, overdueMinutes: 5, isTwoTouchBump: false);

        Assert.True(vm.IsOverdue);
        Assert.False(vm.IsWarning);
        Assert.Contains(nameof(vm.IsOverdue), raised);
        Assert.Contains(nameof(vm.IsWarning), raised);
    }

    [Fact]
    public void SyncFrom_ReflectsStatusChange_OnSharedOrder()
    {
        var order = MakeOrder();
        var vm = new OrderCardViewModel(order, isTwoTouchBump: true);
        Assert.False(vm.IsInProgress);
        Assert.False(vm.IsMarked);

        // OrderService mutates the shared KdsOrder (mark in-progress). The card can't observe the
        // POCO directly, so SyncFrom must pick the change up and re-notify status-derived bindings.
        order.Status = OrderStatus.InProgress;
        var raised = Track(vm);
        vm.SyncFrom(isSelected: false, scrollOffset: 0, selectedItemIndex: -1,
            cardNumber: 1, totalCards: 1, warningMinutes: 5, overdueMinutes: 10, isTwoTouchBump: true);

        Assert.True(vm.IsInProgress);
        Assert.True(vm.IsMarked);                                  // two-touch amber state
        Assert.Contains(nameof(vm.IsInProgress), raised);
        Assert.Contains(nameof(vm.IsMarked), raised);
    }

    [Fact]
    public void SyncFrom_UpdatesSelection_InPlace()
    {
        var vm = new OrderCardViewModel(MakeOrder(), isSelected: false);
        var raised = Track(vm);

        vm.SyncFrom(isSelected: true, scrollOffset: 0, selectedItemIndex: -1,
            cardNumber: 1, totalCards: 1, warningMinutes: 5, overdueMinutes: 10, isTwoTouchBump: false);

        Assert.True(vm.IsSelected);
        Assert.Contains(nameof(vm.IsSelected), raised);
    }

    [Fact]
    public void RetainedCard_RefreshesDistinctKitchenAndExpoLineProperties()
    {
        var order = new KdsOrder
        {
            OrderNumber = "STAGES",
            Items = [new OrderItem { Name = "Burger", Modifiers = "No onion" }]
        };
        var vm = new OrderCardViewModel(order);
        var itemLine = vm.AllItems[0];
        var modifierLine = itemLine.Modifiers[0];
        var itemRaised = Track(itemLine);
        var modifierRaised = Track(modifierLine);

        order.Items[0].CompletionStage = 1;
        order.Items[0].ModifierCompletionStages.Add(2);
        vm.UpdateState(false, 0, -1);

        Assert.True(itemLine.IsKitchenDone);
        Assert.False(itemLine.IsExpoVerified);
        Assert.Equal("KITCHEN DONE", itemLine.StageDisplay);
        Assert.False(modifierLine.IsKitchenDone);
        Assert.True(modifierLine.IsExpoVerified);
        Assert.Equal("EXPO VERIFIED", modifierLine.StageDisplay);
        Assert.Contains(nameof(itemLine.IsKitchenDone), itemRaised);
        Assert.Contains(nameof(modifierLine.IsExpoVerified), modifierRaised);
    }

    [Fact]
    public void HybridCopy_MatchesApprovedCardHeaderStatusAndKitchenBumpState()
    {
        var order = new KdsOrder
        {
            OrderNumber = "1042", Destination = "A2", Status = OrderStatus.InProgress,
            Items = [new OrderItem { Name = "Guacamole", CompletionStage = 1 }]
        };
        var vm = new OrderCardViewModel(order, stationRole: "Kitchen");

        Assert.Equal("ORDER 1042 • A2", vm.OrderHeaderDisplay);
        Assert.Equal("A2", vm.CompactHeaderDisplay);   // narrow-card band: destination outranks the number
        Assert.Equal("IN PROGRESS", vm.StatusDisplay);
        Assert.Equal("BUMP ORDER", vm.BumpTitleDisplay);
        Assert.True(vm.CanBumpOrder);
        Assert.Equal("READY TO BUMP", vm.BumpHelperDisplay);
    }

    [Fact]
    public void ExpoBumpHelper_WaitsForVerificationThenBecomesReady()
    {
        var item = new OrderItem
        {
            Name = "Burrito", Modifiers = "Black Beans\nExtra Cheese", CompletionStage = 1,
            ModifierCompletionStages = [1, 1]
        };
        // The expo two-stage gate only applies with RequireAllItemsToBump ON; the shipping
        // default is one-tap bump (see CanBumpOrder_OrderWithIncompleteItem_IsBumpable_ByDefault).
        var vm = new OrderCardViewModel(new KdsOrder { OrderNumber = "1043", Items = [item] },
            stationRole: "eXpO", requireAllItemsToBump: true);

        Assert.True(vm.IsExpoStation);
        Assert.True(vm.AllLinesKitchenDone);
        Assert.False(vm.CanBumpOrder);
        Assert.Equal("AWAITING EXPO VERIFICATION", vm.BumpHelperDisplay);

        item.CompletionStage = 2;
        item.ModifierCompletionStages = [2, 2];
        vm.SyncFrom(false, 0, -1, 1, 1, 5, 10, false, "Expo", requireAllItemsToBump: true);
        Assert.True(vm.CanBumpOrder);
        Assert.Equal("READY TO BUMP", vm.BumpHelperDisplay);
    }

    [Fact]
    public void RushCard_ExposesRushInsteadOfContradictoryActiveHeader()
    {
        var order = MakeOrder();
        order.Priority = OrderPriority.Rush;
        var vm = new OrderCardViewModel(order);
        Assert.Equal("RUSH", vm.StatusDisplay);
        Assert.True(vm.ShowStatusHeader);
    }

    [Theory]
    [InlineData("REMAKE special", null)]
    [InlineData("Burger", "no onion\nKitchen ReMake")]
    public void RemakeWord_InItemOrModifier_EnablesAttentionAnimation(string name, string? modifiers)
    {
        var order = new KdsOrder
        {
            OrderNumber = "1050",
            Items = [new OrderItem { Name = name, Modifiers = modifiers }]
        };

        Assert.True(new OrderCardViewModel(order).HasRemake);
    }

    // ── An item-less order must stay bumpable ────────────────────────────────────────────
    // A ticket whose lines were all filtered out (or a header-only test print) renders a card
    // with zero items. The AllLines* guards require Items.Count > 0, so without the explicit
    // empty case CanBumpOrder is false forever and a touch-only skin's footer button — the only
    // way to clear that card — stays disabled. Live board, 2026-08-26.

    [Fact]
    public void CanBumpOrder_ItemLessOrder_IsBumpable()
    {
        var order = new KdsOrder { OrderNumber = "11", CreatedAt = DateTime.UtcNow, Items = [] };
        var vm    = new OrderCardViewModel(order);

        Assert.True(vm.CanBumpOrder);
        Assert.Equal("READY TO BUMP", vm.BumpHelperDisplay);
    }

    // RequireAllItemsToBump gates the expo workflow. OFF (the default) one tap clears the ticket;
    // ON every item must be checked first. the owner, 2026-08-26.

    [Fact]
    public void CanBumpOrder_OrderWithIncompleteItem_IsNotBumpable_WhenAllItemsRequired()
    {
        var order = new KdsOrder
        {
            OrderNumber = "12",
            CreatedAt   = DateTime.UtcNow,
            Items       = [new OrderItem { Name = "Burger", CompletionStage = 0 }],
        };
        var vm = new OrderCardViewModel(order, requireAllItemsToBump: true);

        Assert.False(vm.CanBumpOrder);
        Assert.Equal("COMPLETE ALL ITEMS TO BUMP", vm.BumpHelperDisplay);
    }

    [Fact]
    public void CanBumpOrder_OrderWithIncompleteItem_IsBumpable_ByDefault()
    {
        var order = new KdsOrder
        {
            OrderNumber = "13",
            CreatedAt   = DateTime.UtcNow,
            Items       = [new OrderItem { Name = "Burger", CompletionStage = 0 }],
        };
        var vm = new OrderCardViewModel(order);

        Assert.True(vm.CanBumpOrder);
        Assert.Equal("READY TO BUMP", vm.BumpHelperDisplay);
    }

    [Fact]
    public void SyncFrom_TogglingRequireAllItems_RenotifiesBumpState()
    {
        var order = new KdsOrder
        {
            OrderNumber = "14",
            CreatedAt   = DateTime.UtcNow,
            Items       = [new OrderItem { Name = "Burger", CompletionStage = 0 }],
        };
        var vm    = new OrderCardViewModel(order);
        var names = Track(vm);

        vm.SyncFrom(isSelected: false, scrollOffset: 0, selectedItemIndex: -1,
            cardNumber: 1, totalCards: 1, warningMinutes: 5, overdueMinutes: 10,
            isTwoTouchBump: false, stationRole: "Kitchen", requireAllItemsToBump: true);

        Assert.False(vm.CanBumpOrder);
        Assert.Contains(nameof(vm.CanBumpOrder), names);
    }
}
