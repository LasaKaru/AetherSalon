using System.Collections;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using AetherSalon.Desktop.Services;
using AetherSalon.Domain.Enums;

namespace AetherSalon.Desktop.Converters;

public abstract class ConverterBase : IValueConverter
{
    public abstract object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture);
    public virtual object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
    protected static bool IsInvert(object? p) => string.Equals(p as string, "invert", StringComparison.OrdinalIgnoreCase);
}

/// <summary>true → Visible. Pass ConverterParameter=invert to flip.</summary>
public sealed class BoolToVisibilityConverter : ConverterBase
{
    public override object Convert(object? value, Type t, object? p, CultureInfo c) =>
        (value is true) ^ IsInvert(p) ? Visibility.Visible : Visibility.Collapsed;
}

public sealed class InverseBoolConverter : ConverterBase
{
    public override object Convert(object? value, Type t, object? p, CultureInfo c) => value is not true;
    public override object ConvertBack(object? value, Type t, object? p, CultureInfo c) => value is not true;
}

/// <summary>Non-null / non-empty → Visible. Collections are "empty" when they have no items; numbers when 0.</summary>
public sealed class HasValueToVisibilityConverter : ConverterBase
{
    public override object Convert(object? value, Type t, object? p, CultureInfo c)
    {
        var has = value switch
        {
            null => false,
            string s => !string.IsNullOrWhiteSpace(s),
            ICollection col => col.Count > 0,
            IEnumerable e => e.Cast<object>().Any(),
            int i => i != 0,
            decimal d => d != 0,
            double d => d != 0,
            _ => true
        };
        return has ^ IsInvert(p) ? Visibility.Visible : Visibility.Collapsed;
    }
}

public sealed class MoneyConverter : ConverterBase
{
    public override object Convert(object? value, Type t, object? p, CultureInfo c) => value switch
    {
        decimal d => Formatting.Money(d),
        double d => Formatting.Money((decimal)d),
        int i => Formatting.Money(i),
        _ => ""
    };
}

/// <summary>Fraction (0.15) → "15%".</summary>
public sealed class PercentConverter : ConverterBase
{
    public override object Convert(object? value, Type t, object? p, CultureInfo c) => value switch
    {
        decimal d => $"{d * 100:0.#}%",
        double d => $"{d * 100:0.#}%",
        _ => ""
    };
    public override object? ConvertBack(object? value, Type t, object? p, CultureInfo c) =>
        decimal.TryParse((value as string)?.Replace("%", "").Trim(), NumberStyles.Number, CultureInfo.CurrentCulture, out var d) ? d / 100m : Binding.DoNothing;
}

/// <summary>Looks up the themed Status.* colour for an appointment status.</summary>
public sealed class StatusToBrushConverter : ConverterBase
{
    public override object Convert(object? value, Type t, object? p, CultureInfo c)
    {
        var color = value is AppointmentStatus s ? StatusPalette.Color(s) : Colors.Gray;
        if (t == typeof(Color)) return color;
        if (string.Equals(p as string, "soft", StringComparison.OrdinalIgnoreCase)) color = Color.FromArgb(0x2A, color.R, color.G, color.B);
        return new SolidColorBrush(color);
    }
}

public sealed class HexToBrushConverter : ConverterBase
{
    public override object Convert(object? value, Type t, object? p, CultureInfo c)
    {
        var color = ColorUtil.Parse(value as string, Color.FromRgb(0x8B, 0x6F, 0xD6));
        if (string.Equals(p as string, "soft", StringComparison.OrdinalIgnoreCase)) color = Color.FromArgb(0x26, color.R, color.G, color.B);
        if (t == typeof(Color)) return color;
        return new SolidColorBrush(color);
    }
}

/// <summary>Two-way radio binding: IsChecked="{Binding Mode, Converter={StaticResource Equals}, ConverterParameter=Week}".</summary>
public sealed class EqualsConverter : ConverterBase
{
    public override object Convert(object? value, Type t, object? p, CultureInfo c)
    {
        var param = p?.ToString() ?? "";
        var negate = param.StartsWith('!');
        if (negate) param = param[1..];
        var equal = string.Equals(value?.ToString(), param, StringComparison.OrdinalIgnoreCase) ^ negate;
        return t == typeof(Visibility) ? (equal ? Visibility.Visible : Visibility.Collapsed) : equal;
    }

    public override object? ConvertBack(object? value, Type t, object? p, CultureInfo c)
    {
        if (value is not true || p is null) return Binding.DoNothing;
        var target = Nullable.GetUnderlyingType(t) ?? t;
        if (target.IsEnum) return Enum.Parse(target, p.ToString()!, true);
        if (target == typeof(int)) return int.Parse(p.ToString()!, CultureInfo.InvariantCulture);
        return p.ToString();
    }
}

/// <summary>"CheckedIn" → "Checked in".</summary>
public sealed partial class HumanizeConverter : ConverterBase
{
    public override object Convert(object? value, Type t, object? p, CultureInfo c) => Humanize(value?.ToString());

    public static string Humanize(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var spaced = Splitter().Replace(s, " $1").Trim();
        return spaced.Length <= 1 ? spaced : spaced[0] + spaced[1..].ToLowerInvariant();
    }

    [GeneratedRegex("(?<=[a-z0-9])([A-Z])")]
    private static partial Regex Splitter();
}

/// <summary>Multiplies a number by the parameter (used for proportional bar widths).</summary>
public sealed class ScaleConverter : ConverterBase
{
    public override object Convert(object? value, Type t, object? p, CultureInfo c)
    {
        var v = System.Convert.ToDouble(value ?? 0, CultureInfo.InvariantCulture);
        var f = double.TryParse(p as string, NumberStyles.Any, CultureInfo.InvariantCulture, out var x) ? x : 1;
        return Math.Max(0, v * f);
    }
}

/// <summary>Decimal ↔ text that tolerates empty input (→ 0) and currency symbols.</summary>
public sealed class DecimalTextConverter : ConverterBase
{
    public override object Convert(object? value, Type t, object? p, CultureInfo c) =>
        value is decimal d ? d.ToString(p as string ?? "0.##", c) : value?.ToString() ?? "";

    public override object? ConvertBack(object? value, Type t, object? p, CultureInfo c)
    {
        var s = (value as string ?? "").Trim();
        foreach (var ch in new[] { "$", "€", "£", "Rs", "%", "," }) s = s.Replace(ch, "");
        if (s.Length == 0) return 0m;
        return decimal.TryParse(s, NumberStyles.Number, c, out var d) ? d : Binding.DoNothing;
    }
}

public sealed class InitialsConverter : ConverterBase
{
    public override object Convert(object? value, Type t, object? p, CultureInfo c)
    {
        var parts = (value as string ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return string.Concat(parts.Take(2).Select(x => char.ToUpperInvariant(x[0])));
    }
}

/// <summary>Relative day label: Today / Tomorrow / Mon 12 Jan.</summary>
public sealed class FriendlyDateConverter : ConverterBase
{
    public override object Convert(object? value, Type t, object? p, CultureInfo c)
    {
        if (value is not DateTime d) return "";
        var today = DateTime.Today;
        var label = d.Date == today ? "Today" : d.Date == today.AddDays(1) ? "Tomorrow" : d.Date == today.AddDays(-1) ? "Yesterday" : d.ToString("ddd d MMM", c);
        return p as string == "time" ? $"{label}, {d:h:mm tt}" : label;
    }
}

/// <summary>Visible only when every bound value is true.</summary>
public sealed class AllTrueToVisibilityConverter : IMultiValueConverter
{
    public static readonly AllTrueToVisibilityConverter Instance = new();

    public object Convert(object[] values, Type targetType, object? parameter, CultureInfo culture) =>
        values.All(v => v is true) ? Visibility.Visible : Visibility.Collapsed;

    public object[] ConvertBack(object value, Type[] targetTypes, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>Visible when all bound values have the same text (case-insensitive) — e.g. the selected colour swatch.</summary>
public sealed class SameTextToVisibilityConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object? parameter, CultureInfo culture)
    {
        var texts = values.Select(v => v?.ToString() ?? "").ToList();
        return texts.Count > 1 && texts.All(t => string.Equals(t, texts[0], StringComparison.OrdinalIgnoreCase)) ? Visibility.Visible : Visibility.Collapsed;
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>Number → star GridLength, for proportional bars (service timelines, stock levels).</summary>
public sealed class StarConverter : ConverterBase
{
    public override object Convert(object? value, Type t, object? p, CultureInfo c)
    {
        var d = value switch { double x => x, int i => i, decimal m => (double)m, _ => 0 };
        return new GridLength(Math.Max(0, d), GridUnitType.Star);
    }
}

/// <summary>File path → image, loaded fully into memory so the file is never locked. Empty/missing → null.</summary>
public sealed class PathToImageConverter : ConverterBase
{
    public override object? Convert(object? value, Type t, object? p, CultureInfo c)
    {
        if (value is not string path || string.IsNullOrWhiteSpace(path) || !System.IO.File.Exists(path)) return null;
        try
        {
            var img = new System.Windows.Media.Imaging.BitmapImage();
            img.BeginInit();
            img.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
            img.UriSource = new Uri(path, UriKind.Absolute);
            img.DecodePixelWidth = 256;
            img.EndInit();
            img.Freeze();
            return img;
        }
        catch
        {
            return null;
        }
    }
}
