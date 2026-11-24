using LineBoard.Core.Layout;
using LineBoard.Core.Models;
using LineBoard.Core.ViewModels;

namespace LineBoard.Tests;

public class CapCardsTests
{
    private static KdsOrder O(string n) => new() { OrderNumber = n };

    private static List<CardPlan> Board(params (KdsOrder order, int parts)[] tickets)
    {
        var plans = new List<CardPlan>();
        foreach (var (o, parts) in tickets)
            for (int p = 0; p < parts; p++) plans.Add(CardPlan.ForPart(o, null, p, parts));
        return plans;
    }

    [Fact]
    public void UnderBudget_Untouched()
    {
        var plans = Board((O("1"), 1), (O("2"), 2));
        var (kept, dropped) = CarryOverPlanner.CapCards(plans, 5);
        Assert.Same(plans, kept);
        Assert.Equal(0, dropped);
    }

    [Fact]
    public void KeepsWholeTicketsOnly_AndCountsDropped()
    {
        var a = O("1"); var b = O("2"); var c = O("3"); var d = O("4");
        var (kept, dropped) = CarryOverPlanner.CapCards(Board((a, 1), (b, 2), (c, 3), (d, 1)), 4);
        Assert.Equal(new[] { "1", "2", "2" }, kept.Select(p => p.Order!.OrderNumber));
        Assert.Equal(2, dropped);   // c does not fit whole, so c and d drop
    }

    [Fact]
    public void FirstTicket_AlwaysKept_EvenOverBudget()
    {
        var a = O("1");
        var (kept, dropped) = CarryOverPlanner.CapCards(Board((a, 5), (O("2"), 1)), 3);
        Assert.Equal(5, kept.Count);
        Assert.Equal(1, dropped);
    }

    [Fact]
    public void TrailingSpacers_Trimmed()
    {
        var a = O("1"); var b = O("2");
        var plans = new List<CardPlan> { CardPlan.ForPart(a, null, 0, 1), CardPlan.Spacer("s", 100, 50),
                                         CardPlan.ForPart(b, null, 0, 2), CardPlan.ForPart(b, null, 1, 2) };
        var (kept, dropped) = CarryOverPlanner.CapCards(plans, 3);
        Assert.Single(kept);
        Assert.Equal(1, dropped);
    }

    [Fact]
    public void SelectedTicketBeyondCap_WindowSlidesToIncludeIt()
    {
        var t = Enumerable.Range(1, 8).Select(n => O(n.ToString())).ToArray();
        var plans = Board(t.Select(o => (o, 1)).ToArray());
        var (kept, dropped) = CarryOverPlanner.CapCards(plans, 3, t[5].Id);
        Assert.Equal(new[] { "4", "5", "6" }, kept.Select(p => p.Order!.OrderNumber));
        Assert.Equal(5, dropped);
    }

    [Fact]
    public void SelectedTicketWithinCap_WindowStartsAtFirst()
    {
        var t = Enumerable.Range(1, 6).Select(n => O(n.ToString())).ToArray();
        var (kept, _) = CarryOverPlanner.CapCards(Board(t.Select(o => (o, 1)).ToArray()), 3, t[1].Id);
        Assert.Equal(new[] { "1", "2", "3" }, kept.Select(p => p.Order!.OrderNumber));
    }

    [Fact]
    public void Stagger_AdmitsOneNewCardPerPass_InBoardOrder()
    {
        var a = O("1"); var b = O("2"); var c = O("3");
        var plans = Board((a, 1), (b, 2), (c, 1));
        var rendered = new HashSet<string> { CardPlan.KeyFor(a.Id, 0) };
        var (kept, deferred) = CarryOverPlanner.StaggerAdmissions(plans, rendered, 1);
        Assert.True(deferred);
        Assert.Equal(new[] { "1", "2" }, kept.Select(p => p.Order!.OrderNumber));
        Assert.Equal(new[] { 0, 0 }, kept.Select(p => p.PartIndex));
    }

    [Fact]
    public void Stagger_MustBuildKeysAlwaysBuilt_OtherPartsDeferred_SpacersFree()
    {
        var a = O("1"); var b = O("2");
        var plans = new List<CardPlan> { CardPlan.Whole(a), CardPlan.Spacer("sp", 10, 10) };
        plans.AddRange(Board((b, 3)));
        var must = new HashSet<string> { CardPlan.KeyFor(b.Id, 0), CardPlan.KeyFor(b.Id, 2) };
        var (kept, deferred) = CarryOverPlanner.StaggerAdmissions(plans, new HashSet<string>(), 0, must);
        Assert.True(deferred);
        Assert.Equal(new[] { "sp", CardPlan.KeyFor(b.Id, 0), CardPlan.KeyFor(b.Id, 2) }, kept.Select(p => p.Key));
    }

    [Fact]
    public void Stagger_NothingNew_ReturnsSameList()
    {
        var a = O("1");
        var plans = Board((a, 2));
        var rendered = new HashSet<string>(plans.Select(p => p.Key));
        var (kept, deferred) = CarryOverPlanner.StaggerAdmissions(plans, rendered, 1);
        Assert.False(deferred);
        Assert.Same(plans, kept);
    }
}
