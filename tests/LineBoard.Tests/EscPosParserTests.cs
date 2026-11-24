using System.Text;
using LineBoard.Core.Services;

namespace LineBoard.Tests;

public class EscPosParserTests
{
    private static byte[] LoadFixture(string name)
    {
        var asm    = typeof(EscPosParserTests).Assembly;
        var resName = $"LineBoard.Tests.Fixtures.{name}";
        using var stream = asm.GetManifestResourceStream(resName)
            ?? throw new InvalidOperationException($"Fixture not found: {resName}");
        var buf = new byte[stream.Length];
        stream.ReadExactly(buf);
        return buf;
    }

    [Fact]
    public void Parse_SampleTicket_ReturnsOrder()
    {
        var data  = LoadFixture("ticket_with_items.bin");
        var order = EscPosParser.Parse(data);

        Assert.NotNull(order);
        Assert.Equal("1001", order.OrderNumber);
        Assert.Equal("Alex O.", order.ServerName);
        Assert.Equal("Bar: test", order.Destination);
    }

    [Fact]
    public void Parse_SampleTicket_ReturnsFourItems()
    {
        var data  = LoadFixture("ticket_with_items.bin");
        var order = EscPosParser.Parse(data)!;

        Assert.Equal(4, order.Items.Count);
    }

    [Fact]
    public void Parse_SampleTicket_ItemNamesCorrect()
    {
        var data  = LoadFixture("ticket_with_items.bin");
        var order = EscPosParser.Parse(data)!;

        Assert.Equal("Sample Sandwich",   order.Items[0].Name);
        Assert.Equal("Garden Veggie Omelet", order.Items[1].Name);
        Assert.Equal("Sample Omelet",         order.Items[2].Name);
        Assert.Equal("Sample Plate",           order.Items[3].Name);
    }

    [Fact]
    public void Parse_SampleTicket_ItemQuantitiesAreOne()
    {
        var data  = LoadFixture("ticket_with_items.bin");
        var order = EscPosParser.Parse(data)!;

        Assert.All(order.Items, item => Assert.Equal(1, item.Quantity));
    }

    [Fact]
    public void Parse_SampleTicket_ModifiersCorrect()
    {
        var data  = LoadFixture("ticket_with_items.bin");
        var order = EscPosParser.Parse(data)!;

        // Modifiers are kept one-per-line (each line the printer emits is its own
        // ModifierList entry). We deliberately do NOT try to rejoin the printer's
        // 16-char word-wrap — that signal is ambiguous (a distinct modifier that
        // happens to fill the column looks identical to a wrapped continuation), and
        // guessing wrong glued distinct modifiers onto one line. A long modifier like
        // "Shredded Hash Browns" simply shows as two readable lines instead.
        Assert.Equal("Add Cheese", order.Items[0].Modifiers);
        Assert.Equal(new[] { "Shredded Hash", "Browns", "Egg Whites" }, order.Items[1].ModifierList);
        Assert.Equal(new[] { "Side Potato", "Add Sausage", "Gravy" }, order.Items[3].ModifierList);
    }

    [Fact]
    public void Parse_EmptyBytes_ReturnsNull()
    {
        Assert.Null(EscPosParser.Parse([]));
    }

    [Fact]
    public void Parse_NoOrderLine_ReturnsNull()
    {
        var data = "\n\n------------------------------------------\n"u8.ToArray();
        Assert.Null(EscPosParser.Parse(data));
    }

    // ── Regression guards for the standard-header pre-scan (audit, 2026-08-26) ──────────

    [Fact]
    public void Parse_ServerPrefixedBodyLine_IsKeptNotSwallowed()
    {
        // A kitchen note or modifier can legitimately start with "Server:". Only the ONE header
        // line the pre-scan consumed may be dropped; this line must survive as ticket content.
        var ticket = "Order: 15  Server: Jane\r\nDine In - Table 3\r\n1 Burger\r\n   Server: no onions\r\n";
        var order  = EscPosParser.Parse(Encoding.ASCII.GetBytes(ticket));

        Assert.NotNull(order);
        Assert.Equal("15", order!.OrderNumber);
        Assert.Equal("Jane", order.ServerName);
        var item = Assert.Single(order.Items);
        Assert.Equal("Burger", item.Name);
        Assert.Contains("Server: no onions", item.Modifiers);
    }

    [Fact]
    public void Parse_TableLineWithoutAnyItems_IsRejected()
    {
        // A stray payload misrouted to :9100 (a check copy, a probe) that merely mentions a table
        // must not become a ghost card. "Table:" alone is too weak a signal.
        Assert.Null(EscPosParser.Parse(Encoding.ASCII.GetBytes("Table: 5\r\n")));
        Assert.Null(EscPosParser.Parse(Encoding.ASCII.GetBytes("GET / HTTP/1.1\r\nHost: kds\r\n")));
    }

    [Fact]
    public void Parse_TableFallbackWithItems_IsAccepted()
    {
        // The same weak header IS a ticket when real item lines follow it.
        var ticket = "  M-7 KDS M-7      Station 1\r\n  Server: MAYA G.\r\n  Table: Z1\r\n  1  TACOS\r\n";
        var order  = EscPosParser.Parse(Encoding.ASCII.GetBytes(ticket));

        Assert.NotNull(order);
        Assert.Equal("Z1", order!.OrderNumber);
        Assert.Equal("MAYA G.", order.ServerName);
        Assert.Single(order.Items);
    }

    [Fact]
    public void Parse_OrderLineWins_OverFooterTicketNumber()
    {
        var ticket = "Order: 15  Server: Jane\r\n1 Burger\r\nTicket: 42\r\n";
        var order  = EscPosParser.Parse(Encoding.ASCII.GetBytes(ticket));

        Assert.Equal("15", order!.OrderNumber);
        Assert.Equal("Jane", order.ServerName);
    }

    // ── STANDARD POS ticket (stock KDS printer template, kiosk 2026-08-25): header is
    // "Server: NAME", order number is the footer "Ticket: N". No "Order:" line at all.

    [Fact]
    public void Parse_StandardIndentTicket_UsesTicketNumberAndServerLine()
    {
        var order = EscPosParser.Parse(LoadFixture("indent_noorder_ticket.bin"));

        Assert.NotNull(order);
        Assert.Equal("1", order!.OrderNumber);
        Assert.Equal("Test U.", order.ServerName);
        Assert.Equal(2, order.Items.Count);
        Assert.Equal("BACON 3 PIECE",  order.Items[0].Name);
        Assert.Equal("SIDE SAUSAGE",  order.Items[1].Name);
        Assert.Equal("WELL DONE",          order.Items[1].Modifiers);
        Assert.Contains("Table: Z1", order.Destination);
        Assert.DoesNotContain("Server", order.Destination);
    }

    // ── tablet, 2026-09-15/17: a VOID reprint must not become an empty card ─────
    // Both fixtures are synthetic samples shaped like a kitchen-tablet print. The void ticket prints its
    // only line as "VOIDED - 1  BREAKFAST PLATE" — no item rule matches it — yet it carries a
    // valid "Ticket: 0" footer, so it used to land as a card with zero items. Worse, every
    // ticket from this site prints "Ticket: 0", so that empty card then swallowed the next real
    // order as a duplicate and the kitchen saw an item-less ticket where a live order should be.

    [Fact]
    public void Parse_IndentVoidReprint_IsRejected()
    {
        Assert.Null(EscPosParser.Parse(LoadFixture("indent_void_ticket.bin")));
    }

    [Fact]
    public void Parse_SpanishLiveTicket_ParsesItemAndModifiers()
    {
        var order = EscPosParser.Parse(LoadFixture("indent_spanish_ticket.bin"))!;

        Assert.Equal("0", order.OrderNumber);
        Assert.Equal("Sam U.", order.ServerName);
        Assert.Single(order.Items);
        Assert.Equal("BREAKFAST PLATE", order.Items[0].Name);
        Assert.Contains("Sunny Side Up", order.Items[0].Modifiers);
        Assert.Contains("Sausage", order.Items[0].Modifiers);
    }

    // ── Sample indent-style ticket: modifiers by indentation, no GS B markers ──────────

    [Fact]
    public void Parse_IndentTicket_ParsesHeaderAndItems()
    {
        var order = EscPosParser.Parse(LoadFixture("indent_ticket.bin"))!;

        Assert.Equal("100", order.OrderNumber);
        Assert.Equal("Sam U.", order.ServerName);
        Assert.Equal(13, order.Items.Count);

        // Item names must stay clean — modifiers must NOT be merged into the name.
        Assert.Equal("CAESAR SALAD",       order.Items[0].Name);
        Assert.Equal("PLATTER A",           order.Items[1].Name);
        Assert.Equal("SPICY TUNA ROLL", order.Items[^1].Name);
    }

    [Fact]
    public void Parse_IndentTicket_DetectsIndentationModifiers()
    {
        var order = EscPosParser.Parse(LoadFixture("indent_ticket.bin"))!;

        var chickenSalad = order.Items.First(i => i.Name == "CAESAR SALAD");
        Assert.Equal("Ranch Dressing", chickenSalad.Modifiers);

        // Three separate modifiers — kept one per line, not merged.
        var deshbrada = order.Items.First(i => i.Name == "PLATTER A");
        Assert.Equal(
            new[] { "Sausage", "Lemon Herb", "No Dressing" },
            deshbrada.Modifiers!.Split('\n'));

        var tempura = order.Items.First(i => i.Name == "SPICY TUNA ROLL");
        Assert.Contains("Room Temperature",   tempura.Modifiers);
        Assert.Contains("Wasabi on the side", tempura.Modifiers);
    }

    [Fact]
    public void Parse_ModifierStartingWithEquals_IsKept()
    {
        // POS modifiers are indented; some start with '=' (e.g. a substitution).
        // Only a whole line of '=' is a FIRE banner — a '='-prefixed modifier must survive.
        var text = "  Order: 200  Server: Test\r\n  Dine In\r\n  " + new string('-', 20) +
                   "\r\n  1  Burrito\r\n       =Sub Fries\r\n       No Onions\r\n";
        var order = EscPosParser.Parse(System.Text.Encoding.ASCII.GetBytes(text))!;
        var burrito = order.Items.First(i => i.Name == "Burrito");
        Assert.Equal(new[] { "=Sub Fries", "No Onions" }, burrito.Modifiers!.Split('\n'));
    }

    [Fact]
    public void Parse_IndentNumericModifier_RemainsUnderParentItem()
    {
        // Prep ticket: numeric modifier descriptions are printed deeper
        // than the parent item. "3 Piece" is preparation detail, not quantity 3 of
        // a new item; the following doneness instruction belongs to the same bacon.
        var text = "  Order: 146  Server: Maya\r\n" +
                   "  Dine In - Table 1\r\n" +
                   "  ----------------------------------------\r\n" +
                   "  1  BACON\r\n" +
                   "       3 PIECE\r\n" +
                   "       CRISPY\r\n";

        var order = EscPosParser.Parse(System.Text.Encoding.ASCII.GetBytes(text))!;

        Assert.Single(order.Items);
        Assert.Equal("BACON", order.Items[0].Name);
        Assert.Equal(1, order.Items[0].Quantity);
        Assert.Equal(new[] { "3 PIECE", "CRISPY" }, order.Items[0].ModifierList);
    }

    [Fact]
    public void Parse_GenericTextBareCarriageReturns_PreservesReceiptRows()
    {
        // Sample shaped like a Windows Generic/Text spooler job over a RAW TCP port.
        var text = "Order: 9001  Server: Maya\r" +
                   "Dine In - Table A2\r" +
                   "1  BACON\r" +
                   "     3 PIECE\r" +
                   "     CRISPY\r" +
                   "Ticket: 9001\r";

        var order = EscPosParser.Parse(System.Text.Encoding.ASCII.GetBytes(text))!;

        Assert.Equal("9001", order.OrderNumber);
        Assert.Equal("Dine In - Table A2", order.Destination);
        Assert.Single(order.Items);
        Assert.Equal(new[] { "3 PIECE", "CRISPY" }, order.Items[0].ModifierList);
    }

    [Fact]
    public void Parse_GenericTextThreeColumnNumericModifier_RemainsModifier()
    {
        var text = "Order: T-1001  Server: Test\r" +
                   "Dine In - Table 6\r" +
                   "1 BREAKFAST TACOS\r" +
                   "   3 PIECE BACON\r" +
                   "   NO ONION\r" +
                   "1 ONION RINGS\r" +
                   "   EXTRA CRISPY\r" +
                   "Ticket: T-1001\r";

        var order = EscPosParser.Parse(System.Text.Encoding.ASCII.GetBytes(text))!;

        Assert.Equal(2, order.Items.Count);
        Assert.Equal("BREAKFAST TACOS", order.Items[0].Name);
        Assert.Equal(new[] { "3 PIECE BACON", "NO ONION" }, order.Items[0].ModifierList);
    }

    [Fact]
    public void Parse_StripsPrices_KeepsSectionHeaders()
    {
        // Pizza-style: '·' is a single byte (0xB7) in these tickets, so encode Latin1.
        var text = "  Order: 300  Server: Test\r\n  Dine In\r\n  " + new string('-', 40) +
                   "\r\n  1  16\" PIZZA\r\n       REGULAR CRUST\r\n       --- Whole ---\r\n" +
                   "       =PEPPERONI · $2.50\r\n       BACON · $4.00\r\n" +
                   "       --- 1st Half ---\r\n       MUSHROOM · $2.50\r\n";
        var order = EscPosParser.Parse(System.Text.Encoding.Latin1.GetBytes(text))!;
        var pizza = order.Items.First(i => i.Name.Contains("PIZZA"));
        // prices stripped; section headers KEPT (UI colours them); */= prefixes kept
        Assert.Equal(
            new[] { "REGULAR CRUST", "--- Whole ---", "=PEPPERONI", "BACON", "--- 1st Half ---", "MUSHROOM" },
            pizza.Modifiers!.Split('\n'));
    }

    [Fact]
    public void Parse_SamplePizzaTicket_StripsPrices_KeepsHeaders()
    {
        var order = EscPosParser.Parse(LoadFixture("pizza_ticket.bin"))!;
        Assert.Single(order.Items);
        var mods = order.Items[0].Modifiers ?? "";
        Assert.DoesNotContain("$", mods);   // prices stripped
        Assert.Contains("---", mods);       // section headers kept (for distinct UI colour)
        Assert.Contains("PEPPERONI", mods); // real toppings kept
    }

    [Fact]
    public void Parse_IndentTicket_ItemWithoutModifiers_HasNone()
    {
        var order = EscPosParser.Parse(LoadFixture("indent_ticket.bin"))!;
        var pollo = order.Items.First(i => i.Name == "WINGS");
        Assert.True(string.IsNullOrEmpty(pollo.Modifiers));
    }

    [Fact]
    public void Parse_SpanishIndentTicket_ParsesHeaderTableItemsAndModifiers()
    {
        // Sample of a Spanish-language printer template.
        var text = "  Orden: 2              Servidor: Sam U.\r\n" +
                   "                            Invitados: 123\r\n" +
                   "  Mesa: A2\r\n" +
                   "  ----------------------------------------\r\n" +
                   "  1  GUACAMOLE\r\n" +
                   "     Guacamole\r\n" +
                   "       Chipotle Cream\r\n" +
                   "       Queso\r\n" +
                   "  ----------------------------------------\r\n" +
                   "     Enviado: 08/06/2026 - 12:11:04 PM\r\n" +
                   "                 Tiquet: 2\r\n";

        var order = EscPosParser.Parse(System.Text.Encoding.Latin1.GetBytes(text));

        Assert.NotNull(order);
        Assert.Equal("2", order.OrderNumber);
        Assert.Equal("Sam U.", order.ServerName);
        Assert.Equal("Mesa: A2", order.Destination);
        Assert.Single(order.Items);
        Assert.Equal("GUACAMOLE", order.Items[0].Name);
        Assert.Equal(new[] { "Guacamole", "Chipotle Cream", "Queso" },
            order.Items[0].ModifierList);
    }

    // ── New metadata tags ─────────────────────────────────────────────────────

    [Fact]
    public void Parse_CookTimeTag_SetsCookTimeMinutes()
    {
        var data = "Order: 101 Server: Alice\n1 Burger\n<cooktime 8>"u8.ToArray();
        var order = EscPosParser.Parse(data);
        Assert.Equal(8, order?.CookTimeMinutes);
    }

    [Theory]
    [InlineData("1 Onion Rings <cooktime 6>", "Onion Rings", 6, null)]
    [InlineData("1 Iced Tea <ROUND 2> <cooktime 18>", "Iced Tea", 18, 2)]
    [InlineData("2 Ribeye [12 COOK TIME]", "Ribeye", 12, null)]
    [InlineData("1 <ROUND 3> Caesar Salad", "Caesar Salad", null, 3)]
    public void Parse_TagsOnTheItemLine_LeaveTheNameAndStillApply(string line, string name, int? cook, int? round)
    {
        var data = System.Text.Encoding.UTF8.GetBytes($"Order: 110 Server: Dee\n{line}\nTicket: 110");
        var order = EscPosParser.Parse(data);
        Assert.NotNull(order);
        Assert.Equal(name, order!.Items[0].Name);
        Assert.Equal(cook, order.CookTimeMinutes);
        Assert.Equal(round, order.RoundNumber);
    }

    [Fact]
    public void Parse_TagLinesAfterTheLastItem_DoNotJoinItsName()
    {
        // send_tickets.py prints the extras after the items; as bare lines they used to be
        // taken for item-name continuations ("Burger <cooktime 8> <ROUND 1>").
        var data = "Order: 111 Server: Eve\n1 Burger\n<cooktime 8>\n<ROUND 1>\nTicket: 111"u8.ToArray();
        var order = EscPosParser.Parse(data);
        Assert.Equal("Burger", order!.Items[0].Name);
        Assert.Equal(8, order.CookTimeMinutes);
        Assert.Equal(1, order.RoundNumber);
    }

    [Fact]
    public void StripMetaTags_LeavesOrdinaryTextAlone()
    {
        Assert.Equal("Fish and Chips", EscPosParser.StripMetaTags("Fish and Chips"));
        Assert.Equal("2 oz Au Jus", EscPosParser.StripMetaTags("2 oz Au Jus"));
        Assert.Equal("Sub <GF Bun>", EscPosParser.StripMetaTags("Sub <GF Bun>"));
    }

    [Fact]
    public void Parse_CookTimeBracket_SetsCookTimeMinutes()
    {
        var data = "Order: 102 Server: Bob\n1 Steak\n[5 COOK TIME]"u8.ToArray();
        var order = EscPosParser.Parse(data);
        Assert.Equal(5, order?.CookTimeMinutes);
    }

    [Fact]
    public void Parse_RoundTag_SetsRoundNumber()
    {
        var data = "Order: 103 Server: Carol\n1 Salad\n<ROUND 2>"u8.ToArray();
        var order = EscPosParser.Parse(data);
        Assert.Equal(2, order?.RoundNumber);
    }

    [Fact]
    public void Parse_TicketCompleteText_SetsFlag()
    {
        var data = "Order: 104 Server: Dave\n1 Pizza\nORDER COMPLETE"u8.ToArray();
        var order = EscPosParser.Parse(data, ticketCompleteText: "ORDER COMPLETE");
        Assert.True(order?.IsTicketComplete);
    }
}
