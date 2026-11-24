using LineBoard.Core.Models;
using LineBoard.Core.Services;
using LineBoard.Core.Settings;

namespace LineBoard.Tests;

/// <summary>
/// The whole point of wiring RuleSet into EscPosParser is "load rules.json, or fall back to the
/// current hardcoded behaviour when no rules file is present — zero regression by default".
/// These tests prove that guarantee two ways:
///
///   1. A brand-new <c>new RuleSet()</c> (every field at its declared default) must parse every
///      real ticket format identically to <c>Parse(data, text)</c> with no RuleSet at all — this
///      is what makes "site has no rules.json yet" and "site's rules.json round-trips the
///      defaults" the same behaviour, not two behaviours that happen to agree today.
///
///   2. That parity holds specifically across the recently-encoded POS contract (seat/remake
///      markers, the bilingual Order/Orden + Server/Servidor header, cooktime/round tags) —
///      none of which RuleSet has a knob for, so the rules path must never touch them.
///
/// If a future edit to RuleSet's defaults or EscPosParser's hardcoded constants drifts the two
/// apart, one of these goes red — that is the point.
/// </summary>
public class RuleSetParityTests
{
    private static byte[] LoadFixture(string name)
    {
        var asm     = typeof(RuleSetParityTests).Assembly;
        var resName = $"LineBoard.Tests.Fixtures.{name}";
        using var stream = asm.GetManifestResourceStream(resName)
            ?? throw new InvalidOperationException($"Fixture not found: {resName}");
        var buf = new byte[stream.Length];
        stream.ReadExactly(buf);
        return buf;
    }

    /// <summary>Compares only the fields EscPosParser actually populates — Id/CreatedAt/Status
    /// etc. are per-instance and would never match across two independent Parse() calls.</summary>
    private static void AssertParity(KdsOrder? withoutRules, KdsOrder? withDefaultRules)
    {
        if (withoutRules == null) { Assert.Null(withDefaultRules); return; }
        Assert.NotNull(withDefaultRules);

        Assert.Equal(withoutRules.OrderNumber, withDefaultRules!.OrderNumber);
        Assert.Equal(withoutRules.ServerName, withDefaultRules.ServerName);
        Assert.Equal(withoutRules.Destination, withDefaultRules.Destination);
        Assert.Equal(withoutRules.CookTimeMinutes, withDefaultRules.CookTimeMinutes);
        Assert.Equal(withoutRules.RoundNumber, withDefaultRules.RoundNumber);
        Assert.Equal(withoutRules.FireAtUtc, withDefaultRules.FireAtUtc);
        Assert.Equal(withoutRules.IsTicketComplete, withDefaultRules.IsTicketComplete);
        Assert.Equal(withoutRules.IsRemake, withDefaultRules.IsRemake);

        Assert.Equal(withoutRules.Items.Count, withDefaultRules.Items.Count);
        for (int i = 0; i < withoutRules.Items.Count; i++)
        {
            var a = withoutRules.Items[i];
            var b = withDefaultRules.Items[i];
            Assert.Equal(a.Name, b.Name);
            Assert.Equal(a.Quantity, b.Quantity);
            Assert.Equal(a.Modifiers, b.Modifiers);
            Assert.Equal(a.SeatLabel, b.SeatLabel);
        }
    }

    private static void AssertParity(byte[] data, string ticketCompleteText = "")
    {
        var withoutRules     = EscPosParser.Parse(data, ticketCompleteText);
        var withDefaultRules = EscPosParser.Parse(data, ticketCompleteText, new RuleSet());
        AssertParity(withoutRules, withDefaultRules);
    }

    // ── Sample fixtures (synthetic) ──────────────────────────────────────────────

    [Fact]
    public void SampleTicket_ParityBetweenNullAndDefaultRules()
        => AssertParity(LoadFixture("ticket_with_items.bin"));

    [Fact]
    public void IndentTicket_ParityBetweenNullAndDefaultRules()
        => AssertParity(LoadFixture("indent_ticket.bin"));

    [Fact]
    public void PizzaTicket_ParityBetweenNullAndDefaultRules()
        => AssertParity(LoadFixture("pizza_ticket.bin"));

    // ── A Spanish-language printer template ────────

    [Fact]
    public void SpanishIndentTicket_ParityBetweenNullAndDefaultRules()
    {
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
        var data = System.Text.Encoding.Latin1.GetBytes(text);

        AssertParity(data);

        // And confirm the actual values, not just that they match each other — parity alone
        // would also pass if both sides were wrong in the same way.
        var order = EscPosParser.Parse(data, rules: new RuleSet())!;
        Assert.Equal("2", order.OrderNumber);
        Assert.Equal("Sam U.", order.ServerName);
        Assert.Equal("Mesa: A2", order.Destination);
        Assert.Equal("GUACAMOLE", order.Items[0].Name);
        Assert.Equal(new[] { "Guacamole", "Chipotle Cream", "Queso" }, order.Items[0].ModifierList);
    }

    // ── Seat grouping + standalone REMAKE (commit 5edb554) ───────────────────

    private static byte[] Ticket(params string[] lines)
        => System.Text.Encoding.ASCII.GetBytes(string.Join("\r\n", lines) + "\r\n");

    [Fact]
    public void SeatGrouping_ParityBetweenNullAndDefaultRules()
    {
        var data = Ticket(
            "Order: 1042  Server: Sam U.", "Table A2", "----------",
            "1 Guacamole", "SEAT 2", "1 Burrito", "1 Chips", "SEAT 3", "1 Salad");
        AssertParity(data);

        var order = EscPosParser.Parse(data, rules: new RuleSet())!;
        Assert.Null(order.Items[0].SeatLabel);
        Assert.Equal("SEAT 2", order.Items[1].SeatLabel);
        Assert.Equal("SEAT 3", order.Items[3].SeatLabel);
    }

    [Theory]
    [InlineData("*** REMAKE ***")]
    [InlineData("REMAKE")]
    [InlineData("--- remake ---")]
    public void Remake_ParityBetweenNullAndDefaultRules(string remakeLine)
    {
        var data = Ticket("Order: 1042  Server: Sam U.", "Table A2", "----------",
            "1 Guacamole", remakeLine);
        AssertParity(data);

        var order = EscPosParser.Parse(data, rules: new RuleSet())!;
        Assert.True(order.IsRemake);
        Assert.Equal("Guacamole", order.Items[0].Name);
    }

    // ── Metadata tags (cooktime / round / ticket-complete) — untouched by RuleSet ────

    [Fact]
    public void CookTimeTag_ParityBetweenNullAndDefaultRules()
    {
        var data = "Order: 101 Server: Alice\n1 Burger\n<cooktime 8>"u8.ToArray();
        AssertParity(data);
        Assert.Equal(8, EscPosParser.Parse(data, rules: new RuleSet())!.CookTimeMinutes);
    }

    [Fact]
    public void RoundTag_ParityBetweenNullAndDefaultRules()
    {
        var data = "Order: 103 Server: Carol\n1 Salad\n<ROUND 2>"u8.ToArray();
        AssertParity(data);
        Assert.Equal(2, EscPosParser.Parse(data, rules: new RuleSet())!.RoundNumber);
    }

    [Fact]
    public void TicketComplete_ParityBetweenNullAndDefaultRules()
    {
        var data = "Order: 104 Server: Dave\n1 Pizza\nORDER COMPLETE"u8.ToArray();
        var withoutRules     = EscPosParser.Parse(data, "ORDER COMPLETE");
        var withDefaultRules = EscPosParser.Parse(data, "ORDER COMPLETE", new RuleSet());
        AssertParity(withoutRules, withDefaultRules);
        Assert.True(withDefaultRules!.IsTicketComplete);
    }

    // ── Prices + section headers (pizza-style, '·' price suffix) ─────────────

    [Fact]
    public void PriceStripping_ParityBetweenNullAndDefaultRules()
    {
        var text = "  Order: 300  Server: Test\r\n  Dine In\r\n  " + new string('-', 40) +
                   "\r\n  1  16\" PIZZA\r\n       REGULAR CRUST\r\n       --- Whole ---\r\n" +
                   "       =PEPPERONI · $2.50\r\n       BACON · $4.00\r\n" +
                   "       --- 1st Half ---\r\n       MUSHROOM · $2.50\r\n";
        var data = System.Text.Encoding.Latin1.GetBytes(text);
        AssertParity(data);

        var order = EscPosParser.Parse(data, rules: new RuleSet())!;
        var pizza = order.Items.First(i => i.Name.Contains("PIZZA"));
        Assert.Equal(
            new[] { "REGULAR CRUST", "--- Whole ---", "=PEPPERONI", "BACON", "--- 1st Half ---", "MUSHROOM" },
            pizza.Modifiers!.Split('\n'));
    }
}
