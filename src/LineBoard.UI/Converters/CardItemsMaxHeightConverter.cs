using System.Globalization;
using Avalonia.Data.Converters;

namespace LineBoard.UI.Converters;

/// <summary>
/// Caps a ticket's item list at what the board can actually show, so a ticket longer than
/// the screen scrolls inside its own card instead of being clipped away.
///
/// The column-fill layout pins the queue pane to the board height and disables vertical
/// scrolling (scrolling sideways is the whole point). A card taller than that had its tail
/// silently cut off with no way to reach it - on Charcoal a ten-item ticket showed six
/// (tablet, 2026-09-23). Binding the item list's MaxHeight to this keeps short cards sized to
/// their own content - which is what makes column packing work at all - while a long card
/// stops growing at the board edge and scrolls internally.
///
/// LONG TICKETS: CARRY OVER (2026-10-05, the default) removes the cap: the board splits a long
/// ticket into continuation cards that each fit, so a cap could only ever cut in early (the
/// fixed chrome allowance is an estimate) and leave a residual scroll inside a card.
///
/// Single value: the card area's measured height. Multi value: [0] that height, [1] IsCarryOver.
/// Parameter (optional): chrome allowance override.
/// </summary>
public class CardItemsMaxHeightConverter : IValueConverter, IMultiValueConverter
{
    /// <summary>Header band + fire/hold rule + footer actions + card margins.</summary>
    private const double DefaultChromeAllowance = 150;

    /// <summary>Below this a cap is worse than none - let the card render and clip.</summary>
    private const double MinimumUsefulHeight = 120;

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => Cap(value, parameter);

    public object? Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
    {
        // Carry over: no cap at all - the part is planned to fit the pane.
        if (values.Count > 1 && values[1] is true) return double.PositiveInfinity;
        // Optional third value: the header scale (TEXT SIZE above 22 grows the header, so more chrome).
        var scale = values.Count > 2 && values[2] is double sc && sc > 1 ? sc : 1.0;
        return Cap(values.Count > 0 ? values[0] : null, parameter, scale);
    }

    private static object Cap(object? value, object? parameter, double scale = 1.0)
    {
        if (value is not double boardHeight || boardHeight <= 0) return double.PositiveInfinity;

        var chrome = DefaultChromeAllowance;
        if (parameter is not null &&
            double.TryParse(parameter.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var o))
        {
            chrome = o;
        }

        var usable = boardHeight - chrome * scale;
        return usable < MinimumUsefulHeight ? double.PositiveInfinity : usable;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
