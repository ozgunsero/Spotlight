using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Spotlight.Interop;
using Spotlight.Models;
using Spotlight.Services;
using Spotlight.Services.Apps;
using Spotlight.Services.Indexing;

namespace Spotlight;

public partial class SettingsWindow : Window
{
    private static SettingsWindow? _instance;

    private readonly MainWindow _launcher;
    private readonly AppSettings _settings = AppSettings.Current;
    private readonly DispatcherTimer _saveTimer;
    private readonly List<CheckBox> _driveBoxes = new();
    private readonly Dictionary<Border, string> _cardSearchCache = new();

    private bool _capturingHotKey;
    private bool _suppressStartupSync;
    private bool _suppressDriveSync;
    private bool _suppressLanguageSync;
    private bool _suppressSearchFilter;
    private bool _isClosing;
    private UpdateCheckResult? _pendingUpdate;

    private SettingsWindow(MainWindow launcher)
    {
        _launcher = launcher;

        InitializeComponent();
        DataContext = _settings;

        _saveTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(400)
        };
        _saveTimer.Tick += (_, _) =>
        {
            _saveTimer.Stop();
            _settings.Save();
        };

        // Gorev Zamanlayici'daki gercek durumu ayara yansit (disaridan degismis olabilir).
        _ = LoadStartupStateAsync();

        _settings.PropertyChanged += OnSettingChanged;
        ThemeManager.ThemeChanged += OnThemeChanged;
        LocalIndexService.Instance.StateChanged += OnIndexStateChanged;
        AppCatalog.Instance.Changed += OnAppCatalogChanged;
        Deactivated += OnWindowDeactivated;
        StateChanged += OnWindowStateChanged;

        SettingsPathText.Text = AppSettings.FilePath;
        CurrentVersionText.Text = $"v{UpdateService.GetCurrentVersion()}";
        LicenseFullTextBox.Text = MitLicenseText;
        SnippetsEditorBox.Text = SnippetService.Instance.FormatToEditorText();
        SyncLanguageComboBox();
        BuildDriveCheckboxes();
        RefreshStatusTexts();
    }

    /// <summary>Ayarlar penceresini acar; zaten aciksa one getirir (tek ornek).</summary>
    public static void ShowSingleton(MainWindow launcher)
    {
        if (_instance is { IsLoaded: true })
        {
            if (_instance.WindowState == WindowState.Minimized)
                _instance.WindowState = WindowState.Normal;

            _instance.Activate();
            return;
        }

        _instance = new SettingsWindow(launcher);
        _instance.Show();
    }

    // =====================================================================
    //  Pencere
    // =====================================================================

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        ApplyWindowChrome();
    }

    private void ApplyWindowChrome()
    {
        WindowEffects.SetDarkMode(this, ThemeManager.Current.IsDark);
        WindowEffects.SetRoundedCorners(this);
    }

    private void OnThemeChanged(object? sender, EventArgs e) => ApplyWindowChrome();

    private void OnWindowDeactivated(object? sender, EventArgs e)
    {
        if (_capturingHotKey)
            EndCapture("Değişiklik yapılmadı.");
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        _isClosing = true;
        _settings.PropertyChanged -= OnSettingChanged;
        ThemeManager.ThemeChanged -= OnThemeChanged;
        LocalIndexService.Instance.StateChanged -= OnIndexStateChanged;
        AppCatalog.Instance.Changed -= OnAppCatalogChanged;
        Deactivated -= OnWindowDeactivated;
        StateChanged -= OnWindowStateChanged;

        _saveTimer.Stop();
        SaveSnippetsFromEditor(showStatus: false);
        _settings.Save();

        _instance = null;
        base.OnClosing(e);
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (_capturingHotKey)
        {
            CaptureHotKey(e);
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Escape)
        {
            Close();
            e.Handled = true;
            return;
        }

        base.OnPreviewKeyDown(e);
    }

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            ToggleMaximize();
            return;
        }

        try
        {
            if (e.ButtonState == MouseButtonState.Pressed) DragMove();
        }
        catch (InvalidOperationException)
        {
        }
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void Maximize_Click(object sender, RoutedEventArgs e) => ToggleMaximize();

    private void ToggleMaximize() =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        if (WindowState == WindowState.Maximized)
        {
            RootGrid.Margin = new Thickness(6);
            MaximizeButton.Content = "\uE923";
            MaximizeButton.ToolTip = "Önceki boyut";
            AutomationProperties.SetName(MaximizeButton, "Önceki boyut");
        }
        else
        {
            RootGrid.Margin = new Thickness(0);
            MaximizeButton.Content = "\uE922";
            MaximizeButton.ToolTip = "Ekranı kapla";
            AutomationProperties.SetName(MaximizeButton, "Ekranı kapla");
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    // =====================================================================
    //  Gezinme
    // =====================================================================

    private void NavList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (PageAppearance is null) return; // XAML henuz yuklenmedi
        if (_capturingHotKey) EndCapture("Değişiklik yapılmadı.");

        if (SettingsSearchBox is not null && !string.IsNullOrEmpty(SettingsSearchBox.Text))
        {
            _suppressSearchFilter = true;
            SettingsSearchBox.Text = string.Empty;
            _suppressSearchFilter = false;
            RestoreAllCardsAndHeaders();
            if (NoSettingsMatchText is not null)
                NoSettingsMatchText.Visibility = Visibility.Collapsed;
        }

        ApplySelectedPageVisibility(animate: true);
        RefreshStatusTexts();
    }

    private StackPanel[] AllPages =>
        [PageAppearance, PageSearch, PageHotkey, PageAdmin, PageGeneral, PageAbout];

    private void ApplySelectedPageVisibility(bool animate)
    {
        int selected = NavList.SelectedIndex;
        StackPanel[] pages = AllPages;

        for (int i = 0; i < pages.Length; i++)
        {
            StackPanel panel = pages[i];
            bool isSelected = i == selected;
            panel.Visibility = isSelected ? Visibility.Visible : Visibility.Collapsed;

            if (!isSelected)
            {
                ResetPageTransform(panel);
                continue;
            }

            if (animate && SystemParameters.ClientAreaAnimation && string.IsNullOrWhiteSpace(SettingsSearchBox?.Text))
                AnimatePageEntrance(panel);
            else
                ResetPageTransform(panel);
        }
    }

    private static void ResetPageTransform(StackPanel panel)
    {
        panel.BeginAnimation(OpacityProperty, null);
        panel.Opacity = 1.0;

        if (panel.RenderTransform is TranslateTransform tt)
        {
            tt.BeginAnimation(TranslateTransform.YProperty, null);
            tt.Y = 0;
        }
    }

    private static void AnimatePageEntrance(StackPanel panel)
    {
        if (panel.RenderTransform is not TranslateTransform tt)
        {
            tt = new TranslateTransform();
            panel.RenderTransform = tt;
        }

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var duration = TimeSpan.FromMilliseconds(160);

        var fade = new DoubleAnimation(0.6, 1.0, duration) { EasingFunction = ease };
        var slide = new DoubleAnimation(8.0, 0.0, duration) { EasingFunction = ease };

        panel.BeginAnimation(OpacityProperty, fade);
        tt.BeginAnimation(TranslateTransform.YProperty, slide);
    }

    private void SettingsSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressSearchFilter || PageAppearance is null) return;

        string query = SettingsSearchBox.Text.Trim();
        if (string.IsNullOrEmpty(query))
        {
            RestoreAllCardsAndHeaders();
            NoSettingsMatchText.Visibility = Visibility.Collapsed;
            ApplySelectedPageVisibility(animate: false);
            return;
        }

        string[] terms = query.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        CompareInfo trCompare = CultureInfo.GetCultureInfo("tr-TR").CompareInfo;
        Style cardStyle = (Style)FindResource("CardStyle");

        int totalMatches = 0;

        foreach (StackPanel page in AllPages)
        {
            page.Visibility = Visibility.Visible;
            ResetPageTransform(page);

            int pageMatches = 0;
            foreach (UIElement child in page.Children)
            {
                if (child is Border card && ReferenceEquals(card.Style, cardStyle))
                {
                    string text = GetCardSearchText(card);
                    bool matched = true;
                    foreach (string term in terms)
                    {
                        if (trCompare.IndexOf(text, term, CompareOptions.IgnoreCase) < 0)
                        {
                            matched = false;
                            break;
                        }
                    }

                    card.Visibility = matched ? Visibility.Visible : Visibility.Collapsed;
                    if (matched)
                    {
                        pageMatches++;
                        totalMatches++;
                    }
                }
            }

            foreach (UIElement child in page.Children)
            {
                if (child is TextBlock header)
                    header.Visibility = pageMatches > 0 ? Visibility.Visible : Visibility.Collapsed;
            }
        }

        NoSettingsMatchText.Visibility = totalMatches == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RestoreAllCardsAndHeaders()
    {
        Style cardStyle = (Style)FindResource("CardStyle");

        foreach (StackPanel page in AllPages)
        {
            foreach (UIElement child in page.Children)
            {
                if (child is TextBlock header)
                    header.Visibility = Visibility.Visible;
                else if (child is Border card && ReferenceEquals(card.Style, cardStyle))
                    card.Visibility = Visibility.Visible;
            }
        }
    }

    private string GetCardSearchText(Border card)
    {
        if (_cardSearchCache.TryGetValue(card, out string? cached))
            return cached;

        var sb = new StringBuilder();
        if (card.Tag is string tag)
            sb.Append(tag).Append(' ');

        CollectLogicalText(card, sb);

        string collected = sb.ToString();
        _cardSearchCache[card] = collected;
        return collected;
    }

    private static void CollectLogicalText(DependencyObject root, StringBuilder sb)
    {
        foreach (object child in LogicalTreeHelper.GetChildren(root))
        {
            switch (child)
            {
                case TextBlock tb when !string.IsNullOrWhiteSpace(tb.Text):
                    sb.Append(tb.Text).Append(' ');
                    break;
                case ContentControl cc when cc.Content is string s && !string.IsNullOrWhiteSpace(s):
                    sb.Append(s).Append(' ');
                    break;
            }

            if (child is DependencyObject dep)
                CollectLogicalText(dep, sb);
        }
    }

    // =====================================================================
    //  Ayar degisiklikleri
    // =====================================================================

    private void OnSettingChanged(object? sender, PropertyChangedEventArgs e)
    {
        _saveTimer.Stop();
        _saveTimer.Start();

        if (e.PropertyName == nameof(AppSettings.StartWithWindows) && !_suppressStartupSync)
            ApplyStartupSetting();
        else if (e.PropertyName == nameof(AppSettings.Language) && !_suppressLanguageSync)
        {
            SyncLanguageComboBox();
            LocalizationManager.Apply(_settings.Language);
        }
    }

    private async Task LoadStartupStateAsync()
    {
        bool enabled = await StartupService.IsEnabledAsync();
        if (_isClosing) return;

        _suppressStartupSync = true;
        try
        {
            _settings.StartWithWindows = enabled;
        }
        finally
        {
            _suppressStartupSync = false;
        }
    }

    private void ApplyStartupSetting()
    {
        bool wanted = _settings.StartWithWindows;

        if (StartupService.Set(wanted, out string message))
        {
            StartupHintText.Text = message;
            return;
        }

        // Gorev olusturulamadi: ayari geri al ve nedenini bildir.
        _suppressStartupSync = true;
        _settings.StartWithWindows = !wanted;
        _suppressStartupSync = false;

        StartupHintText.Text = message;
    }

    // =====================================================================
    //  Kisayol yakalama
    // =====================================================================

    private void HotKeyButton_Click(object sender, RoutedEventArgs e)
    {
        _capturingHotKey = true;
        HotKeyButton.Content = "Tuş kombinasyonunu bekliyorum…";
        HotKeyStatusText.Text = "Vazgeçmek için Esc'e basın.";
        HotKeyButton.Focus();
    }

    private void CaptureHotKey(KeyEventArgs e)
    {
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;

        // Sadece degistirici tusa basildiysa beklemeye devam et.
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt
            or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin)
            return;

        if (key == Key.Escape)
        {
            EndCapture("Değişiklik yapılmadı.");
            return;
        }

        var modifiers = HotKeyModifiers.None;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) modifiers |= HotKeyModifiers.Control;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Alt)) modifiers |= HotKeyModifiers.Alt;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) modifiers |= HotKeyModifiers.Shift;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Windows)) modifiers |= HotKeyModifiers.Win;

        if (modifiers == HotKeyModifiers.None)
        {
            HotKeyStatusText.Text = "En az bir değiştirici tuş gerekir (Ctrl / Alt / Shift / Win).";
            return;
        }

        if (_launcher.TryApplyHotKey(modifiers, key))
        {
            _settings.HotKeyModifiers = modifiers;
            _settings.HotKeyKey = key;
            EndCapture("Kısayol güncellendi: " + HotKeyText.Format(modifiers, key));
        }
        else
        {
            EndCapture("Bu kombinasyon başka bir uygulama tarafından kullanılıyor. Eski kısayol korundu.");
        }
    }

    private void EndCapture(string message)
    {
        _capturingHotKey = false;
        HotKeyButton.SetBinding(ContentControl.ContentProperty,
            new System.Windows.Data.Binding(nameof(AppSettings.HotKeyDisplay)));
        HotKeyStatusText.Text = message;
    }

    private void ResetHotKey_Click(object sender, RoutedEventArgs e)
    {
        if (_launcher.TryApplyHotKey(HotKeyModifiers.Alt, Key.Space))
        {
            _settings.HotKeyModifiers = HotKeyModifiers.Alt;
            _settings.HotKeyKey = Key.Space;
            HotKeyStatusText.Text = "Varsayılan kısayola dönüldü.";
        }
        else
        {
            HotKeyStatusText.Text = "Alt + Space şu anda başka bir uygulama tarafından kullanılıyor.";
        }
    }

    // =====================================================================
    //  Yonetici & indeks
    // =====================================================================

    private void BuildDriveCheckboxes()
    {
        DrivePanel.Children.Clear();
        _driveBoxes.Clear();

        HashSet<char> selected = ParseDriveSetting();

        foreach (char drive in LocalIndexService.DetectIndexableDrives())
        {
            var box = new CheckBox
            {
                Content = DriveDetection.GetFormat(drive) is { } format ? $"{drive}: ({format})" : drive + ":",
                Tag = drive,
                Margin = new Thickness(0, 0, 16, 0),
                VerticalAlignment = VerticalAlignment.Center,
                IsChecked = selected.Count == 0 || selected.Contains(drive),
                Foreground = (System.Windows.Media.Brush)FindResource("TextPrimaryBrush")
            };

            box.Checked += DriveBox_Changed;
            box.Unchecked += DriveBox_Changed;

            _driveBoxes.Add(box);
            DrivePanel.Children.Add(box);
        }

        if (_driveBoxes.Count == 0)
        {
            DrivePanel.Children.Add(new TextBlock
            {
                Text = "İndekslenebilir sürücü bulunamadı.",
                Style = (Style)FindResource("SubLabelStyle")
            });
        }
    }

    private HashSet<char> ParseDriveSetting() =>
        _settings.IndexDrives
            .Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(part => part.Trim())
            .Where(part => part.Length > 0)
            .Select(part => char.ToUpperInvariant(part[0]))
            .ToHashSet();

    private void DriveBox_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressDriveSync) return;

        _settings.IndexDrives = string.Join(",", _driveBoxes
            .Where(box => box.IsChecked == true)
            .Select(box => (char)box.Tag!));
    }

    private IReadOnlyList<char> SelectedDrives()
    {
        var chosen = _driveBoxes
            .Where(box => box.IsChecked == true)
            .Select(box => (char)box.Tag!)
            .ToList();

        return chosen.Count > 0 ? chosen : LocalIndexService.DetectIndexableDrives();
    }

    private void Elevate_Click(object sender, RoutedEventArgs e)
    {
        if (!ElevationService.RestartElevated())
        {
            ElevationStatusText.Text = "Yükseltme reddedildi veya başlatılamadı.";
            return;
        }

        _settings.Save();
        _launcher.ShutdownForReal();
    }

    private async void BuildIndex_Click(object sender, RoutedEventArgs e)
    {
        if (LocalIndexService.Instance.State == IndexState.Kuruluyor) return;

        BuildIndexButton.IsEnabled = false;
        try
        {
            if (!ElevationService.IsElevated)
                await LocalIndexService.Instance.BuildFallbackAsync();
            else
                await LocalIndexService.Instance.BuildAsync(SelectedDrives());
        }
        finally
        {
            RefreshStatusTexts();
        }
    }

    private void RefreshIndexStatus_Click(object sender, RoutedEventArgs e) => RefreshStatusTexts();

    private void ClearDiskCache_Click(object sender, RoutedEventArgs e)
    {
        LocalIndexService.Instance.ClearDiskCache();
        if (CacheActionStatusText is not null)
        {
            CacheActionStatusText.Text = "Disk önbelleği temizlendi.";
            CacheActionStatusText.Visibility = Visibility.Visible;
        }
        RefreshStatusTexts();
    }

    private void ClearUsageHistory_Click(object sender, RoutedEventArgs e)
    {
        UsageTracker.Instance.Clear();
        if (CacheActionStatusText is not null)
        {
            CacheActionStatusText.Text = "Kullanım geçmişi sıfırlandı (sabitlenenler korundu).";
            CacheActionStatusText.Visibility = Visibility.Visible;
        }
    }

    private void RefreshApps_Click(object sender, RoutedEventArgs e)
    {
        AppCatalog.Instance.BeginLoad();
        AppCatalogStatusText.Text = "Uygulama listesi taranıyor…";
    }

    private void OnAppCatalogChanged(object? sender, EventArgs e) =>
        Dispatcher.BeginInvoke(new Action(RefreshAppCatalogText), DispatcherPriority.Background);

    private void RefreshAppCatalogText()
    {
        if (AppCatalogStatusText is null) return;
        AppCatalogStatusText.Text = AppCatalog.Instance.StatusText;
    }

    private void OnIndexStateChanged(object? sender, EventArgs e) =>
        Dispatcher.BeginInvoke(new Action(RefreshIndexTexts), DispatcherPriority.Background);

    private void RefreshIndexTexts()
    {
        if (IndexStatusText is null) return;

        LocalIndexService index = LocalIndexService.Instance;

        string prefix = index.State switch
        {
            IndexState.Hazir => "Hazır — ",
            IndexState.Kuruluyor => "Kuruluyor — ",
            IndexState.YetkiYok => "Yetki yok — ",
            IndexState.Hata => "Hata — ",
            _ => ""
        };

        IndexStatusText.Text = prefix + index.StatusText;

        if (BuildIndexButton is not null)
        {
            BuildIndexButton.Content = index.IsReady ? "İndeksi yeniden kur" : "İndeksi kur";
            BuildIndexButton.IsEnabled = index.State != IndexState.Kuruluyor;
        }

        if (ServiceStatusText is not null)
        {
            ServiceStatusText.Text = index.IsUsingIndexService
                ? "Windows İndeks Servisi: Aktif (arka plan servisi kullanılıyor)."
                : "Windows İndeks Servisi: Kullanılmıyor (doğrudan yerel indeks).";
        }

        var stats = index.GetVolumeStats();
        bool hasJournalWarning = stats.Any(s => s.JournalWarning);

        if (DriveStatsText is not null)
        {
            if (stats.Count == 0)
            {
                DriveStatsText.Text = index.IsFallbackMode
                    ? "Yedek kullanıcı klasörü indeksi etkin."
                    : "Henüz sürücü istatistiği yok.";
            }
            else
            {
                DriveStatsText.Text = string.Join(Environment.NewLine, stats.Select(s =>
                    $"{s.Drive}:  {s.FileCount:N0} dosya  (~{FormatBytes(s.ApproximateBytes)}){(s.JournalWarning ? "  • Journal uyarısı" : "")}"));
            }
        }

        UpdateSidebarStatusBadge(index, hasJournalWarning);
    }

    private void UpdateSidebarStatusBadge(LocalIndexService index, bool hasJournalWarning)
    {
        if (SidebarStatusDot is null || SidebarStatusText is null || SidebarStatusBadge is null) return;

        (Color dotColor, string label) = index.State switch
        {
            IndexState.Kuruluyor => (Color.FromRgb(0x3B, 0x82, 0xF6), "İndeks kuruluyor…"),
            IndexState.Hata => (Color.FromRgb(0xEF, 0x44, 0x44), "İndeks hatası"),
            IndexState.YetkiYok => (Color.FromRgb(0xF5, 0x9E, 0x0B), index.IsFallbackMode ? "Yedek mod" : "Yetki yok"),
            IndexState.Hazir when index.IsFallbackMode => (Color.FromRgb(0xF5, 0x9E, 0x0B), "Yedek mod"),
            IndexState.Hazir when hasJournalWarning => (Color.FromRgb(0xF5, 0x9E, 0x0B), "Hazır (uyarı)"),
            IndexState.Hazir => (Color.FromRgb(0x22, 0xC5, 0x5E), "İndeks hazır"),
            _ => (Color.FromRgb(0xF5, 0x9E, 0x0B), index.IsFallbackMode ? "Yedek mod" : "Beklemede")
        };

        var brush = new SolidColorBrush(dotColor);
        brush.Freeze();
        SidebarStatusDot.Fill = brush;
        SidebarStatusText.Text = label;
        SidebarStatusBadge.ToolTip = index.StatusText;
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        double kb = bytes / 1024.0;
        if (kb < 1024) return $"{kb:0.#} KB";
        double mb = kb / 1024.0;
        if (mb < 1024) return $"{mb:0.#} MB";
        return $"{mb / 1024.0:0.##} GB";
    }

    // =====================================================================
    //  Durum / eylemler
    // =====================================================================

    private void RefreshStatusTexts()
    {
        bool indexReady = LocalIndexService.Instance.IsReady;

        if (SearchStatusText is not null)
        {
            SearchStatusText.Text = indexReady
                ? "Dosya indeksi hazır — arama çalışıyor."
                : "Dosya indeksi hazır değil. Yönetici & İndeks bölümünden kurabilirsiniz.";
        }

        if (EngineStatusText is not null)
        {
            EngineStatusText.Text = LocalIndexService.Instance.StatusText;
        }

        if (ElevationStatusText is not null)
        {
            bool elevated = ElevationService.IsElevated;

            ElevationStatusText.Text = elevated
                ? "Yönetici olarak çalışıyor — ham disk okuma ve indeks kurma açık."
                : "Yönetici olarak çalışmıyor — NTFS sürücülerde yalnızca kullanıcı klasörleri taranır (exFAT/FAT32 sürücüler yine tam indekslenir). Tam NTFS indeksi için yönetici olarak yeniden başlatın.";

            if (ElevateButton is not null)
                ElevateButton.Visibility = elevated ? Visibility.Collapsed : Visibility.Visible;
        }

        RefreshIndexTexts();
        RefreshAppCatalogText();
    }

    private void RefreshStatus_Click(object sender, RoutedEventArgs e) => RefreshStatusTexts();

    private void OpenSettingsFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string folder = Path.GetDirectoryName(AppSettings.FilePath)!;
            Directory.CreateDirectory(folder);

            if (File.Exists(AppSettings.FilePath))
                UnelevatedLauncher.RevealInExplorer(AppSettings.FilePath);
            else
                UnelevatedLauncher.OpenFolder(folder);
        }
        catch (Exception ex)
        {
            SettingsPathText.Text = "Klasör açılamadı: " + ex.Message;
        }
    }

    private void ResetAll_Click(object sender, RoutedEventArgs e)
    {
        var answer = MessageBox.Show(this,
            "Tüm ayarlar varsayılan değerlere dönecek. Devam edilsin mi?",
            "Spotlight", MessageBoxButton.YesNo, MessageBoxImage.Question);

        if (answer != MessageBoxResult.Yes) return;

        _settings.ResetToDefaults();
        _launcher.TryApplyHotKey(_settings.HotKeyModifiers, _settings.HotKeyKey);
        _settings.Save();

        LocalizationManager.Apply(_settings.Language);
        SyncLanguageComboBox();

        _suppressDriveSync = true;
        BuildDriveCheckboxes();
        _suppressDriveSync = false;

        RefreshStatusTexts();
    }

    // =====================================================================
    //  v1.1 Ozellikleri, Dil, Yedekleme & Guncellemeler
    // =====================================================================

    private void SyncLanguageComboBox()
    {
        if (LanguageComboBox is null) return;

        _suppressLanguageSync = true;
        try
        {
            LanguageComboBox.SelectedIndex = _settings.Language == AppLanguage.En ? 1 : 0;
        }
        finally
        {
            _suppressLanguageSync = false;
        }
    }

    private void LanguageComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressLanguageSync || LanguageComboBox?.SelectedItem is not ComboBoxItem item)
            return;

        AppLanguage lang = string.Equals(item.Tag as string, "En", StringComparison.OrdinalIgnoreCase)
            ? AppLanguage.En
            : AppLanguage.Tr;

        _suppressLanguageSync = true;
        try
        {
            _settings.Language = lang;
            LocalizationManager.Apply(lang);
        }
        finally
        {
            _suppressLanguageSync = false;
        }
    }

    private void ClearClipboardHistory_Click(object sender, RoutedEventArgs e)
    {
        ClipboardHistoryService.Instance.Clear();
        if (ClipboardActionStatusText is not null)
        {
            ClipboardActionStatusText.Text = "Pano geçmişi temizlendi (sabitlenenler korundu).";
            ClipboardActionStatusText.Visibility = Visibility.Visible;
        }
    }

    private void SnippetsEditorBox_LostFocus(object sender, RoutedEventArgs e) =>
        SaveSnippetsFromEditor(showStatus: false);

    private void ApplySnippets_Click(object sender, RoutedEventArgs e) =>
        SaveSnippetsFromEditor(showStatus: true);

    private void SaveSnippetsFromEditor(bool showStatus)
    {
        if (SnippetsEditorBox is null) return;

        SnippetService.Instance.ReplaceFromEditorText(SnippetsEditorBox.Text);
        if (showStatus && SnippetsStatusText is not null)
        {
            SnippetsStatusText.Text = "Metin parçacıkları kaydedildi.";
            SnippetsStatusText.Visibility = Visibility.Visible;
        }
    }

    private void ExportSettings_Click(object sender, RoutedEventArgs e)
    {
        SaveSnippetsFromEditor(showStatus: false);

        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Ayarları Dışa Aktar",
            Filter = "JSON Dosyası (*.json)|*.json|Tüm Dosyalar (*.*)|*.*",
            DefaultExt = ".json",
            FileName = $"spotlight-ayarlar-{DateTime.Now:yyyyMMdd}.json"
        };

        if (dialog.ShowDialog(this) != true)
            return;

        try
        {
            string json = _settings.ExportBundleJson(
                SnippetService.Instance.ExportEntries(),
                Array.Empty<string>());

            File.WriteAllText(dialog.FileName, json, Encoding.UTF8);

            if (BackupStatusText is not null)
            {
                BackupStatusText.Text = "Ayarlar dışa aktarıldı: " + Path.GetFileName(dialog.FileName);
                BackupStatusText.Visibility = Visibility.Visible;
            }
        }
        catch (Exception ex)
        {
            if (BackupStatusText is not null)
            {
                BackupStatusText.Text = "Dışa aktarma başarısız: " + ex.Message;
                BackupStatusText.Visibility = Visibility.Visible;
            }
        }
    }

    private void ImportSettings_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Ayarları İçe Aktar",
            Filter = "JSON Dosyası (*.json)|*.json|Tüm Dosyalar (*.*)|*.*"
        };

        if (dialog.ShowDialog(this) != true)
            return;

        try
        {
            string json = File.ReadAllText(dialog.FileName, Encoding.UTF8);
            SettingsBackupBundle? bundle = AppSettings.ImportBundleJson(json);
            if (bundle is null)
            {
                if (BackupStatusText is not null)
                {
                    BackupStatusText.Text = "Geçersiz veya bozuk ayar dosyası.";
                    BackupStatusText.Visibility = Visibility.Visible;
                }
                return;
            }

            _settings.ApplyFrom(bundle.Settings);
            SnippetService.Instance.ImportEntries(bundle.Snippets);
            if (SnippetsEditorBox is not null)
                SnippetsEditorBox.Text = SnippetService.Instance.FormatToEditorText();

            LocalizationManager.Apply(_settings.Language);
            SyncLanguageComboBox();
            _launcher.TryApplyHotKey(_settings.HotKeyModifiers, _settings.HotKeyKey);
            _settings.Save();

            _suppressDriveSync = true;
            BuildDriveCheckboxes();
            _suppressDriveSync = false;

            RefreshStatusTexts();

            if (BackupStatusText is not null)
            {
                BackupStatusText.Text = "Ayarlar içe aktarıldı: " + Path.GetFileName(dialog.FileName);
                BackupStatusText.Visibility = Visibility.Visible;
            }
        }
        catch (Exception ex)
        {
            if (BackupStatusText is not null)
            {
                BackupStatusText.Text = "İçe aktarma başarısız: " + ex.Message;
                BackupStatusText.Visibility = Visibility.Visible;
            }
        }
    }

    private const string MitLicenseText = """
        MIT License

        Copyright (c) 2026 Spotlight

        Permission is hereby granted, free of charge, to any person obtaining a copy
        of this software and associated documentation files (the "Software"), to deal
        in the Software without restriction, including without limitation the rights
        to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
        copies of the Software, and to permit persons to whom the Software is
        furnished to do so, subject to the following conditions:

        The above copyright notice and this permission notice shall be included in all
        copies or substantial portions of the Software.

        THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
        IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
        FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
        AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
        LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
        OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
        SOFTWARE.
        """;

    private void ToggleLicenseText_Click(object sender, RoutedEventArgs e)
    {
        bool show = LicenseTextContainer.Visibility != Visibility.Visible;
        LicenseTextContainer.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        ToggleLicenseTextButton.Content = show
            ? "Tam Lisans Metnini Gizle"
            : "Tam Lisans Metnini Göster";
    }

    private void OpenGitHubLicense_Click(object sender, RoutedEventArgs e) =>
        OpenGitHubPath("/blob/main/LICENSE");

    private void JumpToUpdateCheck_Click(object sender, RoutedEventArgs e)
    {
        NavList.SelectedIndex = 5;
        CheckUpdates_Click(sender, e);
    }

    private void OpenGitHubRepo_Click(object sender, RoutedEventArgs e) =>
        OpenGitHubPath(string.Empty);

    private void OpenGitHubReleases_Click(object sender, RoutedEventArgs e) =>
        OpenGitHubPath("/releases");

    private void OpenGitHubIssues_Click(object sender, RoutedEventArgs e) =>
        OpenGitHubPath("/issues");

    private void OpenGitHubPath(string suffix)
    {
        string repo = string.IsNullOrWhiteSpace(_settings.GitHubRepo)
            ? "ozgunsero/Spotlight"
            : _settings.GitHubRepo.Trim().Trim('/');
        string url = $"https://github.com/{repo}{suffix}";

        try
        {
            UnelevatedLauncher.OpenFileOrApp(url);
        }
        catch (Exception ex)
        {
            if (UpdateStatusText is not null)
                UpdateStatusText.Text = "Bağlantı açılamadı: " + ex.Message;
        }
    }

    private async void CheckUpdates_Click(object sender, RoutedEventArgs e)
    {
        CheckUpdatesButton.IsEnabled = false;
        DownloadUpdateButton.IsEnabled = false;
        DownloadUpdateButton.Visibility = Visibility.Collapsed;
        ReleaseNotesContainer.Visibility = Visibility.Collapsed;
        UpdateProgressBar.Visibility = Visibility.Collapsed;
        UpdateStatusText.Text = LocalizationManager.Get("Str_UpdateChecking", "Güncellemeler denetleniyor…");

        try
        {
            UpdateCheckResult result = await UpdateService.CheckForUpdatesAsync(
                _settings.GitHubRepo,
                CancellationToken.None);

            if (_isClosing) return;

            _pendingUpdate = result;

            if (!string.IsNullOrWhiteSpace(result.ErrorMessage))
            {
                UpdateStatusText.Text = $"{LocalizationManager.Get("Str_UpdateError", "Güncelleme denetlenemedi")}: {result.ErrorMessage}";
                return;
            }

            if (!result.IsUpdateAvailable)
            {
                UpdateStatusText.Text = $"{LocalizationManager.Get("Str_UpdateUpToDate", "Spotlight güncel.")} (v{result.CurrentVersion})";
                return;
            }

            UpdateStatusText.Text = $"{LocalizationManager.Get("Str_UpdateAvailable", "Yeni sürüm mevcut")}: v{result.LatestVersion} (mevcut: v{result.CurrentVersion})";

            if (!string.IsNullOrWhiteSpace(result.ReleaseNotes))
            {
                ReleaseNotesText.Text = result.ReleaseNotes.Trim();
                ReleaseNotesContainer.Visibility = Visibility.Visible;
            }

            if (!string.IsNullOrWhiteSpace(result.InstallerDownloadUrl))
            {
                DownloadUpdateButton.Visibility = Visibility.Visible;
                DownloadUpdateButton.IsEnabled = true;
            }
        }
        catch (Exception ex)
        {
            if (!_isClosing)
                UpdateStatusText.Text = $"{LocalizationManager.Get("Str_UpdateError", "Güncelleme denetlenemedi")}: {ex.Message}";
        }
        finally
        {
            if (!_isClosing)
                CheckUpdatesButton.IsEnabled = true;
        }
    }

    private async void DownloadUpdate_Click(object sender, RoutedEventArgs e)
    {
        string? url = _pendingUpdate?.InstallerDownloadUrl;
        if (string.IsNullOrWhiteSpace(url))
            return;

        DownloadUpdateButton.IsEnabled = false;
        CheckUpdatesButton.IsEnabled = false;
        UpdateProgressBar.Value = 0;
        UpdateProgressBar.Visibility = Visibility.Visible;
        UpdateStatusText.Text = "Kurulum dosyası indiriliyor…";

        var progress = new Progress<double>(ratio =>
        {
            if (!_isClosing)
                UpdateProgressBar.Value = ratio;
        });

        try
        {
            string installerPath = await UpdateService.DownloadInstallerAsync(
                url,
                progress,
                CancellationToken.None);

            if (_isClosing) return;

            UpdateStatusText.Text = "Kurulum başlatılıyor…";
            Process.Start(new ProcessStartInfo(installerPath)
            {
                UseShellExecute = true
            });

            // Kurulum calisan Spotlight.exe'nin uzerine yazamaz: setup acildiktan
            // sonra uygulama tamamen kapanir. (UAC iptal edilirse Process.Start
            // hata firlatir ve uygulama acik kalir.)
            UpdateStatusText.Text = "Kurulum başlatıldı, Spotlight kapatılıyor…";
            ((App)Application.Current).ExitForUpdate();
        }
        catch (Exception ex)
        {
            if (!_isClosing)
            {
                UpdateStatusText.Text = "İndirme başarısız: " + ex.Message;
                DownloadUpdateButton.IsEnabled = true;
            }
        }
        finally
        {
            if (!_isClosing)
                CheckUpdatesButton.IsEnabled = true;
        }
    }
}

internal sealed class PreviewCornerRadiusConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is double d ? new CornerRadius(Math.Max(0, d)) : new CornerRadius(12);

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

internal sealed class PreviewCompactPaddingConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is true ? new Thickness(8, 4, 8, 4) : new Thickness(8, 7, 8, 7);

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}
