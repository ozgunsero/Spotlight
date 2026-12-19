using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Windows.Forms;
using Spotlight.Models;
using WpfColor = System.Windows.Media.Color;

namespace Spotlight.Services;

/// <summary>
/// Tepsi sag tik menusunun simgeleri.
/// Simgeler Windows'un sistem ikon yazi tipinden (Segoe Fluent Icons / MDL2 Assets)
/// bitmap'e cizilir; boylece ayri bir varlik dosyasi gerekmez ve her DPI'da nettir.
/// </summary>
public static class MenuIcons
{
    // Segoe Fluent Icons / Segoe MDL2 Assets kod noktalari
    public const string Search = "";
    public const string Settings = "";
    public const string Bolt = "";
    public const string Power = "";
    public const string Info = "";

    private static readonly Dictionary<string, Bitmap> Cache = new();

    public static int GetMenuIconSize() => Math.Clamp(SystemInformation.SmallIconSize.Width, 16, 32);

    public static Bitmap Get(string glyph, Color color, int size = 16)
    {
        string key = $"{glyph}|{color.ToArgb()}|{size}";
        if (Cache.TryGetValue(key, out Bitmap? cached)) return cached;

        var bmp = Render(glyph, color, size);
        Cache[key] = bmp;
        return bmp;
    }

    public static void Clear()
    {
        foreach (Bitmap bmp in Cache.Values) bmp.Dispose();
        Cache.Clear();
    }

    public static void PruneExcept(Color activeColor)
    {
        string activeTag = $"|{activeColor.ToArgb()}|";
        List<string> staleKeys = new();
        foreach (string key in Cache.Keys)
        {
            if (!key.Contains(activeTag, StringComparison.Ordinal))
                staleKeys.Add(key);
        }

        foreach (string key in staleKeys)
        {
            Cache[key].Dispose();
            Cache.Remove(key);
        }
    }

    private static Bitmap Render(string glyph, Color color, int size)
    {
        var bmp = new Bitmap(size, size);
        using var g = Graphics.FromImage(bmp);

        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        g.Clear(Color.Transparent);

        using Font font = CreateIconFont(size * 0.72f);
        using var brush = new SolidBrush(color);
        using var format = new StringFormat
        {
            Alignment = StringAlignment.Center,
            LineAlignment = StringAlignment.Center
        };

        g.DrawString(glyph, font, brush, new RectangleF(0, 0, size, size), format);
        return bmp;
    }

    private static Font CreateIconFont(float emSize)
    {
        foreach (string family in new[] { "Segoe Fluent Icons", "Segoe MDL2 Assets" })
        {
            try
            {
                var font = new Font(family, emSize, GraphicsUnit.Pixel);
                if (font.Name.Equals(family, StringComparison.OrdinalIgnoreCase))
                    return font;

                font.Dispose();
            }
            catch
            {
                // Sonraki aileyi dene.
            }
        }

        return new Font(FontFamily.GenericSansSerif, emSize, GraphicsUnit.Pixel);
    }
}

/// <summary>Tepsi menusunu aktif temanin renklerine boyar.</summary>
public sealed class TrayMenuColorTable : ProfessionalColorTable
{
    private readonly ThemePreset _theme;

    public TrayMenuColorTable(ThemePreset theme)
    {
        _theme = theme;
        UseSystemColors = false;
    }

    private Color Surface => Flatten(_theme.OpaqueSurface);
    private Color Accent => Flatten(_theme.Accent);

    public override Color ToolStripDropDownBackground => Surface;
    public override Color MenuBorder => Blend(Surface, _theme.IsDark ? Color.White : Color.Black, 0.18);
    public override Color MenuItemBorder => Accent;
    public override Color MenuItemSelected => Blend(Surface, Accent, 0.35);
    public override Color MenuItemSelectedGradientBegin => MenuItemSelected;
    public override Color MenuItemSelectedGradientEnd => MenuItemSelected;
    public override Color MenuItemPressedGradientBegin => Surface;
    public override Color MenuItemPressedGradientEnd => Surface;
    public override Color ImageMarginGradientBegin => Surface;
    public override Color ImageMarginGradientMiddle => Surface;
    public override Color ImageMarginGradientEnd => Surface;
    public override Color SeparatorDark => Blend(Surface, _theme.IsDark ? Color.White : Color.Black, 0.16);
    public override Color SeparatorLight => Surface;

    private static Color Flatten(WpfColor color) => Color.FromArgb(color.R, color.G, color.B);

    private static Color Blend(Color background, Color overlay, double amount) => Color.FromArgb(
        (int)(background.R + (overlay.R - background.R) * amount),
        (int)(background.G + (overlay.G - background.G) * amount),
        (int)(background.B + (overlay.B - background.B) * amount));
}
