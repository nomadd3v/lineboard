using System.Collections.ObjectModel;
using LineBoard.Core.Enums;
using LineBoard.Core.Layout;
using LineBoard.Core.Models;
using LineBoard.Core.Settings;
using LineBoard.Core.ViewModels;

namespace LineBoard.Tests;

/// <summary>
/// LEVER B (low-power Android TV devices): with RenderBudget.DeferTeardown a card that leaves the board is
/// retired in place (hidden), the live slots reconcile around it, a returning key revives it, and
/// PurgeRetired removes one per idle pass. Off (the default) removes at once, as before.
/// </summary>
public class DeferredTeardownTests : IDisposable
{
    private readonly KdsSettings _s = new();
    public DeferredTeardownTests() => RenderBudget.DeferTeardown = true;
    public void Dispose() => RenderBudget.DeferTeardown = false;

    private static KdsOrder Order(string number, int minutesAgo) => new()
    {
        OrderNumber = number, CreatedAt = DateTime.UtcNow.AddMinutes(-minutesAgo),
        Status = OrderStatus.New, Items = [new OrderItem { Name = "Burger" }],
    };

    private void Reconcile(ObservableCollection<OrderCardViewModel> target, params KdsOrder[] desired)
        => CardReconciler.ReconcileCards(target, desired.Select(CardPlan.Whole).ToList(), null, -1,
            new Dictionary<Guid, int>(), new Dictionary<Guid, int>(), desired.Length, _s);

    [Fact]
    public void Bump_RetiresInPlace_LiveSlotsReconcileAroundIt_PurgeRemovesIt()
    {
        var target = new ObservableCollection<OrderCardViewModel>();
        var (o1, o2, o3) = (Order("1", 3), Order("2", 2), Order("3", 1));
        Reconcile(target, o1, o2, o3);
        var (c1, c2, c3) = (target[0], target[1], target[2]);

        Reconcile(target, o1, o3);                 // o2 bumped
        Assert.Equal(3, target.Count);             // still there...
        Assert.True(c2.IsRetired);                 // ...but hidden
        Assert.Same(c1, target[0]); Assert.Same(c2, target[1]); Assert.Same(c3, target[2]);
        Assert.Equal(2, CardReconciler.TicketCount(target));

        var o4 = Order("4", 0);
        Reconcile(target, o1, o3, o4);             // arrival lands after the live cards, retired card untouched
        Assert.Equal(4, target.Count);
        Assert.Same(c3, target[2]);
        Assert.Equal("4", target[3].OrderNumber);
        Assert.False(target[3].IsRetired);

        Assert.False(CardReconciler.PurgeRetired(target));   // one retired: removed, none left
        Assert.Equal(3, target.Count);
        Assert.DoesNotContain(c2, target);
    }

    [Fact]
    public void Recall_RevivesTheRetiredCard_NoNewInstance()
    {
        var target = new ObservableCollection<OrderCardViewModel>();
        var (o1, o2) = (Order("1", 2), Order("2", 1));
        Reconcile(target, o1, o2);
        var c2 = target[1];
        Reconcile(target, o1);
        Assert.True(c2.IsRetired);
        Reconcile(target, o1, o2);                 // recalled
        Assert.Same(c2, target[1]);
        Assert.False(c2.IsRetired);
        Assert.Equal(2, target.Count);
    }

    [Fact]
    public void Purge_OnePerCall_ReportsMore()
    {
        var target = new ObservableCollection<OrderCardViewModel>();
        var (o1, o2, o3) = (Order("1", 3), Order("2", 2), Order("3", 1));
        Reconcile(target, o1, o2, o3);
        Reconcile(target, o2);
        Assert.Equal(2, target.Count(c => c.IsRetired));
        Assert.True(CardReconciler.PurgeRetired(target));
        Assert.False(CardReconciler.PurgeRetired(target));
        Assert.Single(target);
        Assert.Equal("2", target[0].OrderNumber);
    }

    [Fact]
    public void Off_RemovesAtOnce()
    {
        RenderBudget.DeferTeardown = false;
        var target = new ObservableCollection<OrderCardViewModel>();
        var (o1, o2) = (Order("1", 2), Order("2", 1));
        Reconcile(target, o1, o2);
        Reconcile(target, o1);
        Assert.Single(target);
    }
}
