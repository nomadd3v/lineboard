using System.ComponentModel;
using LineBoard.Core.Enums;
using LineBoard.Core.Models;
using LineBoard.Core.Services;
using LineBoard.Core.Settings;
using LineBoard.Core.ViewModels;

namespace LineBoard.Tests;

/// <summary>
/// One-shot prods (the owner's spike): the timer pop and the age flash must each fire EXACTLY once per
/// event - not on every 1s refresh, not when a card is built already past the boundary (app start,
/// snapshot restore, recall), not when Settings recolour the band - and both may land on one tick.
/// </summary>
public class TicketProdsTests
{
    // ── TimerPopGate ──────────────────────────────────────────────────────────

    [Fact]
    public void TimerPop_FiresOncePerIntervalBoundary_NotOnEveryRefresh()
    {
        var g = new TimerPopGate();
        Assert.False(g.Observe(0.4, 30));                     // first sight: baseline
        for (var s = 1; s < 30; s++) Assert.False(g.Observe(s, 30));
        Assert.True(g.Observe(30.0, 30));                     // the boundary
        for (var s = 31; s < 60; s++) Assert.False(g.Observe(s, 30));
        Assert.True(g.Observe(60.0, 30));
        Assert.False(g.Observe(60.0, 30));                    // same second seen twice (sync + refresh)
    }

    [Fact]
    public void TimerPop_DoesNotNeedToLandOnTheExactSecond()
    {
        // A 1s DispatcherTimer drifts: 29.98 then 31.02 never shows "30" - the crossing still counts.
        var g = new TimerPopGate();
        g.Observe(0.2, 30);
        Assert.False(g.Observe(29.98, 30));
        Assert.True(g.Observe(31.02, 30));
        Assert.False(g.Observe(32.1, 30));
    }

    [Fact]
    public void TimerPop_FirstSightOfAnOldTicketDoesNotFireABacklog()
    {
        var g = new TimerPopGate();
        Assert.False(g.Observe(125, 30));                    // restored / recalled at 2:05
        Assert.False(g.Observe(126, 30));
        Assert.True(g.Observe(150, 30));                     // next boundary only
    }

    [Fact]
    public void TimerPop_OffForgets_ReEnableRearmsWithoutAPop()
    {
        var g = new TimerPopGate();
        g.Observe(10, 30);
        Assert.False(g.Observe(95, 0));                      // switched off across three boundaries
        Assert.False(g.Observe(96, 30));                     // back on: baseline again
        Assert.True(g.Observe(120, 30));
    }

    [Fact]
    public void TimerPop_ChangingTheIntervalRebaselines()
    {
        var g = new TimerPopGate();
        g.Observe(10, 30);
        Assert.False(g.Observe(40, 5));                      // N went 30 -> 5 under the card
        Assert.True(g.Observe(45, 5));
    }

    [Theory]
    [InlineData(0, 5)] [InlineData(4, 5)] [InlineData(7, 5)] [InlineData(8, 10)]
    [InlineData(30, 30)] [InlineData(33, 35)] [InlineData(301, 300)] [InlineData(9999, 300)]
    public void TimerPop_SecondsSnapToStepAndRange(int input, int expected) =>
        Assert.Equal(expected, TicketProds.ClampTimerPopSeconds(input));

    // ── AgeFlashGate ──────────────────────────────────────────────────────────

    [Fact]
    public void AgeFlash_FiresOncePerEscalation()
    {
        var g = new AgeFlashGate();
        Assert.False(g.Observe(UrgencyBand.Normal, true));   // baseline
        Assert.False(g.Observe(UrgencyBand.Normal, true));
        Assert.True(g.Observe(UrgencyBand.Warning, true));   // normal -> warning
        Assert.False(g.Observe(UrgencyBand.Warning, true));  // every later refresh
        Assert.True(g.Observe(UrgencyBand.Overdue, true));   // warning -> overdue
        Assert.False(g.Observe(UrgencyBand.Overdue, true));
    }

    [Fact]
    public void AgeFlash_RushCountsWhenItChangesTheBand()
    {
        var g = new AgeFlashGate();
        g.Observe(UrgencyBand.Normal, true);
        Assert.True(g.Observe(UrgencyBand.Rush, true));      // priority bumped to rush
        Assert.True(g.Observe(UrgencyBand.Warning, true));   // rush -> warning still a new colour
    }

    [Fact]
    public void AgeFlash_FirstSightPastAThresholdDoesNotFire()
    {
        var g = new AgeFlashGate();
        Assert.False(g.Observe(UrgencyBand.Overdue, true));  // app start / restore / recall
        Assert.False(g.Observe(UrgencyBand.Overdue, true));
    }

    [Fact]
    public void AgeFlash_RetreatIsSilent_RebaselineIsSilent()
    {
        var g = new AgeFlashGate();
        g.Observe(UrgencyBand.Overdue, true);
        Assert.False(g.Observe(UrgencyBand.Warning, true));  // threshold raised in Settings
        g.Rebaseline(UrgencyBand.Normal);
        Assert.False(g.Observe(UrgencyBand.Normal, true));
        Assert.True(g.Observe(UrgencyBand.Warning, true));
    }

    [Fact]
    public void AgeFlash_OffNeverFires_AndReEnableRearms()
    {
        var g = new AgeFlashGate();
        g.Observe(UrgencyBand.Normal, true);
        Assert.False(g.Observe(UrgencyBand.Overdue, false));
        Assert.False(g.Observe(UrgencyBand.Overdue, true));  // baseline again, no catch-up flash
    }

    [Theory]
    [InlineData(false, false, false, UrgencyBand.Normal)]
    [InlineData(true,  false, false, UrgencyBand.Rush)]
    [InlineData(true,  true,  false, UrgencyBand.Warning)]
    [InlineData(false, false, true,  UrgencyBand.Overdue)]
    public void Band_RanksOverdueOverWarningOverRush(bool rush, bool warning, bool overdue, UrgencyBand expected) =>
        Assert.Equal(expected, TicketProds.Band(rush, warning, overdue));

    // ── Through the card view-model ───────────────────────────────────────────

    private static KdsOrder MakeOrder(double secondsAgo, OrderPriority priority = OrderPriority.Normal) => new()
    {
        OrderNumber = "77",
        Priority    = priority,
        CreatedAt   = DateTime.UtcNow.AddSeconds(-secondsAgo),
        Items       = [new OrderItem { Name = "Burger" }],
    };

    private static List<string> Track(INotifyPropertyChanged vm)
    {
        var names = new List<string>();
        vm.PropertyChanged += (_, e) => names.Add(e.PropertyName!);
        return names;
    }

    [Fact]
    public void Card_TimerPopTokenMovesOnceAtTheBoundary()
    {
        var order = MakeOrder(25);
        var vm = new OrderCardViewModel(order, timerPopSeconds: 30, ageFlashEnabled: true);
        var raised = Track(vm);
        var token = vm.TimerPopToken;

        vm.RefreshElapsed();                                  // 25s: nothing
        Assert.Equal(token, vm.TimerPopToken);

        order.CreatedAt = DateTime.UtcNow.AddSeconds(-31);    // the clock crossed 0:30
        vm.RefreshElapsed();
        Assert.Equal(token + 1, vm.TimerPopToken);
        Assert.Single(raised, nameof(OrderCardViewModel.TimerPopToken));

        vm.RefreshElapsed();                                  // next 1s refresh: still
        vm.RefreshElapsed();
        Assert.Equal(token + 1, vm.TimerPopToken);
    }

    [Fact]
    public void Card_TickNotifiesBandOnlyWhenItMoves()
    {
        // LEVER A: a steady card's tick raises ElapsedDisplay alone; the band bindings fire at the boundary.
        var order = MakeOrder(25);
        var vm = new OrderCardViewModel(order, warningMinutes: 5, overdueMinutes: 10, ageFlashEnabled: false);
        vm.RefreshElapsed();                                   // primes the cache
        var raised = Track(vm);
        vm.RefreshElapsed();
        vm.RefreshElapsed();
        Assert.Equal(new[] { "ElapsedDisplay", "ElapsedDisplay" }, raised);

        order.CreatedAt = DateTime.UtcNow.AddMinutes(-6);      // crossed into WARNING
        raised.Clear();
        vm.RefreshElapsed();
        Assert.Contains(nameof(OrderCardViewModel.IsWarning), raised);
        Assert.Contains(nameof(OrderCardViewModel.StatusDisplay), raised);
        Assert.True(vm.IsWarning);
    }

    [Fact]
    public void Card_BuiltPastABoundaryDoesNotPop_RestoreAndRecall()
    {
        var vm = new OrderCardViewModel(MakeOrder(95), timerPopSeconds: 30, ageFlashEnabled: true);
        var raised = Track(vm);
        vm.RefreshElapsed();
        Assert.DoesNotContain(nameof(OrderCardViewModel.TimerPopToken), raised);
    }

    [Fact]
    public void Card_AgeFlashTokenMovesOncePerColourChange()
    {
        var order = MakeOrder(4 * 60 + 58);                   // 4:58 with warning at 5 min
        var vm = new OrderCardViewModel(order, warningMinutes: 5, overdueMinutes: 10, ageFlashEnabled: true);
        var token = vm.AgeFlashToken;

        order.CreatedAt = DateTime.UtcNow.AddMinutes(-5).AddSeconds(-1);
        vm.RefreshElapsed();                                  // normal -> warning
        Assert.Equal(token + 1, vm.AgeFlashToken);
        vm.RefreshElapsed();
        vm.RefreshElapsed();
        Assert.Equal(token + 1, vm.AgeFlashToken);

        order.CreatedAt = DateTime.UtcNow.AddMinutes(-10).AddSeconds(-1);
        vm.RefreshElapsed();                                  // warning -> overdue
        Assert.Equal(token + 2, vm.AgeFlashToken);
        vm.RefreshElapsed();
        Assert.Equal(token + 2, vm.AgeFlashToken);
    }

    [Fact]
    public void Card_AlreadyOverdueWhenBuilt_DoesNotFlash()
    {
        // Snapshot restore at start-up, or a recall (OrderService hands back the same KdsOrder,
        // the reconciler builds a NEW card for it): the band is red from the first frame, no flash.
        var vm = new OrderCardViewModel(MakeOrder(11 * 60), warningMinutes: 5, overdueMinutes: 10, ageFlashEnabled: true);
        var raised = Track(vm);
        vm.RefreshElapsed();
        vm.RefreshElapsed();
        Assert.DoesNotContain(nameof(OrderCardViewModel.AgeFlashToken), raised);
    }

    [Fact]
    public void Card_SettingsRecolouringTheBandDoesNotFlash()
    {
        var vm = new OrderCardViewModel(MakeOrder(7 * 60), warningMinutes: 5, overdueMinutes: 10, ageFlashEnabled: true);
        var raised = Track(vm);

        // Operator lowers overdue to 6 min: the 7-minute card turns red by decree, not by ageing.
        vm.SyncFrom(isSelected: false, scrollOffset: 0, selectedItemIndex: -1, cardNumber: 1, totalCards: 1,
            warningMinutes: 5, overdueMinutes: 6, isTwoTouchBump: false, ageFlashEnabled: true);
        vm.RefreshElapsed();
        Assert.DoesNotContain(nameof(OrderCardViewModel.AgeFlashToken), raised);
        Assert.True(vm.IsOverdue);
    }

    [Fact]
    public void Card_RushChangingTheBandFlashes_OnceOnly()
    {
        var order = MakeOrder(20);
        var vm = new OrderCardViewModel(order, ageFlashEnabled: true);
        var token = vm.AgeFlashToken;
        order.Priority = OrderPriority.Rush;
        vm.RefreshElapsed();
        vm.RefreshElapsed();
        Assert.Equal(token + 1, vm.AgeFlashToken);
    }

    [Fact]
    public void Card_PopAndFlashOnTheSameSecond_BothPlay()
    {
        var order = MakeOrder(4 * 60 + 59);                   // warning at 5:00 = a 30s boundary too
        var vm = new OrderCardViewModel(order, warningMinutes: 5, overdueMinutes: 10,
            timerPopSeconds: 30, ageFlashEnabled: true);
        var pop = vm.TimerPopToken; var flash = vm.AgeFlashToken;
        order.CreatedAt = DateTime.UtcNow.AddMinutes(-5).AddSeconds(-0.5);
        vm.RefreshElapsed();
        Assert.Equal(pop + 1, vm.TimerPopToken);
        Assert.Equal(flash + 1, vm.AgeFlashToken);
    }

    [Fact]
    public void Card_DisabledProdsNeverMoveTheirTokens()
    {
        var order = MakeOrder(4 * 60 + 59);
        var vm = new OrderCardViewModel(order, warningMinutes: 5, overdueMinutes: 10,
            timerPopSeconds: 0, ageFlashEnabled: false);
        var raised = Track(vm);
        order.CreatedAt = DateTime.UtcNow.AddMinutes(-11);
        vm.RefreshElapsed();
        Assert.DoesNotContain(nameof(OrderCardViewModel.TimerPopToken), raised);
        Assert.DoesNotContain(nameof(OrderCardViewModel.AgeFlashToken), raised);
    }

    [Fact]
    public void Reconciler_PassesTheSettingsThrough()
    {
        // Same path the board takes: a card the reconciler builds with the prods on pops at 30s.
        var s = new KdsSettings { TimerPopEnabled = true, TimerPopSeconds = 30, AgeFlashEnabled = true };
        var order = MakeOrder(20);
        var cards = new System.Collections.ObjectModel.ObservableCollection<OrderCardViewModel>();
        var number = new Dictionary<Guid, int> { [order.Id] = 1 };
        CardReconciler.Reconcile(cards, [order], null, -1, new Dictionary<Guid, int>(), number, 1, s);
        var token = cards[0].TimerPopToken;

        order.CreatedAt = DateTime.UtcNow.AddSeconds(-31);
        CardReconciler.Reconcile(cards, [order], null, -1, new Dictionary<Guid, int>(), number, 1, s);
        Assert.Equal(token + 1, cards[0].TimerPopToken);

        s.TimerPopEnabled = false;                            // switched off: later boundaries are silent
        order.CreatedAt = DateTime.UtcNow.AddSeconds(-125);
        CardReconciler.Reconcile(cards, [order], null, -1, new Dictionary<Guid, int>(), number, 1, s);
        Assert.Equal(token + 1, cards[0].TimerPopToken);
    }
}
