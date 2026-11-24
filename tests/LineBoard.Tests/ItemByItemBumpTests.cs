using LineBoard.Core.Enums;
using LineBoard.Core.Models;
using LineBoard.Core.Relay;
using LineBoard.Core.Services;
using LineBoard.Core.Settings;

namespace LineBoard.Tests;

file sealed class StubSettings : ISettingsService
{
    public KdsSettings Current { get; } = new();
    public void Save() { }
    public void Reload() { }
}

// ITEM-BY-ITEM BUMP (the owner, 2026-10-18): Bump Item strikes lines top-down; the last open line
// completes the ticket with no confirm step, and Recall brings it back with that line open.
public class ItemByItemBumpTests
{
    private readonly ISettingsService _settings = new StubSettings();
    private readonly OrderService _sut;

    public ItemByItemBumpTests() => _sut = new OrderService(_settings);

    private static KdsOrder ThreeItems(string number = "100") => new()
    {
        OrderNumber = number,
        Items = [new OrderItem { Name = "Burger" }, new OrderItem { Name = "Fries" }, new OrderItem { Name = "Shake" }]
    };

    [Fact]
    public void Default_IsOff()
    {
        Assert.False(new KdsSettings().ItemByItemBump);
    }

    [Fact]
    public void Setting_RoundTripsThroughJson_AsItemByItemBump()
    {
        var path = Path.Combine(Path.GetTempPath(), $"lineboard-ibib-{Guid.NewGuid():N}.json");
        try
        {
            var s = new SettingsService(path);
            s.Current.ItemByItemBump = true;
            s.Save();
            Assert.Contains("\"ItemByItemBump\": true", File.ReadAllText(path));
            Assert.True(new SettingsService(path).Current.ItemByItemBump);
        }
        finally { File.Delete(path); File.Delete(path + ".bak"); }
    }

    [Fact]
    public void Off_AllItemsBumped_TicketStaysUp()
    {
        var o = ThreeItems();
        _sut.AddOrder(o);
        for (int i = 0; i < 3; i++) _sut.BumpItem(o.Id, i);

        Assert.Single(_sut.GetActiveOrders());
        Assert.All(o.Items, i => Assert.True(i.IsBumped));
        Assert.NotEqual(OrderStatus.Completed, o.Status);
    }

    [Fact]
    public void On_BumpingTheLastOpenLine_CompletesTheTicket()
    {
        _settings.Current.ItemByItemBump = true;
        var o = ThreeItems();
        _sut.AddOrder(o);

        _sut.BumpItem(o.Id, 0);
        _sut.BumpItem(o.Id, 1);
        Assert.Single(_sut.GetActiveOrders());          // not yet: one line still open

        _sut.BumpItem(o.Id, 2);
        Assert.Empty(_sut.GetActiveOrders());
        Assert.Equal(OrderStatus.Completed, o.Status);
        Assert.NotNull(o.BumpedAt);
    }

    [Fact]
    public void On_Recall_RestoresTicketWithTheLastLineOpen()
    {
        _settings.Current.ItemByItemBump = true;
        var o = ThreeItems();
        _sut.AddOrder(o);
        for (int i = 0; i < 3; i++) _sut.BumpItem(o.Id, i);

        _sut.RecallLastBumped();

        var back = Assert.Single(_sut.GetActiveOrders());
        Assert.Equal(OrderStatus.InProgress, back.Status);
        Assert.True(back.Items[0].IsBumped);
        Assert.True(back.Items[1].IsBumped);
        Assert.False(back.Items[2].IsBumped);
        Assert.Equal(0, back.Items[2].CompletionStage);
        Assert.Equal(2, OrderService.NextItemToBump(back));

        // One more bump finishes it again, and a second recall still undoes just that line.
        _sut.BumpItem(back.Id, 2);
        Assert.Empty(_sut.GetActiveOrders());
        _sut.RecallLastBumped();
        Assert.False(Assert.Single(_sut.GetActiveOrders()).Items[2].IsBumped);
    }

    [Fact]
    public void On_FinishingLineOutOfOrder_RecallReopensThatLine()
    {
        _settings.Current.ItemByItemBump = true;
        var o = ThreeItems();
        _sut.AddOrder(o);
        _sut.BumpItem(o.Id, 2);
        _sut.BumpItem(o.Id, 0);
        _sut.BumpItem(o.Id, 1);                          // this one finished the ticket

        _sut.RecallLastBumped();

        var back = Assert.Single(_sut.GetActiveOrders());
        Assert.True(back.Items[0].IsBumped);
        Assert.False(back.Items[1].IsBumped);
        Assert.True(back.Items[2].IsBumped);
    }

    [Fact]
    public void On_WholeTicketBump_RecallStillReturnsItAsItWas()
    {
        _settings.Current.ItemByItemBump = true;
        var o = ThreeItems();
        _sut.AddOrder(o);
        _sut.BumpItem(o.Id, 0);
        _sut.BumpOrder(o.Id);                            // ordinary BUMP, not the last line

        _sut.RecallLastBumped();

        var back = Assert.Single(_sut.GetActiveOrders());
        Assert.True(back.Items[0].IsBumped);
        Assert.False(back.Items[1].IsBumped);
        Assert.False(back.Items[2].IsBumped);
    }

    [Fact]
    public void Off_Recall_IsUnchanged()
    {
        var o = ThreeItems();
        _sut.AddOrder(o);
        for (int i = 0; i < 3; i++) _sut.BumpItem(o.Id, i);
        _sut.BumpOrder(o.Id);

        _sut.RecallLastBumped();

        Assert.All(Assert.Single(_sut.GetActiveOrders()).Items, i => Assert.True(i.IsBumped));
    }

    [Fact]
    public void On_ReBumpingAnAlreadyStruckLine_DoesNotCompleteTheTicket()
    {
        var o = ThreeItems();
        _sut.AddOrder(o);
        for (int i = 0; i < 3; i++) _sut.BumpItem(o.Id, i);   // struck with the setting OFF
        _settings.Current.ItemByItemBump = true;

        _sut.BumpItem(o.Id, 2);                              // a repeat of an old command

        Assert.Single(_sut.GetActiveOrders());
    }

    [Fact]
    public void On_VoidedLinesCountAsDone_AndAreSkipped()
    {
        _settings.Current.ItemByItemBump = true;
        var o = ThreeItems();
        o.Items[1].IsVoided = true;
        _sut.AddOrder(o);

        Assert.Equal(0, OrderService.NextItemToBump(o));
        _sut.BumpItem(o.Id, 0);
        Assert.Equal(2, OrderService.NextItemToBump(o));
        _sut.BumpItem(o.Id, 2);

        Assert.Empty(_sut.GetActiveOrders());
    }

    [Fact]
    public void On_RecallRestoresTheLinesPriorStage()
    {
        _settings.Current.ItemByItemBump = true;
        var o = ThreeItems();
        _sut.AddOrder(o);
        _sut.BumpItem(o.Id, 0);
        _sut.BumpItem(o.Id, 1);
        _sut.AdvanceItemCompletion(o.Id, 2, isExpoStation: false);   // kitchen marks it ...
        _sut.AdvanceItemCompletion(o.Id, 2, isExpoStation: false);   // ... and un-marks it
        Assert.Single(_sut.GetActiveOrders());                       // touch never completes
        _sut.BumpItem(o.Id, 2);

        _sut.RecallLastBumped();

        var line = Assert.Single(_sut.GetActiveOrders()).Items[2];
        Assert.False(line.IsBumped);
        Assert.Equal(0, line.CompletionStage);
    }

    [Fact]
    public void Relay_BumpItem_GoesThroughTheSameRule()
    {
        _settings.Current.ItemByItemBump = true;
        var o = ThreeItems();
        _sut.AddOrder(o);

        for (int i = 0; i < 3; i++)
            Assert.True(BoardRelay.ApplyCommand(
                new BoardCommand { Op = BoardOps.BumpItem, OrderId = o.Id, ItemIndex = i }, _sut, false));
        Assert.Empty(_sut.GetActiveOrders());

        Assert.True(BoardRelay.ApplyCommand(new BoardCommand { Op = BoardOps.Recall }, _sut, false));
        Assert.False(Assert.Single(_sut.GetActiveOrders()).Items[2].IsBumped);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void BrowserBoard_LastLine_DropsTheCardAtOnce_OnlyWhenTheKdsHasItOn(bool on)
    {
        var board = new RemoteBoard();
        var sent = new List<BoardCommand>();
        board.Sender = cmd => { sent.Add(cmd); return true; };
        var o = ThreeItems();
        board.ApplySnapshot(BoardRelayJson.DeserializeSnapshot(BoardRelayJson.Serialize(new BoardSnapshot
        {
            ServerNowUtc = DateTime.UtcNow,
            Orders = [o],
            Settings = new KdsSettings { ItemByItemBump = on },
        }))!);

        for (int i = 0; i < 3; i++) board.Orders.BumpItem(o.Id, i);

        Assert.Equal(3, sent.Count(c => c.Op == BoardOps.BumpItem));
        Assert.DoesNotContain(sent, c => c.Op == BoardOps.Bump);      // the KDS completes it, not a 2nd command
        Assert.Equal(on ? 0 : 1, board.Orders.GetActiveOrders().Count);
    }

    // ── Board (KdsViewModel) ─────────────────────────────────────────────────

    [Fact]
    public void Board_On_BumpItemKey_WalksTopDownThenClearsTheTicket()
    {
        var (vm, orders, settings) = CarryOverTests.NewBoard();
        settings.Current.ItemByItemBump = true;
        var a = ThreeItems("1");
        var b = ThreeItems("2");
        b.CreatedAt = a.CreatedAt.AddSeconds(1);
        orders.AddOrder(a);
        orders.AddOrder(b);
        vm.RefreshBoard();                                   // selects the first card, no line focus

        vm.HandleAction(KdsAction.BumpItem);
        Assert.True(a.Items[0].IsBumped);
        Assert.False(a.Items[1].IsBumped);
        vm.HandleAction(KdsAction.BumpItem);
        Assert.True(a.Items[1].IsBumped);
        Assert.Equal(2, orders.GetActiveOrders().Count);

        vm.HandleAction(KdsAction.BumpItem);                 // last line: ticket clears at once
        Assert.Equal(OrderStatus.Completed, a.Status);
        Assert.Equal(b.Id, Assert.Single(orders.GetActiveOrders()).Id);

        vm.HandleAction(KdsAction.Recall);                   // Back: one line open again
        var back = orders.GetOrder(a.Id);
        Assert.NotNull(back);
        Assert.False(back!.Items[2].IsBumped);
        Assert.True(back.Items[1].IsBumped);
    }

    [Fact]
    public void Board_On_FullyStruckTicket_OneMorePressFinishesIt()
    {
        var (vm, orders, settings) = CarryOverTests.NewBoard();
        var a = ThreeItems("1");
        orders.AddOrder(a);
        for (int i = 0; i < 3; i++) orders.BumpItem(a.Id, i);   // struck while the setting was OFF
        settings.Current.ItemByItemBump = true;
        vm.RefreshBoard();

        vm.HandleAction(KdsAction.BumpItem);

        Assert.Empty(orders.GetActiveOrders());
    }

    [Fact]
    public void Board_Off_BumpItemWithoutLineFocus_DoesNothing()
    {
        var (vm, orders, _) = CarryOverTests.NewBoard();
        var a = ThreeItems("1");
        orders.AddOrder(a);
        vm.RefreshBoard();

        vm.HandleAction(KdsAction.BumpItem);

        Assert.All(a.Items, i => Assert.False(i.IsBumped));
        Assert.Single(orders.GetActiveOrders());
    }
}
