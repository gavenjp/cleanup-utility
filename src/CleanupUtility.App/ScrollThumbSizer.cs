using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace CleanupUtility.App;

/// <summary>
/// Keeps scroll bar thumbs at least a set length. WPF's Track sizes the thumb from
/// viewport / (range + viewport) and ignores the thumb's MinHeight, so a list of 2,000 rows
/// gets a one-pixel thumb. Enlarging only the viewport the Track sees makes the thumb longer;
/// the Track still maps thumb travel to the full range, so dragging stays accurate.
/// Values: Minimum, Maximum, ViewportSize, track length. Parameter: minimum thumb length in pixels.
/// </summary>
public sealed class ScrollThumbSizer : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values.Length < 4 || values[0] is not double min || values[1] is not double max
            || values[2] is not double viewport || values[3] is not double length)
            return DependencyProperty.UnsetValue;

        double range = max - min;
        double want = double.TryParse(parameter as string, NumberStyles.Float, CultureInfo.InvariantCulture, out var p) ? p : 32;
        if (range <= 0 || double.IsNaN(viewport) || viewport <= 0 || length <= want * 1.5) return viewport;

        // Thumb length is length * v / (range + v); solve for the v that gives the wanted length.
        double current = length * viewport / (range + viewport);
        return current >= want ? viewport : range * want / (length - want);
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
