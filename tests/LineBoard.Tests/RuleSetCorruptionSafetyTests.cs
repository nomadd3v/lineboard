using LineBoard.Core.Services;
using LineBoard.Core.Settings;

namespace LineBoard.Tests;

/// <summary>
/// A missing/malformed rules.json must never brick ticket parsing. RulesServiceTests covers the
/// file-loading half (bad JSON, missing file, null collections normalized on load); this file
/// covers EscPosParser itself, called directly with a RuleSet that is malformed in ways
/// RulesService's Normalize() wouldn't even see — a caller other than RulesService (a test, a
/// future direct integration) can hand EscPosParser.Parse a RuleSet built by hand, with null
/// lists or garbage regex strings, and it must still degrade to the hardcoded rules rather than
/// throwing.
/// </summary>
public class RuleSetCorruptionSafetyTests
{
    private static byte[] Ticket(params string[] lines)
        => System.Text.Encoding.ASCII.GetBytes(string.Join("\r\n", lines) + "\r\n");

    private static readonly byte[] NormalTicket = Ticket(
        "Order: 1042  Server: Sam U.", "Table A2", "----------",
        "1 Guacamole", "     Chipotle Cream", "1 Burrito");

    [Theory]
    [InlineData("(unclosed")]                 // invalid syntax
    [InlineData("[a-")]                       // invalid character class
    [InlineData("(?<bad>>")]                  // invalid group syntax
    public void MalformedOrderLineRegex_FallsBackToHardcoded_NeverThrows(string badPattern)
    {
        var rules = new RuleSet { OrderLineRegex = badPattern };
        var order = EscPosParser.Parse(NormalTicket, rules: rules);

        Assert.NotNull(order);
        Assert.Equal("1042", order!.OrderNumber);
        Assert.Equal("Sam U.", order.ServerName);
    }

    [Theory]
    [InlineData("(unclosed")]
    [InlineData("*invalid")]
    public void MalformedItemLineRegex_FallsBackToHardcoded_NeverThrows(string badPattern)
    {
        var rules = new RuleSet { ItemLineRegex = badPattern };
        var order = EscPosParser.Parse(NormalTicket, rules: rules);

        Assert.NotNull(order);
        Assert.Equal(2, order!.Items.Count);
        Assert.Equal("Guacamole", order.Items[0].Name);
    }

    [Fact]
    public void MalformedPriceRegex_FallsBackToHardcoded_NeverThrows()
    {
        var text = "Order: 1 Server: Test\r\nTable 1\r\n----------\r\n1 Pizza\r\n     PEPPERONI · $2.50\r\n";
        var data = System.Text.Encoding.Latin1.GetBytes(text);

        var rules = new RuleSet { PriceRegex = "(unclosed[" };
        var order = EscPosParser.Parse(data, rules: rules);

        Assert.NotNull(order);
        // Falls back to the hardcoded PriceSuffixRx — price still stripped, not a crash and not
        // a silently-broken parse.
        Assert.DoesNotContain("$", order!.Items[0].Modifiers);
        Assert.Contains("PEPPERONI", order.Items[0].Modifiers);
    }

    [Fact]
    public void NullHeaderSkipKeywords_DoesNotThrow_TreatsAsNoHeaderSkip()
    {
        // A RuleSet built directly (not through RulesService.Normalize) with a null list must
        // not NullReferenceException — EscPosParser defends itself independently.
        var rules = new RuleSet { HeaderSkipKeywords = null! };
        var order = EscPosParser.Parse(NormalTicket, rules: rules);

        Assert.NotNull(order);
        Assert.Equal("1042", order!.OrderNumber);
    }

    [Fact]
    public void NullFooterStartKeywords_DoesNotThrow()
    {
        var rules = new RuleSet { FooterStartKeywords = null! };
        var order = EscPosParser.Parse(NormalTicket, rules: rules);

        Assert.NotNull(order);
        Assert.Equal(2, order!.Items.Count);
    }

    [Fact]
    public void NullCustomStripPatterns_DoesNotThrow()
    {
        var rules = new RuleSet { CustomStripPatterns = null! };
        var order = EscPosParser.Parse(NormalTicket, rules: rules);

        Assert.NotNull(order);
        Assert.Equal(2, order!.Items.Count);
    }

    [Fact]
    public void EmptyRegexStrings_FallBackToHardcoded()
    {
        // Empty is syntactically valid but structurally useless (no capture groups) — EscPosParser's
        // TryRegex treats it the same as "not supplied" and falls back. A whitespace-only-but-valid
        // pattern is a technician config error, not corruption, and is RulesService.Normalize's job
        // (see RulesServiceTests) rather than EscPosParser's — this test stays at the "empty" boundary
        // EscPosParser itself guards.
        var rules = new RuleSet { OrderLineRegex = "", ItemLineRegex = "" };
        var order = EscPosParser.Parse(NormalTicket, rules: rules);

        Assert.NotNull(order);
        Assert.Equal("1042", order!.OrderNumber);
        Assert.Equal(2, order.Items.Count);
    }

    [Fact]
    public void RedosStylePriceRegex_TimesOutGracefully_NeverHangs()
    {
        // A pathological pattern (classic catastrophic-backtracking shape) paired with a long
        // adversarial line must time out and fall back, not hang the printer listener thread.
        var evilLine = new string('a', 60) + "!";
        var data = Ticket("Order: 1 Server: Test", "Table 1", "----------",
            "1 Pizza", "     " + evilLine);

        var rules = new RuleSet { PriceRegex = "(a+)+$" };
        var order = EscPosParser.Parse(data, rules: rules);

        Assert.NotNull(order);   // must return, not hang — the timeout inside StripPriceEffective covers this
    }

    [Fact]
    public void RedosStyleOrderLineRegex_TimesOutGracefully_FallsBackToHardcoded()
    {
        // A regex can compile cleanly (valid syntax — TryRegex's ArgumentException guard never
        // sees a problem) yet still be pathological at MATCH time. This classic
        // catastrophic-backtracking shape must time out against an adversarial line and fall
        // back to the hardcoded OrderLineRx, not propagate RegexMatchTimeoutException out of
        // Parse() and drop the whole ticket.
        var evilTail = new string('a', 60) + "!";
        var data = Ticket("Order: 1 Server: " + evilTail, "Table 1", "----------", "1 Burger");

        var rules = new RuleSet { OrderLineRegex = "(a+)+$" };
        var order = EscPosParser.Parse(data, rules: rules);

        Assert.NotNull(order);         // must return, not hang or throw
        Assert.Equal("1", order!.OrderNumber);   // fell back to the hardcoded regex and still parsed
    }

    [Fact]
    public void RedosStyleItemLineRegex_TimesOutGracefully_FallsBackToHardcoded()
    {
        var evilTail = new string('a', 60) + "!";
        var data = Ticket("Order: 1 Server: Test", "Table 1", "----------", "1 " + evilTail);

        var rules = new RuleSet { ItemLineRegex = "(a+)+$" };
        var order = EscPosParser.Parse(data, rules: rules);

        Assert.NotNull(order);
        Assert.Single(order!.Items);   // fell back to the hardcoded regex and still parsed the item
    }

    [Fact]
    public void GarbageBytes_WithRulesSupplied_StillReturnsNullNotThrows()
    {
        var garbage = new byte[] { 0xFF, 0x00, 0x1B, 0x02, 0xDE, 0xAD, 0xBE, 0xEF };
        var order = EscPosParser.Parse(garbage, rules: new RuleSet());
        Assert.Null(order);   // no "Order:" line — same as the hardcoded path
    }
}
