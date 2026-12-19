using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;
using Spotlight.Models;

namespace Spotlight.Services;

/// <summary>
/// Aktif temayi uygular. Renkler tek bir ResourceDictionary icinde tutulur ve
/// yerinde guncellenir; arayuz DynamicResource kullandigi icin tema degisimi
/// uygulamayi yeniden baslatmadan aninda yansir.
/// </summary>
public static class ThemeManager
{
    private static readonly ResourceDictionary Palette = new();
    private static readonly object WatchSync = new();
    private static bool _installed;
    private static Func<AppSettings>? _settingsAccessor;
    private static bool _watchingSystemTheme;

    public static ThemePreset Current { get; private set; } = ThemePreset.All[0];

    /// <summary>Tema veya olcu ayarlari degistiginde tetiklenir.</summary>
    public static event EventHandler? ThemeChanged;

    public static void Apply(AppSettings settings)
    {
        Install();

        AppTheme resolvedTheme = settings.Theme == AppTheme.Sistem
            ? ResolveSystemTheme()
            : settings.Theme;

        if (SystemParameters.HighContrast)
        {
            ApplyHighContrastPalette(resolvedTheme);
        }
        else
        {
            Current = ThemePreset.Get(resolvedTheme);

            // --- Renkler ---
            // Zemin alfasi temadan degil kullanicinin saydamlik ayarindan gelir.
            byte surfaceAlpha = (byte)Math.Round(255 * (100 - settings.Transparency) / 100.0);
            Set("SurfaceBrush", Color.FromArgb(surfaceAlpha, Current.Surface.R, Current.Surface.G, Current.Surface.B));
            Set("SurfaceOpaqueBrush", Current.OpaqueSurface);
            Set("BorderBrushSoft", Current.Border);
            Set("TextPrimaryBrush", Current.TextPrimary);
            Set("TextSecondaryBrush", Current.TextSecondary);
            Set("TextTertiaryBrush", Current.TextTertiary);
            Set("AccentBrush", Current.Accent);
            Set("SelectionBrush", Current.Selection);
            Set("HoverBrush", Current.Hover);
            Set("SeparatorBrush", Current.Separator);

            // Aktif vurgu uzerindeki metin: WCAG goreceli parlaklik > 0.30 ise koyu metin, aksi halde beyaz.
            Color onAccent = RelativeLuminance(Current.Accent) > 0.30
                ? Color.FromRgb(18, 18, 22)
                : Colors.White;
            Set("OnAccentBrush", onAccent);
        }

        // --- Olculer (ayarlardan) ---
        Palette["ResultRowPadding"] = settings.CompactRows
            ? new Thickness(10, 4, 10, 4)
            : new Thickness(10, 7, 10, 7);

        Palette["ResultIconSize"] = settings.ShowIcons ? settings.IconSize : 0d;
        Palette["SearchFontSize"] = settings.SearchFontSize;
        Palette["ResultFontSize"] = settings.ResultFontSize;
        Palette["ResultPathFontSize"] = Math.Max(9d, settings.ResultFontSize - 3.5);
        Palette["SearchRowHeight"] = Math.Max(48d, settings.SearchFontSize * 2.45);

        ThemeChanged?.Invoke(null, EventArgs.Empty);
    }

    public static void StartSystemThemeWatch(Func<AppSettings> settingsAccessor)
    {
        ArgumentNullException.ThrowIfNull(settingsAccessor);

        lock (WatchSync)
        {
            _settingsAccessor = settingsAccessor;
            if (_watchingSystemTheme) return;

            SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
            _watchingSystemTheme = true;
        }
    }

    public static void StopSystemThemeWatch()
    {
        lock (WatchSync)
        {
            _settingsAccessor = null;
            if (!_watchingSystemTheme) return;

            SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
            _watchingSystemTheme = false;
        }
    }

    private static void OnUserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category is not (UserPreferenceCategory.General
            or UserPreferenceCategory.Accessibility
            or UserPreferenceCategory.Color
            or UserPreferenceCategory.VisualStyle))
        {
            return;
        }

        Func<AppSettings>? accessor;
        lock (WatchSync)
        {
            accessor = _settingsAccessor;
        }

        if (accessor is null) return;

        Application.Current?.Dispatcher?.BeginInvoke(() =>
        {
            AppSettings? settings = accessor();
            if (settings is not null)
                Apply(settings);
        });
    }

    private static AppTheme ResolveSystemTheme()
    {
        try
        {
            using RegistryKey? personalize = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            object? value = personalize?.GetValue("AppsUseLightTheme");
            if (value is int appsUseLightTheme && appsUseLightTheme == 0)
                return AppTheme.Gece;
        }
        catch
        {
            // Kayit defteri okunamazsa acik tema ile devam et.
        }

        return AppTheme.Aydinlik;
    }

    private static void ApplyHighContrastPalette(AppTheme resolvedTheme)
    {
        Color window = SystemColors.WindowColor;
        Color windowText = SystemColors.WindowTextColor;
        Color highlight = SystemColors.HighlightColor;
        Color highlightText = SystemColors.HighlightTextColor;
        Color grayText = SystemColors.GrayTextColor;

        // Secim ve kart zeminlerinde WindowText okunurlugunu koruyan kontrollu vurgular.
        Color selection = Color.FromArgb(0x55, highlight.R, highlight.G, highlight.B);
        Color hover = Color.FromArgb(0x20, windowText.R, windowText.G, windowText.B);

        Current = new ThemePreset(
            resolvedTheme,
            "Yüksek Kontrast",
            "Windows Yüksek Kontrast erişilebilirlik teması",
            IsDark: RelativeLuminance(window) < 0.5,
            Surface: window,
            Border: windowText,
            TextPrimary: windowText,
            TextSecondary: grayText,
            TextTertiary: grayText,
            Accent: highlight,
            Selection: selection,
            Hover: hover,
            Separator: grayText);

        Set("SurfaceBrush", window);
        Set("SurfaceOpaqueBrush", window);
        Set("BorderBrushSoft", windowText);
        Set("TextPrimaryBrush", windowText);
        Set("TextSecondaryBrush", grayText);
        Set("TextTertiaryBrush", grayText);
        Set("AccentBrush", highlight);
        Set("OnAccentBrush", highlightText);
        Set("SelectionBrush", selection);
        Set("HoverBrush", hover);
        Set("SeparatorBrush", grayText);
    }

    private static void Install()
    {
        if (_installed || Application.Current is null) return;

        Application.Current.Resources.MergedDictionaries.Insert(0, Palette);
        _installed = true;
    }

    private static void Set(string key, Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        Palette[key] = brush;
    }

    private static double RelativeLuminance(Color c)
    {
        static double Linearize(double v) =>
            v <= 0.03928 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);

        double r = Linearize(c.R / 255.0);
        double g = Linearize(c.G / 255.0);
        double b = Linearize(c.B / 255.0);
        return 0.2126 * r + 0.7152 * g + 0.0722 * b;
    }
}
