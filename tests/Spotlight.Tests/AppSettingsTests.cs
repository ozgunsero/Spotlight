using System.Windows.Input;
using Spotlight.Interop;
using Spotlight.Models;
using Xunit;

namespace Spotlight.Tests;

public sealed class AppSettingsTests
{
    [Fact]
    public void ClampedProperties_EnforceLowerAndUpperBounds()
    {
        var settings = new AppSettings();

        settings.Transparency = -25;
        Assert.Equal(0, settings.Transparency);
        settings.Transparency = 150;
        Assert.Equal(90, settings.Transparency);
        settings.Transparency = 45;
        Assert.Equal(45, settings.Transparency);

        settings.WindowWidth = 200;
        Assert.Equal(420, settings.WindowWidth);
        settings.WindowWidth = 2500;
        Assert.Equal(1200, settings.WindowWidth);
        settings.WindowWidth = 860;
        Assert.Equal(860, settings.WindowWidth);

        settings.DebounceMs = -10;
        Assert.Equal(0, settings.DebounceMs);
        settings.DebounceMs = 1200;
        Assert.Equal(800, settings.DebounceMs);
        settings.DebounceMs = 250;
        Assert.Equal(250, settings.DebounceMs);
    }

    [Theory]
    [InlineData(HotKeyModifiers.Alt, Key.Space, "Alt + Space")]
    [InlineData(HotKeyModifiers.Control | HotKeyModifiers.Shift, Key.Return, "Ctrl + Shift + Enter")]
    [InlineData(HotKeyModifiers.Control | HotKeyModifiers.Alt | HotKeyModifiers.Shift | HotKeyModifiers.Win, Key.K, "Ctrl + Alt + Shift + Win + K")]
    [InlineData(HotKeyModifiers.Alt, Key.Oem3, "Alt + `")]
    [InlineData(HotKeyModifiers.None, Key.OemPeriod, ".")]
    [InlineData(HotKeyModifiers.None, Key.OemComma, ",")]
    public void HotKeyText_Format_ProducesExpectedReadableString(
        HotKeyModifiers modifiers,
        Key key,
        string expected)
    {
        Assert.Equal(expected, HotKeyText.Format(modifiers, key));
    }

    [Fact]
    public void HotKeyChange_UpdatesHotKeyDisplayAndRaisesPropertyChanged()
    {
        var settings = new AppSettings();
        var changed = new List<string?>();
        settings.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        settings.HotKeyModifiers = HotKeyModifiers.Control | HotKeyModifiers.Shift;
        settings.HotKeyKey = Key.K;

        Assert.Equal("Ctrl + Shift + K", settings.HotKeyDisplay);
        Assert.Contains(nameof(AppSettings.HotKeyModifiers), changed);
        Assert.Contains(nameof(AppSettings.HotKeyKey), changed);
        Assert.Contains(nameof(AppSettings.HotKeyDisplay), changed);
    }

    [Fact]
    public void Backdrop_Otomatik_NormalizesToAcrylic()
    {
        var settings = new AppSettings
        {
            Backdrop = BackdropStyle.Duz
        };
        Assert.Equal(BackdropStyle.Duz, settings.Backdrop);

        settings.Backdrop = BackdropStyle.Otomatik;
        Assert.Equal(BackdropStyle.Acrylic, settings.Backdrop);
    }

    [Fact]
    public void ResetToDefaults_RestoresAllFactoryDefaultsAndNotifies()
    {
        var defaults = new AppSettings();
        var settings = new AppSettings
        {
            Theme = AppTheme.Okyanus,
            Backdrop = BackdropStyle.Duz,
            Transparency = 70,
            WindowWidth = 1000,
            TopRatio = 0.40,
            ListMaxHeight = 600,
            CornerRadius = 8,
            SearchFontSize = 30,
            ResultFontSize = 18,
            IconSize = 40,
            ShowIcons = false,
            ShowPath = false,
            ShowMeta = false,
            ShowResultCount = false,
            CompactRows = true,
            Placeholder = "Özel Arama",
            DebounceMs = 300,
            DisplayLimit = 80,
            FetchLimit = 600,
            SmartRanking = false,
            SearchApps = false,
            EnableCalculator = false,
            AppResultLimit = 12,
            HotKeyModifiers = HotKeyModifiers.Control,
            HotKeyKey = Key.F1,
            StartWithWindows = true,
            HideOnDeactivate = false,
            ClearQueryOnHide = false,
            SelectFirstResult = false,
            OpenOnSingleClick = false,
            TrayLeftClick = TrayClickAction.AyarlariAc,
            AutoBuildIndex = false,
            IndexDrives = "C,D"
        };

        var raised = new HashSet<string?>();
        settings.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        settings.ResetToDefaults();

        Assert.Equal(defaults.Theme, settings.Theme);
        Assert.Equal(defaults.Backdrop, settings.Backdrop);
        Assert.Equal(defaults.Transparency, settings.Transparency);
        Assert.Equal(defaults.WindowWidth, settings.WindowWidth);
        Assert.Equal(defaults.TopRatio, settings.TopRatio);
        Assert.Equal(defaults.ListMaxHeight, settings.ListMaxHeight);
        Assert.Equal(defaults.CornerRadius, settings.CornerRadius);
        Assert.Equal(defaults.SearchFontSize, settings.SearchFontSize);
        Assert.Equal(defaults.ResultFontSize, settings.ResultFontSize);
        Assert.Equal(defaults.IconSize, settings.IconSize);
        Assert.Equal(defaults.ShowIcons, settings.ShowIcons);
        Assert.Equal(defaults.ShowPath, settings.ShowPath);
        Assert.Equal(defaults.ShowMeta, settings.ShowMeta);
        Assert.Equal(defaults.ShowResultCount, settings.ShowResultCount);
        Assert.Equal(defaults.CompactRows, settings.CompactRows);
        Assert.Equal(defaults.Placeholder, settings.Placeholder);
        Assert.Equal(defaults.DebounceMs, settings.DebounceMs);
        Assert.Equal(defaults.DisplayLimit, settings.DisplayLimit);
        Assert.Equal(defaults.FetchLimit, settings.FetchLimit);
        Assert.Equal(defaults.SmartRanking, settings.SmartRanking);
        Assert.Equal(defaults.SearchApps, settings.SearchApps);
        Assert.Equal(defaults.EnableCalculator, settings.EnableCalculator);
        Assert.Equal(defaults.AppResultLimit, settings.AppResultLimit);
        Assert.Equal(defaults.HotKeyModifiers, settings.HotKeyModifiers);
        Assert.Equal(defaults.HotKeyKey, settings.HotKeyKey);
        Assert.Equal(defaults.HotKeyDisplay, settings.HotKeyDisplay);
        Assert.Equal(defaults.StartWithWindows, settings.StartWithWindows);
        Assert.Equal(defaults.HideOnDeactivate, settings.HideOnDeactivate);
        Assert.Equal(defaults.ClearQueryOnHide, settings.ClearQueryOnHide);
        Assert.Equal(defaults.SelectFirstResult, settings.SelectFirstResult);
        Assert.Equal(defaults.OpenOnSingleClick, settings.OpenOnSingleClick);
        Assert.Equal(defaults.TrayLeftClick, settings.TrayLeftClick);
        Assert.Equal(defaults.AutoBuildIndex, settings.AutoBuildIndex);
        Assert.Equal(defaults.IndexDrives, settings.IndexDrives);

        Assert.Contains(nameof(AppSettings.Theme), raised);
        Assert.Contains(nameof(AppSettings.Transparency), raised);
        Assert.Contains(nameof(AppSettings.HotKeyDisplay), raised);
    }
}
