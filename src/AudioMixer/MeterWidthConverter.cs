using System.Globalization;
using System.Windows.Data;

namespace AudioMixer;

public sealed class MeterWidthConverter : IValueConverter
{
    public static float ScaleLevel(float level) => level <= 0f
        ? 0f
        : Math.Clamp((60f + 20f * MathF.Log10(level)) / 60f, 0f, 1f);

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        float level = value is float f ? f : 0f;
        double width = parameter is string s && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var w)
            ? w
            : 100.0;
        return ScaleLevel(level) * width;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}