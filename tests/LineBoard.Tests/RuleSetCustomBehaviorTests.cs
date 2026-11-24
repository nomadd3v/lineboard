using LineBoard.Core.Services;
using LineBoard.Core.Settings;

namespace LineBoard.Tests;

/// <summary>
/// A RuleSet is only useful if it actually changes parsing for a site whose ticket format
/// differs from the POS/English default. These tests exercise every knob a technician can
/// hand-tune via the Ticket Format Tool (or a direct rules.json edit) and confirm it lands.
///
/// Paired with RuleSetCorruptionSafetyTests: a malformed/adversarial RuleSet must degrade to the
/// hardcoded rules, never crash — that half lives there so this file stays focused on "the
/// rules-path actually works", not "the rules-path is safe".
/// </summary>
public class RuleSetCustomBehaviorTests
{
    private static byte[] Ticket(params string[] lines)
        => System.Text.Encoding.ASCII.GetBytes(string.Join("\r\n", lines) + "\r\n");

    [Fact]
    public void ModifierIndent_CustomValue_ChangesWhatCountsAsAModifier()
    {
        // Indent 4 under the item. Default rules (ModifierIndent=3) already treats this as a
        // modifier; setting ModifierIndent HIGHER than the actual indent must flip it back to a
        // name-continuation, proving the knob is live, not decorative.
        var data = Ticket("Order: 1 Server: Test", "Table 1", "----------",
            "1 Burger", "    Side Note");   // 4-space indent

        var loose = EscPosParser.Parse(data, rules: new RuleSet { ModifierIndent = 3 })!;
        Assert.Equal(new[] { "Side Note" }, loose.Items[0].ModifierList);
        Assert.Equal("Burger", loose.Items[0].Name);

        var strict = EscPosParser.Parse(data, rules: new RuleSet { ModifierIndent = 10 })!;
        Assert.Empty(strict.Items[0].ModifierList);
        Assert.Equal("Burger Side Note", strict.Items[0].Name);
    }

    [Fact]
    public void StripPrices_False_KeepsThePriceSuffix()
    {
        var text = "Order: 1 Server: Test\r\nTable 1\r\n----------\r\n1 Pizza\r\n     PEPPERONI · $2.50\r\n";
        var data = System.Text.Encoding.Latin1.GetBytes(text);

        var stripped = EscPosParser.Parse(data, rules: new RuleSet { StripPrices = true })!;
        Assert.DoesNotContain("$", stripped.Items[0].Modifiers);

        var kept = EscPosParser.Parse(data, rules: new RuleSet { StripPrices = false })!;
        Assert.Contains("$2.50", kept.Items[0].Modifiers);
    }

    [Fact]
    public void KeepSectionHeaders_False_DropsDashWrappedHeaders()
    {
        var text = "Order: 1 Server: Test\r\nTable 1\r\n----------\r\n1 Pizza\r\n     --- Whole ---\r\n     MUSHROOM\r\n";
        var data = System.Text.Encoding.ASCII.GetBytes(text);

        var kept = EscPosParser.Parse(data, rules: new RuleSet { KeepSectionHeaders = true })!;
        Assert.Contains("--- Whole ---", kept.Items[0].Modifiers);

        var dropped = EscPosParser.Parse(data, rules: new RuleSet { KeepSectionHeaders = false })!;
        Assert.DoesNotContain("--- Whole ---", dropped.Items[0].Modifiers ?? "");
        Assert.Contains("MUSHROOM", dropped.Items[0].Modifiers);
    }

    [Fact]
    public void CustomStripPatterns_DropsExactLine()
    {
        var data = Ticket("Order: 1 Server: Test", "Table 1", "----------",
            "1 Burger", "     Table Ready", "     Extra Cheese");

        var rules = new RuleSet { CustomStripPatterns = ["Table Ready"] };
        var order = EscPosParser.Parse(data, rules: rules)!;

        Assert.DoesNotContain("Table Ready", order.Items[0].ModifierList);
        Assert.Contains("Extra Cheese", order.Items[0].ModifierList);
    }

    [Fact]
    public void HeaderSkipKeywords_FullyReplacesTheDefaultSet()
    {
        // A site whose printer header says "EXPO STATION" instead of "KDS"/"Station 1": the
        // technician's RuleSet should drop THAT line and stop dropping the hardcoded ones,
        // proving the knob genuinely reconfigures the parser for this site rather than adding on
        // top of it.
        var data = Ticket("Order: 1 Server: Test", "EXPO STATION", "KDS", "----------", "1 Burger");

        var rules = new RuleSet { HeaderSkipKeywords = ["EXPO STATION"] };
        var order = EscPosParser.Parse(data, rules: rules)!;

        // "EXPO STATION" is dropped (matches the custom list); "KDS" is NOT in the custom list,
        // so it survives as a destination line for this site's RuleSet.
        Assert.DoesNotContain("EXPO STATION", order.Destination);
        Assert.Contains("KDS", order.Destination);
    }

    [Fact]
    public void FooterStartKeywords_CustomKeyword_StopsParsing()
    {
        var data = Ticket("Order: 1 Server: Test", "Table 1", "----------",
            "1 Burger", "END OF TICKET", "2 Fries");

        var rules = new RuleSet { FooterStartKeywords = ["END OF TICKET"] };
        var order = EscPosParser.Parse(data, rules: rules)!;

        Assert.Single(order.Items);   // "2 Fries" never parsed — it's past the footer marker
        Assert.Equal("Burger", order.Items[0].Name);
    }

    [Fact]
    public void SkipEqualsLines_False_TreatsEqualsLineAsContent()
    {
        var data = Ticket("Order: 1 Server: Test", "Table 1", "----------",
            "1 Burger", "     ===");

        var skipped = EscPosParser.Parse(data, rules: new RuleSet { SkipEqualsLines = true })!;
        Assert.Empty(skipped.Items[0].ModifierList);

        var kept = EscPosParser.Parse(data, rules: new RuleSet { SkipEqualsLines = false })!;
        Assert.Contains("===", kept.Items[0].ModifierList);
    }

    [Fact]
    public void SkipSeparatorDashes_False_TreatsDashLineAsContent()
    {
        // A pure-dash line under an item (not a header, not the ticket's own top separator).
        var data = Ticket("Order: 1 Server: Test", "Table 1", "----------",
            "1 Burger", "     ----");

        var skipped = EscPosParser.Parse(data, rules: new RuleSet { SkipSeparatorDashes = true })!;
        Assert.Empty(skipped.Items[0].ModifierList);

        var kept = EscPosParser.Parse(data, rules: new RuleSet { SkipSeparatorDashes = false })!;
        Assert.Contains("----", kept.Items[0].ModifierList);
    }

    [Fact]
    public void CustomPriceRegex_WithoutMiddleDot_StillStrips()
    {
        // Proves the rules-path price stripping does NOT rely on the '·' fast-path shortcut
        // baked into the hardcoded default — a site using a plain hyphen-price suffix must still
        // work.
        var data = Ticket("Order: 1 Server: Test", "Table 1", "----------",
            "1 Pizza", "     PEPPERONI - $2.50");

        var rules = new RuleSet { PriceRegex = @"\s*-\s*\$\s*\d+(?:\.\d+)?\s*$" };
        var order = EscPosParser.Parse(data, rules: rules)!;

        Assert.Equal("PEPPERONI", order.Items[0].Modifiers);
    }
}
