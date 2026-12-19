using System.Windows.Media;

namespace Spotlight.Models;

public enum AppTheme
{
    Sistem,
    Gece,
    Aydinlik,
    Orkide,
    Okyanus,
    Kehribar
}

/// <summary>Pencerenin arka plan efekti.</summary>
public enum BackdropStyle
{
    /// <summary>Eski ayar dosyalariyla uyumluluk icin duruyor; Acrylic ile aynidir.</summary>
    Otomatik,
    /// <summary>Pencerenin arkasi bulaniklastirilir.</summary>
    Acrylic,
    /// <summary>Bulaniklik yok; arkadaki pencereler net gorunur.</summary>
    Duz
}

/// <summary>
/// Bir temanin tum renk paleti. ThemeManager bunu calisma aninda
/// ResourceDictionary'ye cevirip Application.Resources icine takar; arayuz
/// DynamicResource kullandigi icin degisim aninda yansir.
/// </summary>
public sealed record ThemePreset(
    AppTheme Id,
    string Name,
    string Description,
    bool IsDark,
    Color Surface,
    Color Border,
    Color TextPrimary,
    Color TextSecondary,
    Color TextTertiary,
    Color Accent,
    Color Selection,
    Color Hover,
    Color Separator)
{
    public static IReadOnlyList<ThemePreset> All { get; } =
    [
        new(AppTheme.Sistem, "Sistem", "Windows temasını otomatik takip eder",
            IsDark: true,
            Surface:       C("D9", "20242C"),
            Border:        C("38", "94A3B8"),
            TextPrimary:   C("F2", "F8FAFC"),
            TextSecondary: C("B8", "CBD5E1"),
            TextTertiary:  C("9E", "94A3B8"),
            Accent:        C("FF", "60A5FA"),
            Selection:     C("4D", "60A5FA"),
            Hover:         C("1A", "CBD5E1"),
            Separator:     C("24", "94A3B8")),

        new(AppTheme.Gece, "Gece", "Klasik grafit — nötr ve dengeli",
            IsDark: true,
            Surface:       C("D9", "1C1C1E"),
            Border:        C("33", "FFFFFF"),
            TextPrimary:   C("F2", "FFFFFF"),
            TextSecondary: C("B8", "FFFFFF"),
            TextTertiary:  C("9E", "FFFFFF"),
            Accent:        C("FF", "0A84FF"),
            Selection:     C("4D", "0A84FF"),
            Hover:         C("1A", "FFFFFF"),
            Separator:     C("1F", "FFFFFF")),

        new(AppTheme.Aydinlik, "Aydınlık", "Kâğıt beyazı — gündüz kullanımı",
            IsDark: false,
            Surface:       C("F2", "FBFBFD"),
            Border:        C("26", "000000"),
            TextPrimary:   C("E6", "000000"),
            TextSecondary: C("B3", "000000"),
            TextTertiary:  C("99", "000000"),
            Accent:        C("FF", "0A66FF"),
            Selection:     C("33", "0A66FF"),
            Hover:         C("0F", "000000"),
            Separator:     C("14", "000000")),

        new(AppTheme.Orkide, "Orkide", "Gece yarısı moru — yüksek kontrast",
            IsDark: true,
            Surface:       C("DB", "161122"),
            Border:        C("38", "A78BFA"),
            TextPrimary:   C("F5", "F5F3FF"),
            TextSecondary: C("99", "D6CCFF"),
            TextTertiary:  C("A6", "C4B5FD"),
            Accent:        C("FF", "A78BFA"),
            Selection:     C("4D", "A78BFA"),
            Hover:         C("1F", "A78BFA"),
            Separator:     C("26", "A78BFA")),

        new(AppTheme.Okyanus, "Okyanus", "Soğuk mavi-gri — sakin ve okunaklı",
            IsDark: true,
            Surface:       C("D9", "0F1B24"),
            Border:        C("33", "7DD3FC"),
            TextPrimary:   C("F2", "ECFEFF"),
            TextSecondary: C("99", "BAE6FD"),
            TextTertiary:  C("A6", "93C5FD"),
            Accent:        C("FF", "22D3EE"),
            Selection:     C("4D", "22D3EE"),
            Hover:         C("1A", "7DD3FC"),
            Separator:     C("22", "38BDF8")),

        new(AppTheme.Kehribar, "Kehribar", "Sıcak gün batımı — düşük mavi ışık",
            IsDark: true,
            Surface:       C("DB", "1A1410"),
            Border:        C("33", "FBBF24"),
            TextPrimary:   C("F5", "FFF7ED"),
            TextSecondary: C("99", "FED7AA"),
            TextTertiary:  C("A6", "FDBA74"),
            Accent:        C("FF", "F59E0B"),
            Selection:     C("4D", "F59E0B"),
            Hover:         C("1F", "FBBF24"),
            Separator:     C("26", "FBBF24"))
    ];

    public static ThemePreset Get(AppTheme id) =>
        All.FirstOrDefault(t => t.Id == id) ?? All[0];

    /// <summary>Duz (efektsiz) modda kullanilan, tamamen opak zemin.</summary>
    public Color OpaqueSurface => Color.FromRgb(Surface.R, Surface.G, Surface.B);

    // --- Onizleme kartlari icin hazir fircalar (XAML'den dogrudan baglanir) ---
    private Brush? _surfaceBrush, _accentBrush, _textBrush, _subTextBrush, _borderBrush;

    public Brush PreviewSurface => _surfaceBrush ??= Frozen(OpaqueSurface);
    public Brush PreviewAccent => _accentBrush ??= Frozen(Accent);
    public Brush PreviewText => _textBrush ??= Frozen(Flatten(TextPrimary, OpaqueSurface));
    public Brush PreviewSubText => _subTextBrush ??= Frozen(Flatten(TextSecondary, OpaqueSurface));
    public Brush PreviewBorder => _borderBrush ??= Frozen(Flatten(Border, OpaqueSurface));

    private static Brush Frozen(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    /// <summary>Yari saydam rengi, zemin uzerine yedirip opak hale getirir.</summary>
    private static Color Flatten(Color overlay, Color background)
    {
        double a = overlay.A / 255.0;
        return Color.FromRgb(
            (byte)(background.R + (overlay.R - background.R) * a),
            (byte)(background.G + (overlay.G - background.G) * a),
            (byte)(background.B + (overlay.B - background.B) * a));
    }

    private static Color C(string alpha, string rgb) => Color.FromArgb(
        Convert.ToByte(alpha, 16),
        Convert.ToByte(rgb[..2], 16),
        Convert.ToByte(rgb.Substring(2, 2), 16),
        Convert.ToByte(rgb.Substring(4, 2), 16));
}
