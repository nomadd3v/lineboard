using LineBoard.Core.Models;
using LineBoard.Core.ViewModels;

namespace LineBoard.Tests;

/// <summary>
/// Clean Square / Charcoal band title (polish pass 2026-10-15): a ticket with no destination
/// used to show an empty coloured band.
/// </summary>
public class HeaderTitleTests
{
    [Fact]
    public void NoDestination_TitleIsTheOrderNumber_AndTheSmallNumberHides()
    {
        var vm = new OrderCardViewModel(new KdsOrder { OrderNumber = "606", Destination = "" });
        Assert.Equal("ORDER #606", vm.HeaderTitleDisplay);
        Assert.False(vm.ShowMetaOrderNumber);
    }

    [Fact]
    public void WithDestination_TitleIsTheDestination_AndTheSmallNumberShows()
    {
        var vm = new OrderCardViewModel(new KdsOrder { OrderNumber = "5001", Destination = "Dine In - Table 1" });
        Assert.Equal("DINE IN - TABLE 1", vm.HeaderTitleDisplay);
        Assert.True(vm.ShowMetaOrderNumber);
    }
}
