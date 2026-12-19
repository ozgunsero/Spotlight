using System.Globalization;
using System.Windows.Data;

namespace Spotlight.Converters;

/// <summary>
/// RadioButton.IsChecked ile enum ozelliklerini iki yonlu baglar.
/// Kullanim: IsChecked="{Binding Backdrop, Converter={StaticResource EnumMatch}, ConverterParameter=Acrylic}"
/// </summary>
public sealed class EnumMatchConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is not null && parameter is string name &&
        string.Equals(value.ToString(), name, StringComparison.Ordinal);

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is true && parameter is string name)
        {
            Type enumType = Nullable.GetUnderlyingType(targetType) ?? targetType;
            if (enumType.IsEnum && Enum.TryParse(enumType, name, out object? parsed))
                return parsed!;
        }

        // Secim kaldirildiginda kaynagi degistirme.
        return Binding.DoNothing;
    }
}

/// <summary>Sayiyi "%" metnine cevirir (0.20 -> "%20").</summary>
public sealed class RatioToPercentConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is double d ? "%" + Math.Round(d * 100) : string.Empty;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}
