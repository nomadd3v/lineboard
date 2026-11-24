using LineBoard.Core.ViewModels;

namespace LineBoard.Tests;

/// <summary>
/// The gutter mark in front of a modifier must tell the truth.
///
/// It used to be a hardcoded "+" on every line, so a removal rendered as "+ No Sour Cream" —
/// which reads as an instruction to ADD, at exactly the glance-speed a cook works at. These
/// tests pin the classification and, just as importantly, pin the NON-matches: topping names
/// that merely contain a keyword must stay plain build components.
/// </summary>
public class ModifierSemanticsTests
{
    [Theory]
    [InlineData("No Onions")]
    [InlineData("no sour cream")]
    [InlineData("Sin Cebolla")]        // Spanish contract
    [InlineData("Hold the Mayo")]
    [InlineData("Without Ice")]
    [InlineData("W/O Pickles")]
    [InlineData("86 Bacon")]
    [InlineData("Omit Salt")]
    public void Removals_MarkedMinus(string text)
        => Assert.Equal(ModifierSemantics.Remove, ModifierSemantics.MarkFor(text));

    [Theory]
    [InlineData("Add Bacon")]
    [InlineData("Extra Cheese")]
    [InlineData("More Sauce")]
    [InlineData("W/ Ranch")]
    [InlineData("Con Queso Extra")]
    public void Additions_MarkedPlus(string text)
        => Assert.Equal(ModifierSemantics.Add, ModifierSemantics.MarkFor(text));

    [Theory]
    [InlineData("Double Meat")]
    [InlineData("2x Shot")]
    [InlineData("x2 Cheese")]
    [InlineData("Doble Carne")]
    public void Doubles_Marked2x(string text)
        => Assert.Equal(ModifierSemantics.Double, ModifierSemantics.MarkFor(text));

    [Theory]
    [InlineData("Triple Meat")]
    [InlineData("3x Espresso")]
    public void Triples_Marked3x(string text)
        => Assert.Equal(ModifierSemantics.Triple, ModifierSemantics.MarkFor(text));

    [Theory]
    [InlineData("Half Rice")]
    [InlineData("Light Sauce")]
    [InlineData("Easy Ice")]
    [InlineData("1/2 Portion")]
    public void Halves_MarkedHalf(string text)
        => Assert.Equal(ModifierSemantics.Half, ModifierSemantics.MarkFor(text));

    [Theory]
    [InlineData("Sub Sweet Potato Fries")]
    [InlineData("Swap Brown Rice")]
    [InlineData("Substitute GF Bun")]   // a substitution, NOT an allergy flag
    public void Substitutions_MarkedArrow(string text)
        => Assert.Equal(ModifierSemantics.Substitute, ModifierSemantics.MarkFor(text));

    [Theory]
    [InlineData("Allergen: Tree Nuts")]
    [InlineData("ALERGIA: MANI")]          // Spanish tickets (2026-10-15)
    [InlineData("Alérgeno: Mariscos")]
    [InlineData("NO CROSS CONTAMINATION")]   // a removal by wording, but a SAFETY line first
    [InlineData("Severe Shellfish Allergy")]
    public void AllergyLines_OutrankEverythingElse(string text)
        => Assert.Equal(ModifierSemantics.Allergen, ModifierSemantics.MarkFor(text));

    [Theory]
    [InlineData("Chicken")]
    [InlineData("Brown Rice")]
    [InlineData("Pico de Gallo")]     // contains "no" — must NOT read as a removal
    [InlineData("Jalapeno Ranch")]    // ditto
    [InlineData("Normal Prep")]       // starts with "no" letters but not the word
    [InlineData("Mozzarella")]
    [InlineData("--- Whole ---")]     // section header, not an instruction
    [InlineData("GF Confirmed")]      // a DIET choice, not a declared allergy: "!" must stay rare
    public void PlainComponents_HaveNoMark(string text)
        => Assert.Null(ModifierSemantics.MarkFor(text));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void EmptyInput_HasNoMark(string? text)
        => Assert.Null(ModifierSemantics.MarkFor(text));

    [Fact]
    public void SkinsKeepTheirOwnNeutralGlyph()
    {
        var item = new LineBoard.Core.Models.OrderItem
        {
            Name = "Burrito Bowl",
            Modifiers = "Chicken\nNo Sour Cream",
        };
        var line = new ItemLineViewModel(0, item);

        // Plain component: each skin falls back to its own gutter glyph.
        Assert.Equal("+", line.Modifiers[0].PlusMark);
        Assert.Equal(">", line.Modifiers[0].ChevronMark);
        Assert.False(line.Modifiers[0].IsCritical);

        // Removal: the semantic mark wins on EVERY skin — this is the bug that started it.
        Assert.Equal("-", line.Modifiers[1].PlusMark);
        Assert.Equal("-", line.Modifiers[1].ChevronMark);
        Assert.True(line.Modifiers[1].IsCritical);
    }
}
