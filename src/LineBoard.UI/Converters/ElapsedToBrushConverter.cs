using System.Globalization;
using Avalonia.Data.Converters;
using Avalonia.Media;

namespace LineBoard.UI.Converters;

public class ElapsedToBrushConverter : IMultiValueConverter
{
    private static readonly SolidColorBrush DefaultNormal = new(Color.FromRgb(29, 85, 217));
    private static readonly SolidColorBrush Warning = new(Color.FromRgb(180, 130, 0));
    private static readonly SolidColorBrush Overdue = new(Color.FromRgb(180, 40, 40));
    private static readonly SolidColorBrush Rush = new(Color.FromRgb(160, 60, 0));

    public object Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
    {
        if (values.Count < 3) return DefaultNormal;

        var isRush = values[0] is true;
        var isOverdue = values[1] is true;
        var isWarning = values[2] is true;
        var normal = values.Count > 3 && values[3] is IBrush b ? b : DefaultNormal;

        if (isOverdue) return Overdue;
        if (isWarning) return Warning;
        if (isRush) return Rush;
        return normal;
    }
}
