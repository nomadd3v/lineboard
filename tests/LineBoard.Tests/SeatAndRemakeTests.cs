using System.Text;
using LineBoard.Core.Services;
using LineBoard.Core.ViewModels;

namespace LineBoard.Tests;

/// <summary>
/// Seat grouping and standalone remake markers.
///
/// Both were silently DROPPED before: a "SEAT 2" line became an item-name continuation (or
/// vanished), and a "*** REMAKE ***" line drove no visual state because only the order number,
/// server, destination, item and modifier TEXT was ever scanned. The brief ranks seat grouping
/// above server name in the ticket hierarchy, so these are behavioural requirements, not polish.
/// </summary>
public class SeatAndRemakeTests
{
    /// <summary>Build a ticket the same way the POS does: GS B brackets each modifier run.</summary>
    private static byte[] Ticket(params string[] lines)
        => Encoding.ASCII.GetBytes(string.Join("\r\n", lines) + "\r\n");

    private const string Header = "Order: 1042  Server: Sam U.";

    // ── Seat grouping ────────────────────────────────────────────────────────

    [Fact]
    public void Seat_HeaderIsNotParsedAsAnItem()
    {
        var order = EscPosParser.Parse(Ticket(
            Header, "Table A2", "----------",
            "1 Guacamole",
            "SEAT 2",
            "1 Burrito"))!;

        // Two items, not three: the seat line must never become a menu line.
        Assert.Equal(2, order.Items.Count);
        Assert.Equal("Guacamole", order.Items[0].Name);
        Assert.Equal("Burrito", order.Items[1].Name);
    }

    [Fact]
    public void Seat_AppliesToFollowingItemsOnly()
    {
        var order = EscPosParser.Parse(Ticket(
            Header, "Table A2", "----------",
            "1 Guacamole",
            "SEAT 2",
            "1 Burrito",
            "1 Chips",
            "SEAT 3",
            "1 Salad"))!;

        Assert.Null(order.Items[0].SeatLabel);      // before any header
        Assert.Equal("SEAT 2", order.Items[1].SeatLabel);
        Assert.Equal("SEAT 2", order.Items[2].SeatLabel);
        Assert.Equal("SEAT 3", order.Items[3].SeatLabel);
    }

    [Theory]
    [InlineData("SEAT 2")]
    [InlineData("Seat 2")]
    [InlineData("seat 2:")]
    [InlineData("*** SEAT 2 ***")]
    [InlineData("SEAT #2")]
    [InlineData("ASIENTO 2")]          // Spanish POS contract
    public void Seat_RecognisedAcrossReceiptDialects(string seatLine)
    {
        var order = EscPosParser.Parse(Ticket(
            Header, "Table A2", "----------", "1 Guacamole", seatLine, "1 Burrito"))!;

        Assert.Equal(2, order.Items.Count);
        Assert.Equal("SEAT 2", order.Items[1].SeatLabel);
    }

    [Fact]
    public void Seat_ItemNamedLikeASeatIsStillAnItem()
    {
        // Anchoring matters: a menu line that merely mentions a seat must stay an item.
        var order = EscPosParser.Parse(Ticket(
            Header, "Table A2", "----------", "1 Seat Cushion Special"))!;

        Assert.Single(order.Items);
        Assert.Equal("Seat Cushion Special", order.Items[0].Name);
        Assert.Null(order.Items[0].SeatLabel);
    }

    [Fact]
    public void Seat_HeaderRendersOncePerGroupNotPerLine()
    {
        var order = EscPosParser.Parse(Ticket(
            Header, "Table A2", "----------",
            "SEAT 1", "1 Guacamole", "1 Chips",
            "SEAT 2", "1 Burrito"))!;

        var card = new OrderCardViewModel(order);

        Assert.Equal("SEAT 1", card.AllItems[0].SeatHeader);
        Assert.True(card.AllItems[0].ShowSeatHeader);
        Assert.Null(card.AllItems[1].SeatHeader);      // same seat — no repeat
        Assert.False(card.AllItems[1].ShowSeatHeader);
        Assert.Equal("SEAT 2", card.AllItems[2].SeatHeader);
    }

    // ── Remake ───────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("*** REMAKE ***")]
    [InlineData("REMAKE")]
    [InlineData("<REMAKE>")]
    [InlineData("--- remake ---")]
    public void Remake_StandaloneLineSetsTheFlag(string remakeLine)
    {
        var order = EscPosParser.Parse(Ticket(
            Header, "Table A2", "----------", "1 Guacamole", remakeLine))!;

        Assert.True(order.IsRemake);
        Assert.True(new OrderCardViewModel(order).HasRemake);
    }

    [Fact]
    public void Remake_LineDoesNotContaminateTheItemName()
    {
        // It previously landed in itemNameParts, producing "Guacamole *** REMAKE ***".
        var order = EscPosParser.Parse(Ticket(
            Header, "Table A2", "----------", "1 Guacamole", "*** REMAKE ***"))!;

        Assert.Single(order.Items);
        Assert.Equal("Guacamole", order.Items[0].Name);
    }

    [Fact]
    public void Remake_AbsentByDefault()
    {
        var order = EscPosParser.Parse(Ticket(
            Header, "Table A2", "----------", "1 Guacamole"))!;

        Assert.False(order.IsRemake);
        Assert.False(new OrderCardViewModel(order).HasRemake);
    }

    [Fact]
    public void Remake_ItemNamedRemakeSpecialIsStillAnItem()
    {
        var order = EscPosParser.Parse(Ticket(
            Header, "Table A2", "----------", "1 Remake Special Burger"))!;

        Assert.Single(order.Items);
        Assert.Equal("Remake Special Burger", order.Items[0].Name);
        // The item TEXT still legitimately flags a remake on the card…
        Assert.True(new OrderCardViewModel(order).HasRemake);
        // …but the parser's standalone-marker flag stays off.
        Assert.False(order.IsRemake);
    }
}
