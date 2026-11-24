using System.Globalization;
using LineBoard.UI.Converters;

namespace LineBoard.Tests;

/// <summary>
/// Ticket width is what decides how many tickets a cook can see. Clean Square's density pass
/// (the owner, 2026-10-02: "Tighten it up") made that skin size its own columns from the text size
/// instead of the COLUMNS setting, and "apply this same rules to each" (2026-10-04) carries the
/// same rule skin by skin (CardWidthConverter.TextSizedEm). Every text-sized skin is swept here;
/// a skin not yet migrated keeps COLUMNS as its ceiling. Pin both.
/// </summary>
public class CardWidthConverterTests
{
    private static double Width(double panel, int font, string theme, int columns, bool columnFlow = true) =>
        (double)new CardWidthConverter().Convert(
            [panel, font, theme, columns, columnFlow], typeof(double), null, CultureInfo.InvariantCulture);

    private static int Columns(double panel, int font, string theme, int configured)
    {
        var w = Width(panel, font, theme, configured);
        return (int)Math.Round((panel - 18) / (w + 14));
    }

    public static TheoryData<string> TextSizedSkins()
    {
        var data = new TheoryData<string>();
        foreach (var skin in CardWidthConverter.TextSizedEm.Keys) data.Add(skin);
        return data;
    }

    [Theory]
    [InlineData(1920, 22, 7)]
    [InlineData(1920, 23, 7)]
    [InlineData(1280, 22, 5)]
    [InlineData(1280, 23, 5)]
    [InlineData(1024, 22, 4)]
    [InlineData(1024, 23, 4)]
    public void CleanSquare_WholeCardsExactlyFillTheWidth(double panel, int font, int expectedColumns)
    {
        // Sideways paging (the default): no gutter, N cards + their 10px margins == the viewport.
        var n = CardWidthConverter.CleanSquareColumns(panel, font, columnFlow: true);
        Assert.Equal(expectedColumns, n);
        var w = Width(panel, font, "CleanSquare", 4, columnFlow: true);
        // N whole-pixel cards fill the viewport to within less than one card margin (5px),
        // so the next column's own margin keeps it off-screen: no partial card, ever.
        var total = n * (w + CardWidthConverter.CleanSquareMargin);
        Assert.Equal(w, Math.Floor(w));
        Assert.True(Math.Abs(panel - total) <= 5, $"off by {panel - total}px: outside the 5px margins");
        // COLUMNS is not a ceiling for this skin.
        Assert.Equal(w, Width(panel, font, "CleanSquare", 12, columnFlow: true));
    }

    [Theory]
    [MemberData(nameof(TextSizedSkins))]
    public void TextSized_WholeCardsExactlyFillTheWidth_AtTheShippingSizes(string skin)
    {
        foreach (var panel in new double[] { 1920, 1280, 1024 })
        foreach (var font in new[] { 22, 23 })
        {
            var n = CardWidthConverter.TextSizedColumns(panel, font, columnFlow: true, skin);
            var w = Width(panel, font, skin, 4, columnFlow: true);
            var total = n * (w + CardWidthConverter.CardMargin);
            Assert.Equal(w, Math.Floor(w));
            Assert.True(Math.Abs(panel - total) <= 5, $"{skin} {panel} @{font}: off by {panel - total}px");
            // COLUMNS is not a ceiling for a text-sized skin.
            Assert.Equal(w, Width(panel, font, skin, 12, columnFlow: true));
            Assert.Equal(w, Width(panel, font, skin, 1, columnFlow: true));
        }
    }

    [Theory]
    [MemberData(nameof(TextSizedSkins))]
    public void TextSized_RowsLayoutKeepsTheScrollbarGutter(string skin)
    {
        var n = CardWidthConverter.TextSizedColumns(1920, 22, columnFlow: false, skin);
        var w = Width(1920, 22, skin, 4, columnFlow: false);
        var total = n * (w + CardWidthConverter.CardMargin);
        Assert.True(Math.Abs(1920 - 18 - total) <= 5, $"{skin} total {total}");
    }

    [Theory]
    [MemberData(nameof(TextSizedSkins))]
    public void TextSized_NeverShowsAPartialCard_AtAnyWidthOrTextSize(string skin)
    {
        for (var panel = 800; panel <= 2560; panel++)
        for (var font = 20; font <= 32; font += 2)
        {
            // Up to 11 columns (2560px at 20pt) the fit is always inside the 5px margins.
            var n = CardWidthConverter.TextSizedColumns(panel, font, true, skin);
            var w = Width(panel, font, skin, 4, true);
            var spare = panel - n * (w + CardWidthConverter.CardMargin);
            Assert.True(Math.Abs(spare) <= 5, $"{skin} panel {panel} font {font}: off by {spare}px");
        }
    }

    [Theory]
    [MemberData(nameof(TextSizedSkins))]
    public void TextSized_TextSizeIsTheDensityControl(string skin)
    {
        Assert.True(CardWidthConverter.TextSizedColumns(1920, 18, true, skin) > CardWidthConverter.TextSizedColumns(1920, 22, true, skin));
        Assert.True(CardWidthConverter.TextSizedColumns(1920, 30, true, skin) < CardWidthConverter.TextSizedColumns(1920, 22, true, skin));
    }

    [Theory]
    [InlineData("Charcoal")]
    [InlineData("LiveOps")]
    [InlineData("ClassicContrast")]
    [InlineData("DarkKitchen")]
    [InlineData("DenseTerminal")]
    [InlineData("GreenTerminal")]
    [InlineData("ModernMonochrome")]
    [InlineData("Fleet")]
    public void FullWidthBoards_SevenFiveFourAtTextSize23(string skin)
    {
        Assert.Equal(7, CardWidthConverter.TextSizedColumns(1920, 23, true, skin));
        Assert.Equal(5, CardWidthConverter.TextSizedColumns(1280, 23, true, skin));
        Assert.Equal(4, CardWidthConverter.TextSizedColumns(1024, 23, true, skin));
    }

    [Fact]
    public void HybridExpo_SixFourThreeBesideItsQueueRail()
    {
        // Hybrid's board is the card area beside the 250px QUEUE rail: 1656 / 1016 / 760px.
        Assert.Equal(6, CardWidthConverter.TextSizedColumns(1656, 23, true, "HybridExpo"));
        Assert.Equal(4, CardWidthConverter.TextSizedColumns(1016, 23, true, "HybridExpo"));
        Assert.Equal(3, CardWidthConverter.TextSizedColumns(760, 23, true, "HybridExpo"));
    }

    [Fact]
    public void TouchWorkflow_SixFourThreeBesideItsQueueRail()
    {
        // TouchWorkflow rides HybridCardTemplate and the same QUEUE rail.
        Assert.Equal(6, CardWidthConverter.TextSizedColumns(1656, 23, true, "TouchWorkflow"));
        Assert.Equal(4, CardWidthConverter.TextSizedColumns(1016, 23, true, "TouchWorkflow"));
        Assert.Equal(3, CardWidthConverter.TextSizedColumns(760, 23, true, "TouchWorkflow"));
    }

    // Density pass (the owner, 2026-10-04 "apply this same rules to each"): every shipping skin sizes
    // its columns from TEXT SIZE. COLUMNS is now only a ceiling for an unrecognised preset.
    [Theory]
    [InlineData("CleanSquare")]
    [InlineData("Charcoal")]
    [InlineData("HybridExpo")]
    [InlineData("LiveOps")]
    [InlineData("ClassicContrast")]
    [InlineData("DarkKitchen")]
    [InlineData("DenseTerminal")]
    [InlineData("GreenTerminal")]
    [InlineData("ModernMonochrome")]
    [InlineData("TouchWorkflow")]
    [InlineData("Fleet")]
    public void EverySkin_IsTextSized(string skin)
    {
        Assert.True(CardWidthConverter.IsTextSized(skin));
        // COLUMNS no longer changes the count.
        Assert.Equal(Columns(1920, 23, skin, 2), Columns(1920, 23, skin, 8));
    }

    [Fact]
    public void UnknownPreset_StillHonoursColumnsAsACeiling()
    {
        Assert.False(CardWidthConverter.IsTextSized("SomeFutureSkin"));
        Assert.False(CardWidthConverter.IsTextSized(null));
        Assert.Equal(4, Columns(1920, 22, "SomeFutureSkin", 4));
        Assert.Equal(6, Columns(1920, 22, "SomeFutureSkin", 6));
    }
}
