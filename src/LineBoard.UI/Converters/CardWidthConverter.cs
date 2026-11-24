using System.Globalization;
using Avalonia.Data.Converters;

namespace LineBoard.UI.Converters;

/// <summary>
/// Computes ticket width from the actual workspace. The configured column count is
/// an upper limit: narrower windows automatically use fewer columns, and a ticket is
/// never allowed to be wider than the measured viewport.
/// Values: [0] panel width, [1] item font size, [2] theme, [3] configured columns,
///         [4] (optional) IsColumnFlow - sideways paging has no vertical scrollbar gutter.
/// </summary>
public class CardWidthConverter : IMultiValueConverter
{
    private const double ScrollbarAllowance = 18; // Auto vertical scrollbar
    private const double PerCardSlack = 14;        // card margin + border headroom
    private const double FallbackWidth = 320;
    private const double AbsoluteMinimumWidth = 160;

    /// <summary>
    /// values: [0] panel width, [1] text size, [2] skin, [3] configured columns, [4] column-flow.
    /// Text-sized skins get a width from <see cref="TextSizedWidth"/>; other skins get the board
    /// split into the configured number of columns, capped to however many readable-width cards fit.
    /// </summary>
    public object Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
    {
        var panelWidth = values.Count > 0 && values[0] is double w ? w : 0;
        var fontSize = values.Count > 1 && values[1] is int f ? f : 22;
        var theme = values.Count > 2 ? values[2]?.ToString() : null;
        var configuredColumns = values.Count > 3 && values[3] is int c ? c : 4;
        var columnFlow = values.Count > 4 && values[4] is bool flow && flow;

        if (panelWidth <= 0) return FallbackWidth;

        if (IsTextSized(theme)) return TextSizedWidth(panelWidth, fontSize, columnFlow, theme);

        var available = Math.Max(AbsoluteMinimumWidth, panelWidth - ScrollbarAllowance);
        var readableWidth = string.Equals(theme, "HybridExpo", StringComparison.Ordinal)
            ? Math.Max(220, fontSize * 10.0)
            : Math.Max(180, fontSize * 8.0);
        var fittingColumns = Math.Max(1, (int)Math.Floor(
            available / (readableWidth + PerCardSlack)));
        var columns = Math.Min(Math.Clamp(configuredColumns, 1, 12), fittingColumns);
        var width = available / columns - PerCardSlack;

        // At pathological remote-console sizes readability necessarily gives way to
        // fitting the live viewport. Text inside the card wraps and remains scrollable.
        return Math.Clamp(width, AbsoluteMinimumWidth,
            Math.Max(AbsoluteMinimumWidth, available - PerCardSlack));
    }

    /// <summary>
    /// A text-sized card's horizontal Margin (5 each side) - the only per-card slack it has.
    /// Every skin in <see cref="TextSizedEm"/> uses Margin="5,y" on its card Border.
    /// </summary>
    public const double CardMargin = 10;

    /// <summary>Kept for the Clean Square call sites and tests; same value as <see cref="CardMargin"/>.</summary>
    public const double CleanSquareMargin = CardMargin;

    /// <summary>
    /// Density rule:
    /// the skins whose card is sized from the TEXT SIZE, with the readable width of each in em
    /// of the item size. About 10.5 em keeps "Chicken Tenders" on one line beside the qty column;
    /// a skin with a wider fixed gutter (a state box) needs a little more. The COLUMNS setting is
    /// not a ceiling for these skins - TEXT SIZE is the density control.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, double> TextSizedEm = new Dictionary<string, double>(StringComparer.Ordinal)
    {
        ["CleanSquare"] = 10.5,
        ["HighContrast"] = 10.5,
        ["Charcoal"] = 10.5,
        ["HybridExpo"] = 10.5,
        ["LiveOps"] = 10.5,
        ["ClassicContrast"] = 10.5,
        ["DarkKitchen"] = 10.5,
        ["DenseTerminal"] = 10.5,
        ["GreenTerminal"] = 10.5,
        ["ModernMonochrome"] = 10.5,
        ["TouchWorkflow"] = 10.5,
        ["Fleet"] = 10.5,
    };

    public static bool IsTextSized(string? theme) => theme is not null && TextSizedEm.ContainsKey(theme);

    /// <summary>How many whole cards a board of this width takes at this text size, for a text-sized skin.</summary>
    public static int TextSizedColumns(double panelWidth, int fontSize, bool columnFlow, string theme)
    {
        var usable = TextSizedUsable(panelWidth, columnFlow);
        var em = TextSizedEm.TryGetValue(theme, out var e) ? e : 10.5;
        var readable = Math.Max(200, fontSize * em);
        return Math.Max(1, (int)Math.Floor(usable / (readable + CardMargin)));
    }

    /// <summary>How many Clean Square cards a board of this width takes at this text size.</summary>
    public static int CleanSquareColumns(double panelWidth, int fontSize, bool columnFlow) =>
        TextSizedColumns(panelWidth, fontSize, columnFlow, "CleanSquare");

    private static double TextSizedUsable(double panelWidth, bool columnFlow) =>
        // Sideways paging puts its scrollbar along the bottom, so the full width is cards;
        // the rows layout keeps a vertical scrollbar gutter on the right.
        Math.Max(AbsoluteMinimumWidth, panelWidth - (columnFlow ? 0 : ScrollbarAllowance));

    /// <summary>
    /// Text-sized card width (Clean Square first, then every skin): the card is sized from the
    /// text alone and the board takes as many WHOLE cards as fit, sized so N cards plus their
    /// margins equal the viewport exactly: no partial card at the right edge, and a sideways page
    /// is exactly N cards.
    /// </summary>
    private static double TextSizedWidth(double panelWidth, int fontSize, bool columnFlow, string? theme)
    {
        var usable = TextSizedUsable(panelWidth, columnFlow);
        var columns = TextSizedColumns(panelWidth, fontSize, columnFlow, theme!);
        // Whole pixels: layout rounding would otherwise round 264.29 UP to 265 per card and push
        // the 7th card 5px past a 1920 viewport. Flooring leaves at most (N-1)px spare at the
        // right, which is less than a card's 5px margin, so the next column never shows.
        var width = Math.Floor(usable / columns) - CardMargin;
        // Flooring leaves up to N-1 px spare. Round to the nearer fit: either the spare
        // or the overflow is then at most N/2 px, which for any board up to 11 columns
        // stays inside the 5px margins - no neighbour's face peeks in, no face is clipped.
        var spare = usable - columns * (width + CardMargin);
        if (spare > columns / 2.0) width += 1;
        return Math.Max(AbsoluteMinimumWidth, width);
    }
}
