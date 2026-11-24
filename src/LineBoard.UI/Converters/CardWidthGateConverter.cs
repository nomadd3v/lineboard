using System.Globalization;
using Avalonia.Data.Converters;

namespace LineBoard.UI.Converters;

/// <summary>
/// "Only show this when the card is at least N px wide." Secondary ticket chrome - the
/// order-type badge in the status band, the server name beside the destination - is worth
/// having on a 300px card and pure noise on the 180px cards a portrait tablet produces, where
/// it either trims to "D..." or squeezes the destination (hierarchy #2) down to "TABL...".
///
/// Single-value form: width -> bool. Multi-value form: [bool gate, width] -> bool, so a
/// badge that also depends on a view-model flag (HasOrderType) needs one binding, not two.
/// The threshold is the ConverterParameter in px (default 240).
/// </summary>
public class CardWidthGateConverter : IValueConverter, IMultiValueConverter
{
    private const double DefaultThreshold = 240;

    /// <summary>"240" = show at 240px and up; "!240" = show BELOW 240px (the narrow-only twin).</summary>
    private static (double threshold, bool invert) Parse(object? parameter)
    {
        if (parameter is double d) return (d, false);
        if (parameter is not string s) return (DefaultThreshold, false);
        var invert = s.StartsWith('!');
        var body = invert ? s[1..] : s;
        return (double.TryParse(body, NumberStyles.Float, CultureInfo.InvariantCulture, out var t) ? t : DefaultThreshold, invert);
    }

    private static bool Wide(double width, object? parameter)
    {
        var (threshold, invert) = Parse(parameter);
        // Before the first layout pass the width is 0; fail OPEN (treat as wide) so the first
        // frame is not missing chrome that the settled layout then pops in.
        var wide = width <= 0 || width >= threshold;
        return invert ? !wide : wide;
    }

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => Wide(value is double w ? w : 0, parameter);

    public object Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
    {
        var gate  = values.Count > 0 && values[0] is bool b ? b : true;
        var width = values.Count > 1 && values[1] is double w ? w : 0;
        return gate && Wide(width, parameter);
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
