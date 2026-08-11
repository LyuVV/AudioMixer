using System.Globalization;
using System.Windows.Data;

namespace AudioMixer;

public sealed class MeterWidthConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        float level = value is float f ? f : 0f;
        double width = parameter is string s && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var w)
            ? w
            : 100.0;
        return Math.Clamp(level, 0f, 1f) * width;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}