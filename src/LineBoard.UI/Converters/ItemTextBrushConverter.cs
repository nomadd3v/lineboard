using System;
using System.Collections.Generic;
using System.Globalization;
using Avalonia.Data.Converters;
using Avalonia.Media;

namespace LineBoard.UI.Converters;

public class ItemTextBrushConverter : IMultiValueConverter
{
    public object Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
    {
        var itemBrush = values.Count > 0 ? values[0] as IBrush : null;
        var isKitchenDone = values.Count > 1 && values[1] is true;
        var isExpoVerified = values.Count > 2 && values[2] is true;
        var doneBrush = values.Count > 3 ? values[3] as IBrush : null;
        var verifiedBrush = values.Count > 4 ? values[4] as IBrush : null;

        if (isExpoVerified && verifiedBrush is not null) return verifiedBrush;
        if (isKitchenDone && doneBrush is not null) return doneBrush;
        return itemBrush ?? Brushes.White;
    }
}
