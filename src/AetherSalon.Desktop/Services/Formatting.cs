using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using AetherSalon.Application.Settings;
using AetherSalon.Domain.Enums;

namespace AetherSalon.Desktop.Services;

/// <summary>App-wide formatting that follows the owner's currency settings.</summary>
public static class Formatting
{
    public static BusinessSettings Settings { get; set; } = new();

    public static string Money(decimal value) => Settings.FormatMoney(value);

    public static string Duration(int minutes) =>
        minutes < 60 ? $"{minutes} min" : minutes % 60 == 0 ? $"{minutes / 60} h" : $"{minutes / 60} h {minutes % 60} min";

    public static string Relative(TimeSpan span) =>
        span.TotalMinutes < 1 ? "now" : span.TotalMinutes < 60 ? $"{(int)span.TotalMinutes} min" : $"{(int)span.TotalHours} h {span.Minutes} min";

    public static void OpenExternal(string target)
    {
        try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); }
        catch { /* no handler registered (e.g. WhatsApp not installed) */ }
    }
}

public static class StatusPalette
{
    public static Color Color(AppointmentStatus status) =>
        System.Windows.Application.Current?.TryFindResource($"Status.{status}") is Color c ? c : Colors.SlateGray;

    public static string Glyph(AppointmentStatus status) => status switch
    {
        AppointmentStatus.Booked => "",
        AppointmentStatus.Confirmed => "",
        AppointmentStatus.CheckedIn => "",
        AppointmentStatus.InService => "",
        AppointmentStatus.Completed => "",
        AppointmentStatus.NoShow => "",
        _ => ""
    };
}

public static class ColorUtil
{
    public static Color Parse(string? hex, Color fallback)
    {
        if (string.IsNullOrWhiteSpace(hex)) return fallback;
        try { return (Color)ColorConverter.ConvertFromString(hex.Trim()); }
        catch { return fallback; }
    }

    public static string ToHex(Color c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";

    public static Color WithAlpha(Color c, byte a) => System.Windows.Media.Color.FromArgb(a, c.R, c.G, c.B);

    /// <summary>Lighten (amount &gt; 0) or darken (amount &lt; 0) in HSL space.</summary>
    public static Color Shade(Color c, double amount)
    {
        var (h, s, l) = ToHsl(c);
        return FromHsl(h, s, Math.Clamp(l + amount, 0, 1), c.A);
    }

    public static Color ShiftHue(Color c, double degrees, double lightness = 0)
    {
        var (h, s, l) = ToHsl(c);
        return FromHsl((h + degrees + 360) % 360, s, Math.Clamp(l + lightness, 0, 1), c.A);
    }

    public static double Luminance(Color c)
    {
        static double Ch(byte v) { var x = v / 255.0; return x <= 0.03928 ? x / 12.92 : Math.Pow((x + 0.055) / 1.055, 2.4); }
        return 0.2126 * Ch(c.R) + 0.7152 * Ch(c.G) + 0.0722 * Ch(c.B);
    }

    private static (double H, double S, double L) ToHsl(Color c)
    {
        double r = c.R / 255.0, g = c.G / 255.0, b = c.B / 255.0;
        double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b));
        double h = 0, s, l = (max + min) / 2;
        if (max == min) s = 0;
        else
        {
            var d = max - min;
            s = l > 0.5 ? d / (2 - max - min) : d / (max + min);
            if (max == r) h = (g - b) / d + (g < b ? 6 : 0);
            else if (max == g) h = (b - r) / d + 2;
            else h = (r - g) / d + 4;
            h *= 60;
        }
        return (h, s, l);
    }

    private static Color FromHsl(double h, double s, double l, byte a)
    {
        double r, g, b;
        if (s == 0) r = g = b = l;
        else
        {
            double q = l < 0.5 ? l * (1 + s) : l + s - l * s, p = 2 * l - q, hk = h / 360;
            r = Hue(p, q, hk + 1.0 / 3); g = Hue(p, q, hk); b = Hue(p, q, hk - 1.0 / 3);
        }
        return System.Windows.Media.Color.FromArgb(a, (byte)Math.Round(r * 255), (byte)Math.Round(g * 255), (byte)Math.Round(b * 255));

        static double Hue(double p, double q, double t)
        {
            if (t < 0) t += 1;
            if (t > 1) t -= 1;
            if (t < 1.0 / 6) return p + (q - p) * 6 * t;
            if (t < 1.0 / 2) return q;
            if (t < 2.0 / 3) return p + (q - p) * (2.0 / 3 - t) * 6;
            return p;
        }
    }
}
