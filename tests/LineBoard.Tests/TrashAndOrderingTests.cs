using LineBoard.Core.Enums;
using LineBoard.Core.Models;
using LineBoard.Core.Services;
using LineBoard.Core.Settings;

namespace LineBoard.Tests;

// Settings stub whose values can be tuned per-test (auto-bump, etc.).
file sealed class TunableSettings : ISettingsService
{
    public KdsSettings Current { get; } = new();
    public void Save() { }
    public void Reload() { }
}

/// <summary>
/// Coverage for the trash/restore lifecycle, ordering invariants (In-Progress-first,
/// Rush, arrival), and auto-bump — the behaviour paths added in the feature pass.
/// </summary>
public class TrashAndOrderingTests
{
    private static readonly DateTime T0 = new(2026, 6, 26, 12, 0, 0, DateTimeKind.Utc);

    private static KdsOrder Make(string number, OrderPriority priority = OrderPriority.Normal,
        int arrivalSeconds = 0)
        => new()
        {
            OrderNumber = number,
            Priority = priority,
            CreatedAt = T0.AddSeconds(arrivalSeconds),
            Items = [new OrderItem { Name = "Burger" }]
        };

    private static OrderService NewService(out KdsSettings settings)
    {
        var stub = new TunableSettings();
        settings = stub.Current;
        return new OrderService(stub);
    }

    // ── Trash / restore ───────────────────────────────────────────────────────

    [Fact]
    public void DeleteOrder_MovesToTrash_AndOutOfActive()
    {
        var svc = NewService(out _);
        var o = Make("100");
        svc.AddOrder(o);

        svc.DeleteOrder(o.Id);

        Assert.Empty(svc.GetActiveOrders());
        Assert.Single(svc.GetDeletedOrders());
        Assert.Equal("100", svc.GetDeletedOrders()[0].OrderNumber);
        Assert.Equal(OrderStatus.Cancelled, o.Status);
    }

    [Fact]
    public void RestoreDeleted_ReturnsToActiveAsNew()
    {
        var svc = NewService(out _);
        var o = Make("101");
        svc.AddOrder(o);
        svc.DeleteOrder(o.Id);

        svc.RestoreDeleted(o.Id);

        Assert.Single(svc.GetActiveOrders());
        Assert.Empty(svc.GetDeletedOrders());
        Assert.Equal(OrderStatus.New, o.Status);
        Assert.Equal(o.Id, svc.GetActiveOrders()[0].Id);
    }

    [Fact]
    public void RestoreDeleted_UnknownId_IsNoOp()
    {
        var svc = NewService(out _);
        svc.RestoreDeleted(Guid.NewGuid());          // must not throw
        Assert.Empty(svc.GetActiveOrders());
        Assert.Empty(svc.GetDeletedOrders());
    }

    [Fact]
    public void ClearDeleted_EmptiesTrashOnly()
    {
        var svc = NewService(out _);
        var a = Make("1"); var b = Make("2");
        svc.AddOrder(a); svc.AddOrder(b);
        svc.DeleteOrder(a.Id);
        svc.DeleteOrder(b.Id);
        Assert.Equal(2, svc.GetDeletedOrders().Count);

        svc.ClearDeleted();

        Assert.Empty(svc.GetDeletedOrders());
        Assert.Empty(svc.GetActiveOrders());
    }

    // ── Ordering invariants ─────────────────────────────────────────────────────

    [Fact]
    public void InProgress_SortsBeforeNew_RegardlessOfArrival()
    {
        var svc = NewService(out _);
        var first  = Make("A", arrivalSeconds: 0);
        var second = Make("B", arrivalSeconds: 10);
        svc.AddOrder(first);
        svc.AddOrder(second);

        svc.UpdateStatus(second.Id, OrderStatus.InProgress);   // mark the later one

        var active = svc.GetActiveOrders();
        Assert.Equal("B", active[0].OrderNumber);              // in-progress pinned first
        Assert.Equal("A", active[1].OrderNumber);
    }

    [Fact]
    public void InProgress_BeatsRush()
    {
        var svc = NewService(out _);
        var inprog = Make("IP", OrderPriority.Normal, arrivalSeconds: 0);
        var rush   = Make("RU", OrderPriority.Rush,   arrivalSeconds: 10);
        svc.AddOrder(inprog);
        svc.AddOrder(rush);
        svc.UpdateStatus(inprog.Id, OrderStatus.InProgress);

        var active = svc.GetActiveOrders();
        Assert.Equal("IP", active[0].OrderNumber);   // in-progress first
        Assert.Equal("RU", active[1].OrderNumber);   // then rush
    }

    [Fact]
    public void Rush_JumpsAheadOfEarlierNormal()
    {
        var svc = NewService(out _);
        var normalEarly = Make("N", OrderPriority.Normal, arrivalSeconds: 0);
        var rushLate    = Make("R", OrderPriority.Rush,   arrivalSeconds: 30);
        svc.AddOrder(normalEarly);
        svc.AddOrder(rushLate);

        var active = svc.GetActiveOrders();
        Assert.Equal("R", active[0].OrderNumber);
        Assert.Equal("N", active[1].OrderNumber);
    }

    [Fact]
    public void NewOrders_KeepArrivalOrder()
    {
        var svc = NewService(out _);
        svc.AddOrder(Make("A", arrivalSeconds: 0));
        svc.AddOrder(Make("B", arrivalSeconds: 1));
        svc.AddOrder(Make("C", arrivalSeconds: 2));

        var active = svc.GetActiveOrders();
        Assert.Equal(new[] { "A", "B", "C" }, active.Select(o => o.OrderNumber).ToArray());
    }

    // ── Auto-bump ───────────────────────────────────────────────────────────────

    [Fact]
    public void AutoBump_RemovesOrdersPastThreshold()
    {
        var svc = NewService(out var settings);
        settings.AutoBumpSeconds = 5;
        // CreatedAt is 10 min in the past → Elapsed >> 5s.
        var stale = new KdsOrder
        {
            OrderNumber = "OLD",
            CreatedAt = DateTime.UtcNow.AddSeconds(-600),
            Items = [new OrderItem { Name = "x" }]
        };
        svc.AddOrder(stale);

        var active = svc.GetActiveOrders();   // triggers the auto-bump sweep

        Assert.Empty(active);
        Assert.Equal(OrderStatus.Completed, stale.Status);
    }

    [Fact]
    public void AutoBump_KeepsFreshOrders()
    {
        var svc = NewService(out var settings);
        settings.AutoBumpSeconds = 300;
        var fresh = new KdsOrder
        {
            OrderNumber = "NEW",
            CreatedAt = DateTime.UtcNow,          // 0s elapsed
            Items = [new OrderItem { Name = "x" }]
        };
        svc.AddOrder(fresh);

        Assert.Single(svc.GetActiveOrders());
    }

    [Fact]
    public void AutoBump_Disabled_WhenZero()
    {
        var svc = NewService(out var settings);
        settings.AutoBumpSeconds = 0;     // off
        var old = new KdsOrder
        {
            OrderNumber = "OLD",
            CreatedAt = DateTime.UtcNow.AddSeconds(-99999),
            Items = [new OrderItem { Name = "x" }]
        };
        svc.AddOrder(old);

        Assert.Single(svc.GetActiveOrders());     // never auto-bumped
    }

    // ── Bump lifecycle + all-day tally (perf fix: bumped orders leave the active set) ──

    [Fact]
    public void Bump_RemovesFromActive_ThenRecall_Restores()
    {
        var svc = NewService(out _);
        var o = Make("500");
        svc.AddOrder(o);

        svc.BumpOrder(o.Id);
        Assert.Empty(svc.GetActiveOrders());                 // dropped from the working set

        svc.RecallLastBumped();
        Assert.Single(svc.GetActiveOrders());                // brought back
        Assert.Equal(OrderStatus.InProgress, o.Status);
    }

    [Fact]
    public void AllDayItems_DoesNotDoubleCount_AfterBump()
    {
        var svc = NewService(out _);
        var o = new KdsOrder { OrderNumber = "600", Items = [new OrderItem { Name = "Burger", Quantity = 2 }] };
        svc.AddOrder(o);
        Assert.Equal(2, svc.GetAllDayItems().Single(x => x.Name == "Burger").Count);

        svc.BumpOrder(o.Id);
        // was double-counted (4) before the fix — completed order sat in both lists.
        Assert.Equal(2, svc.GetAllDayItems().Single(x => x.Name == "Burger").Count);
    }

    [Fact]
    public void ManyBumped_ActiveStaysEmpty_TallyCountsEachOnce()
    {
        var svc = NewService(out _);
        for (int i = 0; i < 20; i++)
        {
            var o = new KdsOrder { OrderNumber = i.ToString(), Items = [new OrderItem { Name = "Taco", Quantity = 1 }] };
            svc.AddOrder(o);
            svc.BumpOrder(o.Id);
        }

        Assert.Empty(svc.GetActiveOrders());                                          // nothing lingers active
        Assert.Equal(20, svc.GetAllDayItems().Single(x => x.Name == "Taco").Count);   // 20 tacos, once each
    }
}
