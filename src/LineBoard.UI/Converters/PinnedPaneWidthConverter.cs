using System.Globalization;
using Avalonia.Data.Converters;

namespace LineBoard.UI.Converters;

/// <summary>
/// Caps the pinned pane at half the board, rounded DOWN to whole cards. Its panel is a
/// non-wrapping horizontal StackPanel, so without a cap a long run of in-progress tickets takes
/// the whole width and leaves the queue nothing to draw in. A plain half was not enough: cards
/// are sized so a whole number fit the FULL board, so half of an odd count (5 at 1280x800) cut
/// the third pinned ticket in two at mid-screen, and the queue's first ticket sat against the cut.
/// Same values as <see cref="CardWidthConverter"/>.
/// </summary>
public class PinnedPaneWidthConverter : IMultiValueConverter
{
    private static readonly CardWidthConverter CardWidth = new();

    public object Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
    {
        var boardWidth = values.Count > 0 && values[0] is double w ? w : 0;
        if (boardWidth <= 0) return double.PositiveInfinity;

        var cardWidth = (double)CardWidth.Convert(values, targetType, parameter, culture);
        var stride = cardWidth + CardWidthConverter.CardMargin;
        var cards = Math.Max(1, (int)Math.Floor(boardWidth / 2 / stride));
        return cards * stride;
    }
}
