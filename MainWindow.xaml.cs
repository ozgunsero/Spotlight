using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Spotlight.Interop;
using Spotlight.Models;
using Spotlight.Services;
using Spotlight.Services.Indexing;

namespace Spotlight;

public partial class MainWindow : Window
{
    private readonly AppSettings _settings = AppSettings.Current;
    private readonly SearchService _search = new();
    private readonly IconProvider _icons = new();
    private readonly ObservableCollection<SearchResultItem> _results = new();
    private readonly HotKeyManager _hotKey = new();

    private const int WM_DEVICECHANGE = 0x0219;
    private const int DBT_DEVICEARRIVAL = 0x8000;
    private const int DBT_DEVICEREMOVECOMPLETE = 0x8004;

    private CancellationTokenSource? _searchCts;
    private CancellationTokenSource? _previewCts;
    private HwndSource? _hwndSource;
    private DispatcherTimer? _deviceChangeTimer;
    private bool _blurred;
    private string? _hotKeyError;
    private IndexState _lastIndexState = LocalIndexService.Instance.State;

    public MainWindow()
    {
        // Tema, XAML yuklenmeden once hazir olmali (DynamicResource'lar bos kalmasin).
        ThemeManager.Apply(_settings);

        InitializeComponent();

        ResultsList.ItemsSource = _results;
        Deactivated += OnDeactivated;
        _settings.PropertyChanged += OnSettingChanged;

        // Indeks kurulurken durum satiri canli guncellensin.
        LocalIndexService.Instance.StateChanged += OnIndexStateChanged;
    }

    private void OnIndexStateChanged(object? sender, EventArgs e) =>
        Dispatcher.BeginInvoke(new Action(() =>
        {
            IndexState current = LocalIndexService.Instance.State;
            bool becameReady = _lastIndexState != IndexState.Hazir && current == IndexState.Hazir;
            _lastIndexState = current;

            if (!IsVisible || SearchBox.Text.Length == 0) return;

            if (becameReady)
            {
                _ = RunSearchAsync(SearchBox.Text);
                return;
            }

            if (_results.Count == 0)
            {
                SetStatus(_search.CheckStatus() == SearchStatus.Ok
                    ? "Sonuç bulunamadı."
                    : NoEngineMessage());
            }
        }), System.Windows.Threading.DispatcherPriority.Background);

    // =====================================================================
    //  Pencere yasam dongusu
    // =====================================================================

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        ApplyBackdrop();

        if (!_hotKey.Register(this, _settings.HotKeyModifiers, _settings.HotKeyKey))
        {
            _hotKeyError = $"{_settings.HotKeyDisplay} kısayolu kaydedilemedi (başka bir uygulama kullanıyor olabilir). " +
                           "Tepsi menüsünden Ayarlar > Kısayol ile değiştirebilirsiniz.";
            SetStatus(_hotKeyError);
        }

        _hotKey.HotKeyPressed += (_, _) => Toggle();

        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        _hwndSource = HwndSource.FromHwnd(hwnd);
        _hwndSource?.AddHook(DeviceWndProc);
        ClipboardHistoryService.Instance.Attach(hwnd);

        _deviceChangeTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(2)
        };
        _deviceChangeTimer.Tick += OnDeviceChangeTimerTick;

        VerifyIndexReady();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        // Kapatma yerine gizle: HWND yasamali ki global kisayol calismaya devam etsin.
        e.Cancel = true;
        HideLauncher();
        base.OnClosing(e);
    }

    /// <summary>
    /// Pencereyi gostermeden HWND olusturur (OnSourceInitialized tetiklenir).
    /// Global kisayolun uygulama acilir acilmaz calismasi icin gereklidir.
    /// </summary>
    internal void EnsureInitialized() => new System.Windows.Interop.WindowInteropHelper(this).EnsureHandle();

    /// <summary>
    /// Pencereyi ekran disinda bir kez gosterip gizler. Ilk gosterimin maliyeti
    /// (gorsel agacin kurulmasi, JIT, ilk cizim) boylece acilista odenir; kisayola
    /// ilk basista pencere beklemeden gelir.
    /// </summary>
    internal void WarmUp()
    {
        if (IsVisible) return;

        ShowActivated = false;
        Left = -32000;
        Top = -32000;

        Show();
        UpdateLayout();
        Hide();

        ShowActivated = true;
    }

    /// <summary>Tepsi menusunden "Cikis" secildiginde App tarafindan cagrilir.</summary>
    internal void ShutdownForReal()
    {
        Deactivated -= OnDeactivated;
        _settings.PropertyChanged -= OnSettingChanged;
        LocalIndexService.Instance.StateChanged -= OnIndexStateChanged;

        if (_deviceChangeTimer is not null)
        {
            _deviceChangeTimer.Stop();
            _deviceChangeTimer.Tick -= OnDeviceChangeTimerTick;
            _deviceChangeTimer = null;
        }

        if (_hwndSource is { IsDisposed: false })
            _hwndSource.RemoveHook(DeviceWndProc);
        _hwndSource = null;

        _searchCts?.Cancel();
        _searchCts?.Dispose();
        _searchCts = null;

        _previewCts?.Cancel();
        _previewCts?.Dispose();
        _previewCts = null;

        _settings.Save();
        _hotKey.Dispose();
        _icons.Dispose();

        Application.Current.Shutdown();
    }

    private IntPtr DeviceWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_DEVICECHANGE)
        {
            int evt = wParam.ToInt32();
            if (evt == DBT_DEVICEARRIVAL || evt == DBT_DEVICEREMOVECOMPLETE)
            {
                _deviceChangeTimer?.Stop();
                _deviceChangeTimer?.Start();
            }
        }
        else if (AppSettings.Current.EnableClipboardHistory &&
                 ClipboardHistoryService.Instance.ProcessWindowMessage(msg))
        {
            handled = false;
        }
        return IntPtr.Zero;
    }

    private void OnDeviceChangeTimerTick(object? sender, EventArgs e)
    {
        _deviceChangeTimer?.Stop();

        if (AppSettings.Current.AutoBuildIndex &&
            ElevationService.IsElevated &&
            string.IsNullOrWhiteSpace(AppSettings.Current.IndexDrives))
        {
            _ = Task.Run(() => LocalIndexService.Instance.BuildAsync(LocalIndexService.DetectIndexableDrives()));
        }
    }

    private void OnDeactivated(object? sender, EventArgs e)
    {
        if (_settings.HideOnDeactivate && IsVisible)
            HideLauncher();
    }

    // =====================================================================
    //  Ayar / tema uygulama
    // =====================================================================

    private void OnSettingChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(AppSettings.Theme):
            case nameof(AppSettings.Backdrop):
            case nameof(AppSettings.Transparency):
                ThemeManager.Apply(_settings);
                ApplyBackdrop();
                break;

            case nameof(AppSettings.CornerRadius):
            case nameof(AppSettings.CompactRows):
            case nameof(AppSettings.IconSize):
            case nameof(AppSettings.ShowIcons):
            case nameof(AppSettings.SearchFontSize):
            case nameof(AppSettings.ResultFontSize):
                ThemeManager.Apply(_settings);
                ApplyRootChrome();
                break;

            case nameof(AppSettings.WindowWidth):
            case nameof(AppSettings.TopRatio):
            case nameof(AppSettings.ListMaxHeight):
                if (IsVisible) RepositionSoon();
                break;

            case nameof(AppSettings.ShowPreviewPane):
                RefreshPreviewForSelection();
                break;

            case nameof(AppSettings.ShowFrequentWhenEmpty):
                if (IsVisible && string.IsNullOrWhiteSpace(SearchBox.Text))
                    _ = RunSearchAsync(string.Empty);
                break;
        }
    }

    private void ApplyBackdrop()
    {
        _blurred = WindowEffects.ApplyBackdrop(this, _settings.Backdrop != BackdropStyle.Duz, ThemeManager.Current.IsDark);
        ApplyRootChrome();
    }

    /// <summary>
    /// Kok cercevenin koseleri. Bulaniklik acikken pencereyi DWM yuvarliyor (~8px);
    /// cerceve de ona uymali ki bulaniklik koselerden tasmasin. Zemin her iki
    /// durumda da SurfaceBrush'tir; alfasi saydamlik ayarindan gelir.
    /// </summary>
    private void ApplyRootChrome() =>
        RootBorder.CornerRadius = new CornerRadius(_blurred ? (WindowEffects.SupportsRoundedBlur ? 8 : 0) : _settings.CornerRadius);

    /// <summary>Ayarlar penceresinden kisayol degistirildiginde cagrilir.</summary>
    public bool TryApplyHotKey(HotKeyModifiers modifiers, Key key)
    {
        if (!_hotKey.Rebind(modifiers, key))
            return false;

        _hotKeyError = null;
        if (StatusBar.Visibility == Visibility.Visible && _results.Count == 0 && _search.CheckStatus() == SearchStatus.Ok)
            SetStatus(null);

        return true;
    }

    // =====================================================================
    //  Goster / gizle
    // =====================================================================

    public void Toggle()
    {
        if (IsVisible && IsActive)
        {
            HideLauncher();
        }
        else if (IsVisible)
        {
            Topmost = true;
            Activate();
            WindowEffects.ForceForeground(this);
            SearchBox.Focus();
            Keyboard.Focus(SearchBox);
        }
        else
        {
            ShowLauncher();
        }
    }

    public void ShowLauncher()
    {
        if (_settings.ClearQueryOnHide)
        {
            SearchBox.Text = string.Empty;
            ClearResults();
        }

        // Konumu pencere gorunmeden once ver: yanlis yerde belirip ziplamasin.
        WindowEffects.PositionOnActiveScreen(this, _settings.TopRatio);

        Show();
        Topmost = true;

        // Odagi hemen al; kuyruga atilirsa ilk cizimin arkasinda bekler.
        Activate();
        WindowEffects.ForceForeground(this);
        SearchBox.Focus();
        Keyboard.Focus(SearchBox);

        if (!_settings.ClearQueryOnHide)
            SearchBox.SelectAll();

        if (string.IsNullOrWhiteSpace(SearchBox.Text) && _settings.ShowFrequentWhenEmpty)
            _ = RunSearchAsync(string.Empty);

        // Yukseklik yerlesimden sonra kesinlesir; konumu bir kez daha dogrula.
        RepositionSoon();
        VerifyIndexReady();
    }

    public void OpenWithQuery(string initialQuery)
    {
        ShowLauncher();
        SearchBox.Text = initialQuery ?? string.Empty;
        SearchBox.CaretIndex = SearchBox.Text.Length;
        _ = RunSearchAsync(SearchBox.Text);
    }

    public void HideLauncher()
    {
        _searchCts?.Cancel();
        _previewCts?.Cancel();
        Hide();

        if (_settings.ClearQueryOnHide)
        {
            SearchBox.Text = string.Empty;
            _searchCts?.Cancel();
            ClearResults();
        }
    }

    /// <summary>Yerlesim oturduktan sonra konumlandir (SizeToContent="Height").</summary>
    private void RepositionSoon(bool focus = false)
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            WindowEffects.PositionOnActiveScreen(this, _settings.TopRatio);

            if (!focus) return;

            Activate();
            WindowEffects.ForceForeground(this);
            SearchBox.Focus();
            Keyboard.Focus(SearchBox);
        }), System.Windows.Threading.DispatcherPriority.Input);
    }

    // =====================================================================
    //  Arama (debounce + indeks)
    // =====================================================================

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        PlaceholderText.Visibility = SearchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        _ = RunSearchAsync(SearchBox.Text);
    }

    private async Task RunSearchAsync(string query)
    {
        _searchCts?.Cancel();
        _searchCts?.Dispose();
        var cts = new CancellationTokenSource();
        _searchCts = cts;
        var token = cts.Token;

        if (string.IsNullOrWhiteSpace(query))
        {
            if (!_settings.ShowFrequentWhenEmpty || !IsVisible)
            {
                ClearResults();
                return;
            }

            try
            {
                var suggestions = await Task.Run(() => _search.GetEmptyQuerySuggestions(8), token);
                await LoadIconsAsync(suggestions, token);
                if (token.IsCancellationRequested) return;

                ApplyResults(suggestions, isEmptyQuery: true);
            }
            catch (OperationCanceledException)
            {
            }
            catch (AggregateException ex) when (ex.Flatten().InnerExceptions.All(inner => inner is OperationCanceledException))
            {
            }
            catch (Exception ex)
            {
                SetStatus("Arama hatası: " + ex.Message);
            }
            return;
        }

        try
        {
            // Debounce: kullanici hala yaziyorsa indekse hic gitme.
            if (_settings.DebounceMs > 0)
                await Task.Delay(_settings.DebounceMs, token);

            var items = await _search.SearchAsync(query, token);
            await LoadIconsAsync(items, token);

            if (token.IsCancellationRequested) return;

            ApplyResults(items, isEmptyQuery: false);
        }
        catch (OperationCanceledException)
        {
            // Yeni bir tusa basildi; bu sorgu artik gecersiz.
        }
        catch (AggregateException ex) when (ex.Flatten().InnerExceptions.All(inner => inner is OperationCanceledException))
        {
            // Paralel arama iptalinden sarilmis iptal istisnasi; yok say.
        }
        catch (Exception ex)
        {
            SetStatus("Arama hatası: " + ex.Message);
        }
    }

    private async Task LoadIconsAsync(IReadOnlyList<SearchResultItem> items, CancellationToken token)
    {
        if (!_settings.ShowIcons || items.Count == 0)
            return;

        await Task.Run(() =>
        {
            int appIconSize = (int)Math.Round(_settings.IconSize * 1.5);

            foreach (var item in items)
            {
                token.ThrowIfCancellationRequested();

                // Hesaplama, web, sistem komutu veya renk onizlemesi XAML'de cizilir.
                if (item.HasActionGlyph || item.HasColorPreview) continue;

                // Store/UWP uygulamalarinin diskte dosyasi yoktur; ikon kabuk
                // ogesinden alinir.
                item.Icon = item.IsApp
                    ? _icons.GetAppIcon(item.AppParsingName!, appIconSize)
                    : _icons.GetIcon(item.FullPath, item.IsFolder);
            }
        }, token);
    }

    private void ApplyResults(IReadOnlyList<SearchResultItem> items, bool isEmptyQuery)
    {
        _results.Clear();
        foreach (var item in items) _results.Add(item);

        bool any = _results.Count > 0;
        ResultsArea.Visibility = any ? Visibility.Visible : Visibility.Collapsed;
        Separator.Visibility = any ? Visibility.Visible : Visibility.Collapsed;
        CountText.Text = any ? _results.Count.ToString() : string.Empty;

        if (any)
        {
            if (_settings.SelectFirstResult)
            {
                ResultsList.SelectedIndex = 0;
                ResultsList.ScrollIntoView(_results[0]);
            }
            else
            {
                RefreshPreviewForSelection();
            }
            SetStatus(null);
        }
        else
        {
            _previewCts?.Cancel();
            ActionFooter.Visibility = Visibility.Collapsed;
            ActionHintText.Text = string.Empty;
            ClearPreviewPane();

            if (isEmptyQuery)
            {
                SetStatus(null);
            }
            else
            {
                SetStatus(_search.CheckStatus() == SearchStatus.Ok
                    ? "Sonuç bulunamadı."
                    : NoEngineMessage());
            }
        }
    }

    private void ClearResults()
    {
        _previewCts?.Cancel();
        _results.Clear();
        ResultsArea.Visibility = Visibility.Collapsed;
        Separator.Visibility = Visibility.Collapsed;
        ActionFooter.Visibility = Visibility.Collapsed;
        ActionHintText.Text = string.Empty;
        ClearPreviewPane();
        CountText.Text = string.Empty;
        SetStatus(null);
    }

    private void SetStatus(string? message)
    {
        StatusText.Text = message ?? string.Empty;
        StatusBar.Visibility = string.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void VerifyIndexReady()
    {
        if (_search.CheckStatus() != SearchStatus.Ok)
            SetStatus(NoEngineMessage());
        else if (!string.IsNullOrEmpty(_hotKeyError))
            SetStatus(_hotKeyError);
    }

    /// <summary>
    /// Dosya araması yapılamadığında gösterilecek mesaj: indeks kuruluyor mu,
    /// yönetici hakkı mı yok, yoksa indeks kapalı mı?
    /// </summary>
    private static string NoEngineMessage()
    {
        LocalIndexService index = LocalIndexService.Instance;

        return index.State switch
        {
            IndexState.Kuruluyor =>
                "Dosya indeksi kuruluyor — " + index.StatusText + " Uygulama sonuçları şimdiden aranabilir.",

            IndexState.YetkiYok =>
                "Dosya indeksi kurulamadı: yönetici hakkı yok. " +
                "Tepsi menüsü > Ayarlar > Yönetici & İndeks bölümünden yönetici olarak yeniden başlatın.",

            IndexState.Hata =>
                "Dosya indeksi hatası: " + index.StatusText,

            _ when !AppSettings.Current.AutoBuildIndex =>
                "Dosya indeksi kapalı. Ayarlar > Yönetici & İndeks bölümünden kurabilirsiniz.",

            _ =>
                "Dosya araması için indeks henüz hazır değil. " +
                "Tepsi menüsünden \"İndeksi yeniden kur\" ya da Ayarlar > Yönetici & İndeks."
        };
    }

    // =====================================================================
    //  Klavye navigasyonu
    // =====================================================================

    private void SearchBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;

        switch (key)
        {
            case Key.Escape:
                HideLauncher();
                e.Handled = true;
                break;

            case Key.Down:
                MoveSelection(+1);
                e.Handled = true;
                break;

            case Key.Up:
                MoveSelection(-1);
                e.Handled = true;
                break;

            case Key.PageDown:
                MoveSelection(+8);
                e.Handled = true;
                break;

            case Key.PageUp:
                MoveSelection(-8);
                e.Handled = true;
                break;

            case Key.Enter:
                // Ctrl / Shift + Enter -> dosyayi Explorer'da secili olarak goster
                bool reveal = (Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Shift)) != 0;
                OpenSelected(reveal);
                e.Handled = true;
                break;

            case Key.Tab:
                if (!Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) &&
                    ResultsList.SelectedItem is SearchResultItem sel &&
                    sel.IsFolder &&
                    !string.IsNullOrWhiteSpace(sel.FullPath))
                {
                    SearchBox.Text = sel.FullPath.TrimEnd('\\') + "\\";
                    SearchBox.CaretIndex = SearchBox.Text.Length;
                    e.Handled = true;
                }
                else
                {
                    MoveSelection(Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? -1 : +1);
                    e.Handled = true;
                }
                break;

            case Key.C when Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift):
                CopySelectedPath();
                e.Handled = true;
                break;

            case Key.P when Keyboard.Modifiers == ModifierKeys.Alt:
                _settings.ShowPreviewPane = !_settings.ShowPreviewPane;
                _settings.Save();
                RefreshPreviewForSelection();
                e.Handled = true;
                break;
        }
    }

    private void MoveSelection(int delta)
    {
        if (_results.Count == 0) return;

        int index = Math.Clamp(ResultsList.SelectedIndex + delta, 0, _results.Count - 1);
        ResultsList.SelectedIndex = index;
        ResultsList.ScrollIntoView(_results[index]);
    }

    // =====================================================================
    //  Onizleme & baglamsal eylem cubugu
    // =====================================================================

    private void ResultsList_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        RefreshPreviewForSelection();

    private void RefreshPreviewForSelection()
    {
        _previewCts?.Cancel();
        _previewCts?.Dispose();
        _previewCts = null;

        var selected = ResultsList.SelectedItem as SearchResultItem;
        UpdateActionFooter(selected);

        if (selected is null || !_settings.ShowPreviewPane)
        {
            ClearPreviewPane();
            return;
        }

        var cts = new CancellationTokenSource();
        _previewCts = cts;
        _ = LoadPreviewAsync(selected, cts.Token);
    }

    private async Task LoadPreviewAsync(SearchResultItem item, CancellationToken token)
    {
        try
        {
            await Task.Delay(120, token);
            FilePreviewData? data = await FilePreviewService.LoadAsync(item, token);
            if (token.IsCancellationRequested) return;

            if (data is null)
            {
                ClearPreviewPane();
                return;
            }

            ApplyPreviewData(data);
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
            if (!token.IsCancellationRequested)
                ClearPreviewPane();
        }
    }

    private void ApplyPreviewData(FilePreviewData data)
    {
        PreviewTitle.Text = data.Title;
        PreviewSubtitle.Text = data.Subtitle;
        PreviewSubtitle.Visibility = string.IsNullOrWhiteSpace(data.Subtitle) ? Visibility.Collapsed : Visibility.Visible;

        if (data.Image is not null)
        {
            PreviewImage.Source = data.Image;
            PreviewImage.Visibility = Visibility.Visible;
        }
        else
        {
            PreviewImage.Source = null;
            PreviewImage.Visibility = Visibility.Collapsed;
        }

        if (!string.IsNullOrWhiteSpace(data.ColorHex))
        {
            try
            {
                var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(data.ColorHex));
                brush.Freeze();
                PreviewColorSwatch.Background = brush;
                PreviewColorSwatch.Visibility = Visibility.Visible;
            }
            catch
            {
                PreviewColorSwatch.Background = Brushes.Transparent;
                PreviewColorSwatch.Visibility = Visibility.Collapsed;
            }
        }
        else
        {
            PreviewColorSwatch.Background = Brushes.Transparent;
            PreviewColorSwatch.Visibility = Visibility.Collapsed;
        }

        RenderPreviewText(data.TextContent, data.LanguageHint);

        PreviewPane.Visibility = Visibility.Visible;
    }

    private void ClearPreviewPane()
    {
        PreviewPane.Visibility = Visibility.Collapsed;
        PreviewImage.Source = null;
        PreviewImage.Visibility = Visibility.Collapsed;
        PreviewColorSwatch.Background = Brushes.Transparent;
        PreviewColorSwatch.Visibility = Visibility.Collapsed;
        PreviewTitle.Text = string.Empty;
        PreviewSubtitle.Text = string.Empty;
        PreviewRichText.Document.Blocks.Clear();
        PreviewRichText.Visibility = Visibility.Collapsed;
        PreviewDivider.Visibility = Visibility.Collapsed;
    }

    private const int MaxPreviewRenderChars = 8000;
    private const int MaxPreviewRenderLines = 150;

    private static readonly Brush DarkGreenBrush = CreateFrozenBrush(0x7E, 0xE7, 0x87);
    private static readonly Brush LightGreenBrush = CreateFrozenBrush(0x1A, 0x7F, 0x37);
    private static readonly Brush DarkAmberBrush = CreateFrozenBrush(0xF2, 0xCC, 0x60);
    private static readonly Brush LightAmberBrush = CreateFrozenBrush(0x9A, 0x67, 0x00);
    private static readonly Brush DarkCyanBrush = CreateFrozenBrush(0x79, 0xC0, 0xFF);
    private static readonly Brush LightCyanBrush = CreateFrozenBrush(0x05, 0x50, 0xAE);

    private static readonly HashSet<string> CodeKeywords = new(StringComparer.Ordinal)
    {
        "using", "namespace", "class", "struct", "record", "interface", "enum",
        "public", "private", "internal", "protected", "static", "readonly", "const",
        "void", "async", "await", "return", "if", "else", "switch", "case", "break",
        "for", "foreach", "while", "var", "new", "true", "false", "null", "try", "catch",
        "function", "param", "def", "import", "from", "let", "export"
    };

    private static Brush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private void RenderPreviewText(string? text, string? languageHint)
    {
        PreviewRichText.Document.Blocks.Clear();
        PreviewRichText.Document.PagePadding = new Thickness(0);

        if (string.IsNullOrWhiteSpace(text))
        {
            PreviewRichText.Visibility = Visibility.Collapsed;
            PreviewDivider.Visibility = Visibility.Collapsed;
            return;
        }

        bool truncated = false;
        string content = text;
        if (content.Length > MaxPreviewRenderChars)
        {
            content = content[..MaxPreviewRenderChars];
            truncated = true;
        }

        bool isDark = ThemeManager.Current.IsDark;
        Brush defaultBrush = TryFindResource("TextPrimaryBrush") as Brush ?? PreviewRichText.Foreground;
        Brush mutedBrush = TryFindResource("TextTertiaryBrush") as Brush ?? Brushes.Gray;
        Brush accentBrush = TryFindResource("AccentBrush") as Brush ?? (isDark ? DarkCyanBrush : LightCyanBrush);
        Brush greenBrush = isDark ? DarkGreenBrush : LightGreenBrush;
        Brush amberBrush = isDark ? DarkAmberBrush : LightAmberBrush;
        Brush cyanBrush = isDark ? DarkCyanBrush : LightCyanBrush;

        string? lang = languageHint?.Trim().ToLowerInvariant();
        string[] lines = content.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        int lineCount = Math.Min(lines.Length, MaxPreviewRenderLines);
        if (lines.Length > MaxPreviewRenderLines)
            truncated = true;

        for (int i = 0; i < lineCount; i++)
        {
            var para = new Paragraph { Margin = new Thickness(0) };
            AppendHighlightedLine(para, lines[i], lang, defaultBrush, mutedBrush, accentBrush, greenBrush, amberBrush, cyanBrush);
            PreviewRichText.Document.Blocks.Add(para);
        }

        if (truncated)
        {
            var tail = new Paragraph { Margin = new Thickness(0, 4, 0, 0) };
            tail.Inlines.Add(new Run("… (önizleme kısaltıldı)") { Foreground = mutedBrush });
            PreviewRichText.Document.Blocks.Add(tail);
        }

        PreviewRichText.Visibility = Visibility.Visible;
        PreviewDivider.Visibility = Visibility.Visible;
    }

    private static void AppendHighlightedLine(
        Paragraph para,
        string line,
        string? lang,
        Brush defaultBrush,
        Brush mutedBrush,
        Brush accentBrush,
        Brush greenBrush,
        Brush amberBrush,
        Brush cyanBrush)
    {
        if (line.Length == 0)
        {
            para.Inlines.Add(new Run(string.Empty));
            return;
        }

        switch (lang)
        {
            case "md":
            {
                string trimmed = line.TrimStart();
                if (trimmed.StartsWith('#'))
                {
                    para.Inlines.Add(new Run(line) { Foreground = accentBrush, FontWeight = FontWeights.SemiBold });
                    return;
                }
                if (trimmed.StartsWith('>') || trimmed.StartsWith("```", StringComparison.Ordinal))
                {
                    para.Inlines.Add(new Run(line) { Foreground = mutedBrush });
                    return;
                }
                if (trimmed.StartsWith("- ", StringComparison.Ordinal) || trimmed.StartsWith("* ", StringComparison.Ordinal))
                {
                    int bulletIdx = line.IndexOf(trimmed[0]);
                    para.Inlines.Add(new Run(line[..(bulletIdx + 2)]) { Foreground = amberBrush });
                    para.Inlines.Add(new Run(line[(bulletIdx + 2)..]) { Foreground = defaultBrush });
                    return;
                }
                para.Inlines.Add(new Run(line) { Foreground = defaultBrush });
                return;
            }

            case "zip":
            {
                int parenIdx = line.LastIndexOf('(');
                if (parenIdx > 0 && line.EndsWith(')'))
                {
                    para.Inlines.Add(new Run(line[..parenIdx]) { Foreground = defaultBrush });
                    para.Inlines.Add(new Run(line[parenIdx..]) { Foreground = mutedBrush });
                    return;
                }
                para.Inlines.Add(new Run(line) { Foreground = defaultBrush });
                return;
            }

            case "pdf":
            {
                string trimmed = line.TrimStart();
                if (trimmed.StartsWith('['))
                {
                    para.Inlines.Add(new Run(line) { Foreground = mutedBrush });
                    return;
                }
                int colonIdx = line.IndexOf(':');
                if (colonIdx > 0 && colonIdx < 24 && !line[..colonIdx].Contains(' '))
                {
                    para.Inlines.Add(new Run(line[..(colonIdx + 1)]) { Foreground = amberBrush });
                    para.Inlines.Add(new Run(line[(colonIdx + 1)..]) { Foreground = defaultBrush });
                    return;
                }
                para.Inlines.Add(new Run(line) { Foreground = defaultBrush });
                return;
            }

            case "json":
                HighlightJsonLine(para, line, defaultBrush, mutedBrush, greenBrush, amberBrush, cyanBrush);
                return;

            case "xml":
            case "xaml":
                HighlightXmlLine(para, line, defaultBrush, mutedBrush, greenBrush, amberBrush, cyanBrush);
                return;

            case "cs":
            case "ps1":
            case "js":
            case "ts":
            case "py":
                HighlightCodeLine(para, line, lang, defaultBrush, mutedBrush, greenBrush, amberBrush);
                return;

            default:
                para.Inlines.Add(new Run(line) { Foreground = defaultBrush });
                return;
        }
    }

    private static void HighlightJsonLine(
        Paragraph para,
        string line,
        Brush defaultBrush,
        Brush mutedBrush,
        Brush greenBrush,
        Brush amberBrush,
        Brush cyanBrush)
    {
        int i = 0;
        while (i < line.Length)
        {
            char c = line[i];
            if (c == '"')
            {
                int end = FindClosingQuote(line, i + 1, '"');
                string token = line[i..(end + 1)];
                int j = end + 1;
                while (j < line.Length && char.IsWhiteSpace(line[j])) j++;
                bool isKey = j < line.Length && line[j] == ':';
                para.Inlines.Add(new Run(token) { Foreground = isKey ? cyanBrush : greenBrush });
                i = end + 1;
            }
            else if (char.IsDigit(c) || (c == '-' && i + 1 < line.Length && char.IsDigit(line[i + 1])))
            {
                int start = i;
                i++;
                while (i < line.Length && (char.IsDigit(line[i]) || line[i] is '.' or 'e' or 'E' or '+' or '-')) i++;
                para.Inlines.Add(new Run(line[start..i]) { Foreground = amberBrush });
            }
            else if (c is '{' or '}' or '[' or ']' or ':' or ',')
            {
                para.Inlines.Add(new Run(c.ToString()) { Foreground = mutedBrush });
                i++;
            }
            else if (char.IsLetter(c))
            {
                int start = i;
                while (i < line.Length && char.IsLetter(line[i])) i++;
                string word = line[start..i];
                Brush brush = word is "true" or "false" or "null" ? amberBrush : defaultBrush;
                para.Inlines.Add(new Run(word) { Foreground = brush });
            }
            else
            {
                int start = i;
                while (i < line.Length && line[i] != '"' && !char.IsDigit(line[i]) && !char.IsLetter(line[i]) &&
                       line[i] is not ('{' or '}' or '[' or ']' or ':' or ',' or '-'))
                    i++;
                para.Inlines.Add(new Run(line[start..i]) { Foreground = defaultBrush });
            }
        }
    }

    private static void HighlightXmlLine(
        Paragraph para,
        string line,
        Brush defaultBrush,
        Brush mutedBrush,
        Brush greenBrush,
        Brush amberBrush,
        Brush cyanBrush)
    {
        string trimmed = line.TrimStart();
        if (trimmed.StartsWith("<!--", StringComparison.Ordinal))
        {
            para.Inlines.Add(new Run(line) { Foreground = mutedBrush });
            return;
        }

        int i = 0;
        while (i < line.Length)
        {
            if (line[i] == '<')
            {
                int close = line.IndexOf('>', i + 1);
                if (close < 0)
                {
                    para.Inlines.Add(new Run(line[i..]) { Foreground = amberBrush });
                    return;
                }

                int pos = i + 1;
                string prefix = pos < close && line[pos] == '/' ? "</" : "<";
                if (prefix.Length == 2) pos++;
                para.Inlines.Add(new Run(prefix) { Foreground = mutedBrush });

                int nameStart = pos;
                while (pos < close && !char.IsWhiteSpace(line[pos]) && line[pos] != '/') pos++;
                if (pos > nameStart)
                    para.Inlines.Add(new Run(line[nameStart..pos]) { Foreground = amberBrush });

                while (pos < close)
                {
                    if (line[pos] == '"' || line[pos] == '\'')
                    {
                        char q = line[pos];
                        int endQ = line.IndexOf(q, pos + 1);
                        if (endQ < 0 || endQ >= close) endQ = close - 1;
                        para.Inlines.Add(new Run(line[pos..(endQ + 1)]) { Foreground = greenBrush });
                        pos = endQ + 1;
                    }
                    else if (char.IsLetter(line[pos]) || line[pos] == '_')
                    {
                        int attrStart = pos;
                        while (pos < close && !char.IsWhiteSpace(line[pos]) && line[pos] is not ('=' or '/')) pos++;
                        para.Inlines.Add(new Run(line[attrStart..pos]) { Foreground = cyanBrush });
                    }
                    else if (line[pos] == '/' && pos + 1 == close)
                    {
                        para.Inlines.Add(new Run("/") { Foreground = mutedBrush });
                        pos++;
                    }
                    else
                    {
                        para.Inlines.Add(new Run(line[pos].ToString()) { Foreground = defaultBrush });
                        pos++;
                    }
                }

                para.Inlines.Add(new Run(">") { Foreground = mutedBrush });
                i = close + 1;
            }
            else
            {
                int nextTag = line.IndexOf('<', i);
                if (nextTag < 0)
                {
                    para.Inlines.Add(new Run(line[i..]) { Foreground = defaultBrush });
                    return;
                }
                para.Inlines.Add(new Run(line[i..nextTag]) { Foreground = defaultBrush });
                i = nextTag;
            }
        }
    }

    private static void HighlightCodeLine(
        Paragraph para,
        string line,
        string lang,
        Brush defaultBrush,
        Brush mutedBrush,
        Brush greenBrush,
        Brush amberBrush)
    {
        string commentToken = lang is "ps1" or "py" ? "#" : "//";
        int i = 0;
        while (i < line.Length)
        {
            if (line.AsSpan(i).StartsWith(commentToken, StringComparison.Ordinal))
            {
                para.Inlines.Add(new Run(line[i..]) { Foreground = mutedBrush });
                return;
            }

            char c = line[i];
            if (c is '"' or '\'')
            {
                int end = FindClosingQuote(line, i + 1, c);
                para.Inlines.Add(new Run(line[i..(end + 1)]) { Foreground = greenBrush });
                i = end + 1;
            }
            else if (char.IsLetter(c) || c == '_')
            {
                int start = i;
                while (i < line.Length && (char.IsLetterOrDigit(line[i]) || line[i] == '_')) i++;
                string word = line[start..i];
                para.Inlines.Add(new Run(word) { Foreground = CodeKeywords.Contains(word) ? amberBrush : defaultBrush });
            }
            else if (char.IsDigit(c))
            {
                int start = i;
                while (i < line.Length && (char.IsDigit(line[i]) || line[i] == '.')) i++;
                para.Inlines.Add(new Run(line[start..i]) { Foreground = amberBrush });
            }
            else
            {
                int start = i;
                while (i < line.Length && line[i] is not ('"' or '\'') && !char.IsLetterOrDigit(line[i]) && line[i] != '_' &&
                       !line.AsSpan(i).StartsWith(commentToken, StringComparison.Ordinal))
                    i++;
                if (i == start) i++;
                para.Inlines.Add(new Run(line[start..i]) { Foreground = defaultBrush });
            }
        }
    }

    private static int FindClosingQuote(string line, int startIndex, char quote)
    {
        for (int i = startIndex; i < line.Length; i++)
        {
            if (line[i] == '\\')
            {
                i++;
                continue;
            }
            if (line[i] == quote)
                return i;
        }
        return line.Length - 1;
    }

    private void UpdateActionFooter(SearchResultItem? item)
    {
        if (item is null || _results.Count == 0)
        {
            ActionFooter.Visibility = Visibility.Collapsed;
            ActionHintText.Text = string.Empty;
            return;
        }

        ActionHintText.Text = item switch
        {
            { IsCalculation: true } => "Enter: Sonucu kopyala  ·  Ctrl+Shift+C: Kopyala",
            { IsWebAction: true } => "Enter: Tarayıcıda aç  ·  Ctrl+Shift+C: URL kopyala",
            { IsSystemCommand: true } => "Enter: Komutu çalıştır",
            { IsWindow: true } => "Enter: Pencereye geç",
            { IsClipboardItem: true } => "Enter: Panoya kopyala  ·  Ctrl+Shift+C: Kopyala",
            { IsSnippet: true } => "Enter: Parçacığı kopyala  ·  Ctrl+Shift+C: Kopyala",
            { IsSettingsItem: true } => "Enter: Ayarı aç",
            { IsApp: true } when item.AppParsingName?.StartsWith("shell:", StringComparison.OrdinalIgnoreCase) ?? false
                => "Enter: Uygulamayı aç",
            { IsFolder: true } => "Enter: Klasörü aç  ·  Ctrl+Enter: Konumda göster  ·  Ctrl+Shift+C: Yolu kopyala",
            _ => "Enter: Aç  ·  Ctrl+Enter: Klasörde göster  ·  Ctrl+Shift+C: Yolu kopyala"
        };

        ActionFooter.Visibility = Visibility.Visible;
    }

    // =====================================================================
    //  Acma
    // =====================================================================

    private void ResultsList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (!_settings.OpenOnSingleClick) OpenSelected(false);
    }

    private void ResultsList_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject source ||
            ResultsList.ContainerFromElement(source) is not ListBoxItem container)
            return;

        ResultsList.SelectedItem = container.DataContext;

        if (_settings.OpenOnSingleClick)
        {
            OpenSelected(false);
            e.Handled = true;
        }
    }

    private void OpenSelected(bool revealInExplorer)
    {
        if (ResultsList.SelectedItem is not SearchResultItem item)
            return;

        try
        {
            if (item.IsCalculation)
            {
                CopyCalculation(item);
                return;
            }

            if (item.IsWebAction)
            {
                UnelevatedLauncher.OpenFileOrApp(item.WebUrl!);
                HideLauncher();
                return;
            }

            if (item.IsSystemCommand)
            {
                if (QuickActionsService.ExecuteSystemCommand(item.SystemCommandId!, out string? msg))
                    HideLauncher();
                else if (!string.IsNullOrEmpty(msg))
                    SetStatus(msg);
                return;
            }

            if (item.IsWindow)
            {
                WindowSwitcherService.ActivateWindow(item.WindowHandle);
                HideLauncher();
                return;
            }

            if (item.IsClipboardItem)
            {
                if (!string.IsNullOrEmpty(item.ClipboardText))
                    Clipboard.SetText(item.ClipboardText);
                HideLauncher();
                return;
            }

            if (item.IsSnippet)
            {
                if (!string.IsNullOrEmpty(item.SnippetText))
                    Clipboard.SetText(item.SnippetText);
                HideLauncher();
                return;
            }

            if (item.IsSettingsItem)
            {
                if (!string.IsNullOrEmpty(item.SettingsUri))
                    UnelevatedLauncher.OpenFileOrApp(item.SettingsUri);
                HideLauncher();
                return;
            }

            if (item.IsApp)
            {
                if (revealInExplorer && item.AppParsingName!.StartsWith("shell:", StringComparison.OrdinalIgnoreCase))
                {
                    SetStatus("Store uygulamaları Explorer'da gösterilemez.");
                    return;
                }

                LaunchApp(item, revealInExplorer);
            }
            else if (revealInExplorer)
            {
                // Explorer'i ac ve ogeyi secili getir.
                UnelevatedLauncher.RevealInExplorer(item.FullPath);
            }
            else if (item.IsFolder || Directory.Exists(item.FullPath))
            {
                UnelevatedLauncher.OpenFolder(item.FullPath);
            }
            else
            {
                // Varsayilan uygulama ile ac (ShellExecute).
                UnelevatedLauncher.OpenFileOrApp(item.FullPath);
            }

            UsageTracker.Instance.RecordUse(item.IsApp ? item.AppParsingName! : item.FullPath);
            HideLauncher();
        }
        catch (Exception ex)
        {
            SetStatus("Açılamadı: " + ex.Message);
        }
    }

    /// <summary>
    /// Hesap sonucunu panoya kopyalar ve kisa bir onay gosterir.
    /// Pencere acik kalir; kullanici ustune yazip yeni hesap yapabilir.
    /// </summary>
    private void CopyCalculation(SearchResultItem item)
    {
        try
        {
            // Pano baska bir uygulama tarafindan kilitlenmis olabilir; WPF'in
            // yeniden denemeli surumu bunu kendisi yonetir.
            Clipboard.SetDataObject(item.CalculationCopyText!, copy: true);
            SetStatus($"Kopyalandı: {item.FileName}");
        }
        catch (Exception ex)
        {
            SetStatus("Panoya kopyalanamadı: " + ex.Message);
        }
    }

    /// <summary>
    /// Uygulamayi baslatir.
    /// Store/UWP girisleri dosya olmadigi icin kabuk uzerinden acilir:
    /// explorer.exe shell:AppsFolder\&lt;AppUserModelID&gt;
    /// </summary>
    private static void LaunchApp(SearchResultItem item, bool revealInExplorer)
    {
        string parsingName = item.AppParsingName!;
        bool isShellItem = parsingName.StartsWith("shell:", StringComparison.OrdinalIgnoreCase);

        if (revealInExplorer)
        {
            if (!isShellItem)
                UnelevatedLauncher.RevealInExplorer(item.FullPath);
            return;
        }

        if (isShellItem)
        {
            UnelevatedLauncher.OpenShellItem(parsingName);
            return;
        }

        // Gercek dosya yolu olan kisayol/uygulama: varsayilan kabuk eylemi.
        UnelevatedLauncher.OpenFileOrApp(parsingName);
    }

    // =====================================================================
    //  Baglam menusu ve hizli eylemler
    // =====================================================================

    private void CopySelectedPath()
    {
        if (ResultsList.SelectedItem is not SearchResultItem item)
            return;

        string? value = item.IsCalculation
            ? item.CalculationCopyText
            : item.IsClipboardItem
                ? item.ClipboardText
                : item.IsSnippet
                    ? item.SnippetText
                    : item.IsSettingsItem
                        ? item.SettingsUri
                        : !string.IsNullOrEmpty(item.FullPath) ? item.FullPath : item.WebUrl;

        if (string.IsNullOrEmpty(value))
            return;

        try
        {
            Clipboard.SetDataObject(value, copy: true);
            SetStatus($"Yol kopyalandı: {value}");
        }
        catch (Exception ex)
        {
            SetStatus("Panoya kopyalanamadı: " + ex.Message);
        }
    }

    private void ResultsList_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source &&
            ResultsList.ContainerFromElement(source) is ListBoxItem container)
        {
            ResultsList.SelectedItem = container.DataContext;
        }
        else if (e.CursorLeft >= 0)
        {
            e.Handled = true;
            return;
        }

        if (ResultsList.SelectedItem is not SearchResultItem item)
        {
            e.Handled = true;
            return;
        }

        bool isFileOrFolder = !item.HasActionGlyph
            && !item.HasColorPreview
            && !item.IsCalculation
            && !item.IsWebAction
            && !item.IsSystemCommand
            && !item.IsApp
            && !item.IsWindow
            && !item.IsClipboardItem
            && !item.IsSnippet
            && !item.IsSettingsItem;
        bool isFile = isFileOrFolder && !item.IsFolder;
        bool isNonShellApp = item.IsApp && !(item.AppParsingName?.StartsWith("shell:", StringComparison.OrdinalIgnoreCase) ?? false);
        bool canRunAsAdmin = isFile || isNonShellApp;
        bool canRevealOrProps = isFileOrFolder || isNonShellApp;

        MenuRunAsAdmin.Visibility = canRunAsAdmin ? Visibility.Visible : Visibility.Collapsed;
        MenuRunAsAdmin.IsEnabled = canRunAsAdmin;

        MenuReveal.Visibility = canRevealOrProps ? Visibility.Visible : Visibility.Collapsed;
        MenuReveal.IsEnabled = canRevealOrProps;

        MenuProperties.Visibility = canRevealOrProps ? Visibility.Visible : Visibility.Collapsed;
        MenuProperties.IsEnabled = canRevealOrProps;

        MenuTerminal.Visibility = isFileOrFolder ? Visibility.Visible : Visibility.Collapsed;
        MenuTerminal.IsEnabled = isFileOrFolder;

        bool canPin = !item.IsCalculation
            && !item.IsWebAction
            && !item.IsSystemCommand
            && !item.HasColorPreview
            && !item.IsWindow
            && !item.IsSnippet
            && !item.IsSettingsItem;
        MenuTogglePin.Visibility = canPin ? Visibility.Visible : Visibility.Collapsed;
        MenuTogglePin.IsEnabled = canPin;

        MenuDeleteClipboard.Visibility = item.IsClipboardItem ? Visibility.Visible : Visibility.Collapsed;
        MenuDeleteClipboard.IsEnabled = item.IsClipboardItem;

        MenuCopyPath.Visibility = Visibility.Visible;
        MenuCopyPath.IsEnabled = true;
    }

    private void MenuTogglePin_Click(object sender, RoutedEventArgs e)
    {
        if (ResultsList.SelectedItem is not SearchResultItem item)
            return;

        if (item.IsClipboardItem)
        {
            ClipboardHistoryService.Instance.TogglePin(item.FullPath);
            SetStatus(item.IsPinned ? "Pano sabitlemesi kaldırıldı." : "Pano kaydı sabitlendi.");
        }
        else
        {
            string key = item.IsApp ? item.AppParsingName! : item.FullPath;
            if (string.IsNullOrWhiteSpace(key))
                return;

            bool pinned = UsageTracker.Instance.TogglePin(key, item.FileName, item.IsApp, item.IsFolder);
            SetStatus(pinned ? $"Sabitlendi: {item.FileName}" : $"Sabitleme kaldırıldı: {item.FileName}");
        }

        if (string.IsNullOrWhiteSpace(SearchBox.Text))
            _ = RunSearchAsync(string.Empty);
        else
            _ = RunSearchAsync(SearchBox.Text);
    }

    private void MenuDeleteClipboard_Click(object sender, RoutedEventArgs e)
    {
        if (ResultsList.SelectedItem is not SearchResultItem item || !item.IsClipboardItem)
            return;

        ClipboardHistoryService.Instance.Delete(item.FullPath);
        SetStatus("Pano kaydı silindi.");

        if (string.IsNullOrWhiteSpace(SearchBox.Text))
            _ = RunSearchAsync(string.Empty);
        else
            _ = RunSearchAsync(SearchBox.Text);
    }

    private void MenuOpen_Click(object sender, RoutedEventArgs e) => OpenSelected(false);

    private void MenuRunAsAdmin_Click(object sender, RoutedEventArgs e)
    {
        if (ResultsList.SelectedItem is not SearchResultItem item)
            return;

        string target = item.IsApp ? item.AppParsingName! : item.FullPath;
        try
        {
            UnelevatedLauncher.RunAsAdmin(target);
            UsageTracker.Instance.RecordUse(target);
            HideLauncher();
        }
        catch (Exception ex)
        {
            SetStatus("Yönetici olarak çalıştırılamadı: " + ex.Message);
        }
    }

    private void MenuReveal_Click(object sender, RoutedEventArgs e) => OpenSelected(true);

    private void MenuTerminal_Click(object sender, RoutedEventArgs e)
    {
        if (ResultsList.SelectedItem is not SearchResultItem item)
            return;

        try
        {
            QuickActionsService.OpenInTerminal(item.FullPath, item.IsFolder);
            HideLauncher();
        }
        catch (Exception ex)
        {
            SetStatus("Terminal açılamadı: " + ex.Message);
        }
    }

    private void MenuCopyPath_Click(object sender, RoutedEventArgs e) => CopySelectedPath();

    private void MenuProperties_Click(object sender, RoutedEventArgs e)
    {
        if (ResultsList.SelectedItem is not SearchResultItem item)
            return;

        try
        {
            QuickActionsService.ShowProperties(item.FullPath);
        }
        catch (Exception ex)
        {
            SetStatus("Özellikler açılamadı: " + ex.Message);
        }
    }
}
