using System;
using System.Collections.Generic;
using System.Globalization;
using Avalonia.Data.Converters;
using Avalonia.Media;

namespace LineBoard.UI.Converters;

/// <summary>
/// Picks the brush for a modifier line: pizza section dividers ("--- Whole ---",
/// "--- 1st Half ---" — anything wrapped in dashes) render in a distinct header
/// colour so they read as section separators; everything else uses the configured
/// modifier colour. values: [0] = modifier text (string), [1] = modifier IBrush,
/// [2] = the active skin's section-header IBrush.
/// </summary>
public class ModifierBrushConverter : IMultiValueConverter
{
    private static readonly IBrush FallbackHeaderBrush = new SolidColorBrush(Color.Parse("#54D6F0"));

    public object Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
    {
        var text = values.Count > 0 ? values[0] as string : null;
        var modBrush = values.Count > 1 ? values[1] as IBrush : null;
        var headerBrush = values.Count > 2 && values[2] is IBrush brush ? brush : FallbackHeaderBrush;
        var isKitchenDone = values.Count > 3 && values[3] is true;
        var isExpoVerified = values.Count > 4 && values[4] is true;
        var doneBrush = values.Count > 5 ? values[5] as IBrush : null;
        var verifiedBrush = values.Count > 6 ? values[6] as IBrush : null;

        if (!string.IsNullOrWhiteSpace(text))
        {
            var t = text.Trim();
            if (t.Length > 2 && t[0] == '-' && t[^1] == '-')
                return headerBrush;
        }
        if (isExpoVerified && verifiedBrush is not null) return verifiedBrush;
        if (isKitchenDone && doneBrush is not null) return doneBrush;
        return modBrush ?? Brushes.White;
    }
}
