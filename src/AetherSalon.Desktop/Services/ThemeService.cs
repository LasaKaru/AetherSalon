using System.Windows;
using System.Windows.Media;
using AetherSalon.Application.Settings;
using AetherSalon.Desktop.Behaviors;
using Microsoft.Win32;

namespace AetherSalon.Desktop.Services;

/// <summary>
/// Swaps the light/dark palette and regenerates the brand brushes from a single hex colour, live,
/// without restarting. All views use DynamicResource so every surface follows instantly.
/// </summary>
public sealed class ThemeService
{
    public static readonly string[] Themes = { "Light", "Dark", "System" };

    /// <summary>Curated brand presets shown as swatches in Settings.</summary>
    public static readonly (string Name, string Hex)[] BrandPresets =
    {
        ("Amethyst", "#8B6FD6"), ("Rose", "#D46A8C"), ("Champagne", "#C9A24A"), ("Sage", "#5E9B7E"),
        ("Ocean", "#3F84C4"), ("Terracotta", "#C96F4A"), ("Noir", "#3A3540"), ("Teal", "#2C9C9C")
    };

    public bool IsDark { get; private set; }
    public double UiScale { get; private set; } = 1.0;
    public event EventHandler? Changed;

    public void Apply(BusinessSettings s) => Apply(s.Theme, s.BrandColor, s.ReduceMotion, s.UiScale);

    public void Apply(string theme, string brandHex, bool reduceMotion, double uiScale)
    {
        var app = System.Windows.Application.Current;
        if (app is null) return;

        IsDark = theme switch
        {
            "Dark" => true,
            "System" => !SystemUsesLightTheme(),
            _ => false
        };

        var dicts = app.Resources.MergedDictionaries;
        var palette = new ResourceDictionary { Source = new Uri($"pack://application:,,,/AetherSalon;component/Themes/{(IsDark ? "Dark" : "Light")}.xaml", UriKind.Absolute) };
        var index = -1;
        for (var i = 0; i < dicts.Count; i++)
        {
            var src = dicts[i].Source?.OriginalString ?? "";
            if (src.EndsWith("Light.xaml", StringComparison.OrdinalIgnoreCase) || src.EndsWith("Dark.xaml", StringComparison.OrdinalIgnoreCase)) { index = i; break; }
        }
        if (index >= 0) dicts[index] = palette; else dicts.Insert(0, palette);

        ApplyBrand(app.Resources, ColorUtil.Parse(brandHex, Color.FromRgb(0x8B, 0x6F, 0xD6)));

        Anim.ReduceMotion = reduceMotion;
        UiScale = Math.Clamp(uiScale <= 0 ? 1 : uiScale, 0.8, 1.5);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void ApplyBrand(ResourceDictionary res, Color brand)
    {
        var onBrand = ColorUtil.Luminance(brand) > 0.45 ? Color.FromRgb(0x1E, 0x1B, 0x22) : Colors.White;
        res["C.Brand"] = brand;
        res["Brand"] = Frozen(brand);
        res["Brand.Hover"] = Frozen(ColorUtil.Shade(brand, IsDark ? 0.06 : -0.06));
        res["Brand.Soft"] = Frozen(ColorUtil.WithAlpha(brand, IsDark ? (byte)0x33 : (byte)0x1F));
        res["Brand.Softer"] = Frozen(ColorUtil.WithAlpha(brand, IsDark ? (byte)0x1A : (byte)0x10));
        res["Brand.OnBrand"] = Frozen(onBrand);
        var g = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 1) };
        g.GradientStops.Add(new GradientStop(brand, 0));
        g.GradientStops.Add(new GradientStop(ColorUtil.ShiftHue(brand, 32, 0.08), 1));
        g.Freeze();
        res["Brand.Gradient"] = g;
    }

    private static SolidColorBrush Frozen(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private static bool SystemUsesLightTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is not int v || v != 0;
        }
        catch { return true; }
    }
}
