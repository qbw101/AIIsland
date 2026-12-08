using System.Globalization;
using Avalonia.Data.Converters;

namespace ClassIsland.AISmartClass.Controls;

/// <summary>Keeps the label smaller than the body when a component opts out of host font sizes.</summary>
public sealed class ComponentLabelSizeConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is double size && double.IsFinite(size) && size > 0 ? size * 11 / 14 : 11d;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
