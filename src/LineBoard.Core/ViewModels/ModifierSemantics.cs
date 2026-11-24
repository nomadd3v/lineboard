using System.Text.RegularExpressions;

namespace LineBoard.Core.ViewModels;

/// <summary>
/// Works out what a modifier line MEANS, so the gutter mark in front of it tells the truth.
///
/// The gutter used to be a hardcoded "+" on every modifier, which made a removal render as
/// "+ No Sour Cream" — a line that reads, at a glance across a kitchen, as an instruction to ADD
/// something. Cooks scan the marks, not the sentences; a wrong mark is worse than no mark.
///
/// Marks are deliberately PURE ASCII. The kitchen tablet has previously dropped or substituted
/// glyphs (that is why the item state box is drawn as vector geometry rather than a font check),
/// so no fraction, arrow or multiplication sign is used here.
/// </summary>
public static class ModifierSemantics
{
    public const string Add       = "+";
    public const string Remove    = "-";
    public const string Substitute = "->";
    public const string Double    = "2x";
    public const string Triple    = "3x";
    public const string Half      = "1/2";
    public const string Allergen  = "!";

    // Anchored at the START of the line: these are prefixes the POS emits, not words that merely
    // appear somewhere in a topping name. "Pico de Gallo" must not become a removal because it
    // contains "no", and "Jalapeno Ranch" must not match "no " either.
    private static readonly Regex RemoveRx = new(
        @"^\s*(?:no|sin|hold|without|w/?o|86|omit|minus|\-)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SubstituteRx = new(
        @"^\s*(?:sub|substitute|swap|instead\s+of|cambiar)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex DoubleRx = new(
        @"^\s*(?:double|doble|2\s*x|x\s*2)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex TripleRx = new(
        @"^\s*(?:triple|3\s*x|x\s*3)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex HalfRx = new(
        @"^\s*(?:half|light|easy|1/2|medio)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex AddRx = new(
        @"^\s*(?:(?:add|extra|xtra|more|with|con|plus)\b|\+|w/(?!o\b))",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // An allergy note is a SAFETY line, not a preparation tweak, so it outranks everything else.
    private static readonly Regex AllergenRx = new(
        // al+[eé]rg: Spanish tickets print "ALERGIA" / "Alérgeno" (2026-10-15).
        @"(?:al+[eé]rg|anaphyla|celiac|coeliac|epi\s*pen|cross\s*contam)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// The mark for a modifier, or null when the line carries no explicit instruction (a plain
    /// build component like "Chicken" or "Brown Rice"). Null lets each skin fall back to its own
    /// neutral gutter glyph — "+" on the card skins, ">" on green phosphor — instead of this
    /// class imposing one house style on every theme.
    /// </summary>
    public static string? MarkFor(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;

        // Section headers ("--- Whole ---", "--- 1st Half ---") are structure, not instructions.
        if (text.TrimStart().StartsWith("---")) return null;

        if (AllergenRx.IsMatch(text))    return Allergen;
        if (RemoveRx.IsMatch(text))      return Remove;
        if (SubstituteRx.IsMatch(text))  return Substitute;
        if (TripleRx.IsMatch(text))      return Triple;
        if (DoubleRx.IsMatch(text))      return Double;
        if (HalfRx.IsMatch(text))        return Half;
        if (AddRx.IsMatch(text))         return Add;
        return null;
    }
}
