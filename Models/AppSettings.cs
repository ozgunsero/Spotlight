using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows.Input;
using Spotlight.Interop;
using Spotlight.Services;

namespace Spotlight.Models;

/// <summary>Tepsi simgesine sol tiklaninca ne olacagi.</summary>
public enum TrayClickAction
{
    AramayiAc,
    AyarlariAc,
    HicbirSey
}

/// <summary>Ayarlar, metin parcaciklari ve sabitlenen ogeler icin yedekleme paketi.</summary>
public sealed record SettingsBackupBundle(
    AppSettings Settings,
    IReadOnlyList<SnippetEntry> Snippets,
    IReadOnlyList<string> PinnedKeys);

/// <summary>
/// Uygulamanin tum ayarlari. Tek bir canli ornek (<see cref="Current"/>) uzerinden
/// kullanilir; her degisiklik PropertyChanged yayar, arayuz ve MainWindow buna
/// abone oldugu icin ayarlar aninda uygulanir.
///
/// Dosya: %APPDATA%\Spotlight\settings.json
/// </summary>
public sealed class AppSettings : INotifyPropertyChanged
{
    // =====================================================================
    //  Gorunum
    // =====================================================================

    private AppTheme _theme = AppTheme.Gece;
    public AppTheme Theme { get => _theme; set => Set(ref _theme, value); }

    private BackdropStyle _backdrop = BackdropStyle.Acrylic;
    /// <summary>Acrylic: arkasi bulanik. Duz: bulaniksiz. (Eski "Otomatik" degeri bulanik sayilir.)</summary>
    public BackdropStyle Backdrop
    {
        get => _backdrop;
        set => Set(ref _backdrop, value == BackdropStyle.Otomatik ? BackdropStyle.Acrylic : value);
    }

    private int _transparency = 15;
    /// <summary>
    /// Arama penceresinin zemin saydamligi, yuzde: 0 = tamamen opak, 90 = neredeyse
    /// gorunmez. Uygulamanin kendi alfa kanaliyla uygulanir; Windows'un
    /// "Saydamlik efektleri" ayarindan bagimsizdir. Metin ve simgeler opak kalir.
    /// </summary>
    public int Transparency { get => _transparency; set => Set(ref _transparency, (int)Clamp(value, 0, 90)); }

    private double _windowWidth = 720;
    public double WindowWidth { get => _windowWidth; set => Set(ref _windowWidth, Clamp(value, 420, 1200)); }

    private double _topRatio = 0.20;
    public double TopRatio { get => _topRatio; set => Set(ref _topRatio, Clamp(value, 0.02, 0.60)); }

    private double _listMaxHeight = 432;
    public double ListMaxHeight { get => _listMaxHeight; set => Set(ref _listMaxHeight, Clamp(value, 120, 900)); }

    private double _cornerRadius = 16;
    public double CornerRadius { get => _cornerRadius; set => Set(ref _cornerRadius, Clamp(value, 0, 28)); }

    private double _searchFontSize = 26;
    public double SearchFontSize { get => _searchFontSize; set => Set(ref _searchFontSize, Clamp(value, 14, 42)); }

    private double _resultFontSize = 15;
    public double ResultFontSize { get => _resultFontSize; set => Set(ref _resultFontSize, Clamp(value, 10, 24)); }

    private double _iconSize = 32;
    public double IconSize { get => _iconSize; set => Set(ref _iconSize, Clamp(value, 16, 48)); }

    private bool _showIcons = true;
    public bool ShowIcons { get => _showIcons; set => Set(ref _showIcons, value); }

    private bool _showPath = true;
    public bool ShowPath { get => _showPath; set => Set(ref _showPath, value); }

    private bool _showMeta = true;
    public bool ShowMeta { get => _showMeta; set => Set(ref _showMeta, value); }

    private bool _showResultCount = true;
    public bool ShowResultCount { get => _showResultCount; set => Set(ref _showResultCount, value); }

    private bool _compactRows;
    public bool CompactRows { get => _compactRows; set => Set(ref _compactRows, value); }

    private bool _showPreviewPane;
    public bool ShowPreviewPane { get => _showPreviewPane; set => Set(ref _showPreviewPane, value); }

    private string _placeholder = "Spotlight Arama";
    public string Placeholder
    {
        get => _placeholder;
        set => Set(ref _placeholder, string.IsNullOrWhiteSpace(value) ? "Ara..." : value);
    }

    // =====================================================================
    //  Arama
    // =====================================================================

    private int _debounceMs = 100;
    public int DebounceMs { get => _debounceMs; set => Set(ref _debounceMs, (int)Clamp(value, 0, 800)); }

    private int _displayLimit = 40;
    public int DisplayLimit { get => _displayLimit; set => Set(ref _displayLimit, (int)Clamp(value, 5, 200)); }

    private int _fetchLimit = 300;
    public int FetchLimit { get => _fetchLimit; set => Set(ref _fetchLimit, (int)Clamp(value, 50, 2000)); }

    private bool _smartRanking = true;
    public bool SmartRanking { get => _smartRanking; set => Set(ref _smartRanking, value); }

    private bool _searchApps = true;
    /// <summary>
    /// Kurulu uygulamalar (Başlat menüsü + Store) görünen adlarıyla aransın mı?
    /// Kapalıyken yalnızca dosya adları aranır.
    /// </summary>
    public bool SearchApps { get => _searchApps; set => Set(ref _searchApps, value); }

    private bool _enableCalculator = true;
    /// <summary>
    /// Sorgu bir matematik ifadesiyse (2+2, 1200*1,18, %18) sonuc listenin
    /// en ustunde gosterilsin mi? Enter sonucu panoya kopyalar.
    /// </summary>
    public bool EnableCalculator { get => _enableCalculator; set => Set(ref _enableCalculator, value); }

    private int _appResultLimit = 6;
    /// <summary>Listenin en üstünde gösterilecek en fazla uygulama sayısı.</summary>
    public int AppResultLimit { get => _appResultLimit; set => Set(ref _appResultLimit, (int)Clamp(value, 0, 20)); }

    private bool _enableFuzzySearch = true;
    /// <summary>Yazım hatalarına karşı bulanık (fuzzy) arama etkin mi?</summary>
    public bool EnableFuzzySearch { get => _enableFuzzySearch; set => Set(ref _enableFuzzySearch, value); }

    private bool _enableWebAndSystemCommands = true;
    /// <summary>Web URL/arama kısayolları ve sistem komutları gösterilsin mi?</summary>
    public bool EnableWebAndSystemCommands { get => _enableWebAndSystemCommands; set => Set(ref _enableWebAndSystemCommands, value); }

    private bool _showFrequentWhenEmpty = true;
    /// <summary>Arama kutusu boşken sabitlenen ve sık kullanılan öğeler gösterilsin mi?</summary>
    public bool ShowFrequentWhenEmpty { get => _showFrequentWhenEmpty; set => Set(ref _showFrequentWhenEmpty, value); }

    private string _customWebShortcuts =
        "g=https://www.google.com/search?q={q}\nyt=https://www.youtube.com/results?search_query={q}\ngh=https://github.com/search?q={q}\ntr=https://translate.google.com/?sl=auto&tl=tr&text={q}";
    /// <summary>Özel web arama kısayolları (her satırda önek=şablon).</summary>
    public string CustomWebShortcuts { get => _customWebShortcuts; set => Set(ref _customWebShortcuts, value ?? ""); }

    // =====================================================================
    //  Kisayol
    // =====================================================================

    private HotKeyModifiers _hotKeyModifiers = HotKeyModifiers.Alt;
    public HotKeyModifiers HotKeyModifiers { get => _hotKeyModifiers; set => Set(ref _hotKeyModifiers, value); }

    private Key _hotKeyKey = Key.Space;
    public Key HotKeyKey { get => _hotKeyKey; set => Set(ref _hotKeyKey, value); }

    [JsonIgnore]
    public string HotKeyDisplay => HotKeyText.Format(HotKeyModifiers, HotKeyKey);

    // =====================================================================
    //  Genel
    // =====================================================================

    private bool _startWithWindows;
    public bool StartWithWindows { get => _startWithWindows; set => Set(ref _startWithWindows, value); }

    private bool _hideOnDeactivate = true;
    public bool HideOnDeactivate { get => _hideOnDeactivate; set => Set(ref _hideOnDeactivate, value); }

    private bool _clearQueryOnHide = true;
    public bool ClearQueryOnHide { get => _clearQueryOnHide; set => Set(ref _clearQueryOnHide, value); }

    private bool _selectFirstResult = true;
    public bool SelectFirstResult { get => _selectFirstResult; set => Set(ref _selectFirstResult, value); }

    private bool _openOnSingleClick = true;
    public bool OpenOnSingleClick { get => _openOnSingleClick; set => Set(ref _openOnSingleClick, value); }

    private TrayClickAction _trayLeftClick = TrayClickAction.AramayiAc;
    public TrayClickAction TrayLeftClick { get => _trayLeftClick; set => Set(ref _trayLeftClick, value); }

    // =====================================================================
    //  Dosya indeksi
    // =====================================================================

    private bool _autoBuildIndex = true;
    /// <summary>Uygulama acilirken dosya indeksi arka planda kurulsun mu?</summary>
    public bool AutoBuildIndex { get => _autoBuildIndex; set => Set(ref _autoBuildIndex, value); }

    private string _indexDrives = "";
    /// <summary>Indekslenecek surucu harfleri, virgulle: "C,D". Bos = tum birimler (NTFS, exFAT, FAT32...).</summary>
    public string IndexDrives { get => _indexDrives; set => Set(ref _indexDrives, value ?? ""); }

    private string _excludedPaths = "";
    /// <summary>Indeksten veya aramadan dislanacak yollar (noktali virgul veya satir ayiricili).</summary>
    public string ExcludedPaths { get => _excludedPaths; set => Set(ref _excludedPaths, value ?? ""); }

    private bool _enableIndexDiskCache = true;
    /// <summary>Dosya indeksi disk onbellegi kullanilsin mi?</summary>
    public bool EnableIndexDiskCache { get => _enableIndexDiskCache; set => Set(ref _enableIndexDiskCache, value); }

    private bool _preferIndexService = true;
    /// <summary>Kullanılabiliyorsa arka plan indeksleme hizmetini tercih et.</summary>
    public bool PreferIndexService { get => _preferIndexService; set => Set(ref _preferIndexService, value); }

    // =====================================================================
    //  v1.1 Ozellikleri
    // =====================================================================

    private AppLanguage _language = AppLanguage.Tr;
    public AppLanguage Language { get => _language; set => Set(ref _language, value); }

    private bool _enableClipboardHistory = true;
    public bool EnableClipboardHistory { get => _enableClipboardHistory; set => Set(ref _enableClipboardHistory, value); }

    private int _clipboardMaxItems = 50;
    public int ClipboardMaxItems { get => _clipboardMaxItems; set => Set(ref _clipboardMaxItems, (int)Clamp(value, 10, 200)); }

    private bool _enableWindowSwitcher = true;
    public bool EnableWindowSwitcher { get => _enableWindowSwitcher; set => Set(ref _enableWindowSwitcher, value); }

    private bool _enableWindowsSettingsSearch = true;
    public bool EnableWindowsSettingsSearch { get => _enableWindowsSettingsSearch; set => Set(ref _enableWindowsSettingsSearch, value); }

    private bool _enableCurrencyConverter = true;
    public bool EnableCurrencyConverter { get => _enableCurrencyConverter; set => Set(ref _enableCurrencyConverter, value); }

    private bool _enableSnippets = true;
    public bool EnableSnippets { get => _enableSnippets; set => Set(ref _enableSnippets, value); }

    private bool _groupResultsByCategory = true;
    public bool GroupResultsByCategory { get => _groupResultsByCategory; set => Set(ref _groupResultsByCategory, value); }

    private bool _autoCheckUpdates = true;
    public bool AutoCheckUpdates { get => _autoCheckUpdates; set => Set(ref _autoCheckUpdates, value); }

    private string _gitHubRepo = "ozgunsero/Spotlight";
    public string GitHubRepo
    {
        get => _gitHubRepo;
        set => Set(ref _gitHubRepo, string.IsNullOrWhiteSpace(value) ? "ozgunsero/Spotlight" : value.Trim());
    }

    private HotKeyModifiers _clipboardHotKeyModifiers = HotKeyModifiers.Alt | HotKeyModifiers.Shift;
    public HotKeyModifiers ClipboardHotKeyModifiers { get => _clipboardHotKeyModifiers; set => Set(ref _clipboardHotKeyModifiers, value); }

    private Key _clipboardHotKeyKey = Key.V;
    public Key ClipboardHotKeyKey { get => _clipboardHotKeyKey; set => Set(ref _clipboardHotKeyKey, value); }

    // =====================================================================
    //  Kalicilik
    // =====================================================================

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    /// <summary>Bkz. <see cref="AppPaths"/> — %APPDATA%\Spotlight\settings.json</summary>
    [JsonIgnore]
    public static string FilePath => AppPaths.SettingsFile;

    private static readonly Lazy<AppSettings> LazyCurrent = new(Load);

    /// <summary>Uygulamanin canli ayar ornegi (XAML'den x:Static ile baglanir).</summary>
    public static AppSettings Current => LazyCurrent.Value;

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var loaded = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), JsonOptions);
                if (loaded is not null)
                {
                    if (!((loaded.HotKeyModifiers & ~HotKeyModifiers.NoRepeat) != HotKeyModifiers.None && loaded.HotKeyKey != Key.None))
                    {
                        loaded.HotKeyModifiers = HotKeyModifiers.Alt;
                        loaded.HotKeyKey = Key.Space;
                    }

                    return loaded;
                }
            }
        }
        catch
        {
            // Bozuk / okunamayan dosya: varsayilanlarla devam.
        }

        return new AppSettings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            string tempPath = FilePath + ".tmp";
            File.WriteAllText(tempPath, JsonSerializer.Serialize(this, JsonOptions));
            File.Move(tempPath, FilePath, overwrite: true);
        }
        catch
        {
            // Diske yazamadiysak sessizce gec; ayarlar oturum icinde yine gecerli.
        }
    }

    /// <summary>Tum degerleri fabrika ayarlarina dondurur (ornek degismez, olaylar yayilir).</summary>
    public void ResetToDefaults() => ApplyFrom(new AppSettings());

    /// <summary>Verilen ayar nesnesindeki tum degerleri ozellik atayicilari uzerinden kopyalar.</summary>
    public void ApplyFrom(AppSettings source)
    {
        ArgumentNullException.ThrowIfNull(source);

        Theme = source.Theme;
        Backdrop = source.Backdrop;
        Transparency = source.Transparency;
        WindowWidth = source.WindowWidth;
        TopRatio = source.TopRatio;
        ListMaxHeight = source.ListMaxHeight;
        CornerRadius = source.CornerRadius;
        SearchFontSize = source.SearchFontSize;
        ResultFontSize = source.ResultFontSize;
        IconSize = source.IconSize;
        ShowIcons = source.ShowIcons;
        ShowPath = source.ShowPath;
        ShowMeta = source.ShowMeta;
        ShowResultCount = source.ShowResultCount;
        CompactRows = source.CompactRows;
        ShowPreviewPane = source.ShowPreviewPane;
        Placeholder = source.Placeholder;

        DebounceMs = source.DebounceMs;
        DisplayLimit = source.DisplayLimit;
        FetchLimit = source.FetchLimit;
        SmartRanking = source.SmartRanking;
        SearchApps = source.SearchApps;
        EnableCalculator = source.EnableCalculator;
        AppResultLimit = source.AppResultLimit;
        EnableFuzzySearch = source.EnableFuzzySearch;
        EnableWebAndSystemCommands = source.EnableWebAndSystemCommands;
        ShowFrequentWhenEmpty = source.ShowFrequentWhenEmpty;
        CustomWebShortcuts = source.CustomWebShortcuts;

        HotKeyModifiers = source.HotKeyModifiers;
        HotKeyKey = source.HotKeyKey;

        StartWithWindows = source.StartWithWindows;
        HideOnDeactivate = source.HideOnDeactivate;
        ClearQueryOnHide = source.ClearQueryOnHide;
        SelectFirstResult = source.SelectFirstResult;
        OpenOnSingleClick = source.OpenOnSingleClick;
        TrayLeftClick = source.TrayLeftClick;

        AutoBuildIndex = source.AutoBuildIndex;
        IndexDrives = source.IndexDrives;
        ExcludedPaths = source.ExcludedPaths;
        EnableIndexDiskCache = source.EnableIndexDiskCache;
        PreferIndexService = source.PreferIndexService;

        Language = source.Language;
        EnableClipboardHistory = source.EnableClipboardHistory;
        ClipboardMaxItems = source.ClipboardMaxItems;
        EnableWindowSwitcher = source.EnableWindowSwitcher;
        EnableWindowsSettingsSearch = source.EnableWindowsSettingsSearch;
        EnableCurrencyConverter = source.EnableCurrencyConverter;
        EnableSnippets = source.EnableSnippets;
        GroupResultsByCategory = source.GroupResultsByCategory;
        AutoCheckUpdates = source.AutoCheckUpdates;
        GitHubRepo = source.GitHubRepo;
        ClipboardHotKeyModifiers = source.ClipboardHotKeyModifiers;
        ClipboardHotKeyKey = source.ClipboardHotKeyKey;
    }

    /// <summary>Ayarlari, metin parcaciklarini ve sabitlenen ogeleri JSON paketine aktarir.</summary>
    public string ExportBundleJson(IReadOnlyList<SnippetEntry> snippets, IReadOnlyList<string> pinnedKeys)
    {
        var bundle = new SettingsBackupBundle(
            this,
            snippets ?? Array.Empty<SnippetEntry>(),
            pinnedKeys ?? Array.Empty<string>());

        return JsonSerializer.Serialize(bundle, JsonOptions);
    }

    /// <summary>JSON yedekleme paketini ayristirir; gecersizse null dondurur.</summary>
    public static SettingsBackupBundle? ImportBundleJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;

        try
        {
            var bundle = JsonSerializer.Deserialize<SettingsBackupBundle>(json, JsonOptions);
            if (bundle?.Settings is null)
                return null;

            return new SettingsBackupBundle(
                bundle.Settings,
                bundle.Snippets ?? Array.Empty<SnippetEntry>(),
                bundle.PinnedKeys ?? Array.Empty<string>());
        }
        catch
        {
            return null;
        }
    }

    // =====================================================================
    //  INotifyPropertyChanged
    // =====================================================================

    public event PropertyChangedEventHandler? PropertyChanged;

    private void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;

        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

        if (name is nameof(HotKeyModifiers) or nameof(HotKeyKey))
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HotKeyDisplay)));
    }

    private static double Clamp(double value, double min, double max) => Math.Clamp(value, min, max);
}

/// <summary>Kisayol kombinasyonunu okunabilir metne cevirir.</summary>
public static class HotKeyText
{
    public static string Format(HotKeyModifiers modifiers, Key key)
    {
        var parts = new List<string>(4);

        if (modifiers.HasFlag(HotKeyModifiers.Control)) parts.Add("Ctrl");
        if (modifiers.HasFlag(HotKeyModifiers.Alt)) parts.Add("Alt");
        if (modifiers.HasFlag(HotKeyModifiers.Shift)) parts.Add("Shift");
        if (modifiers.HasFlag(HotKeyModifiers.Win)) parts.Add("Win");

        parts.Add(key switch
        {
            Key.Space => "Space",
            Key.Return => "Enter",
            Key.Oem3 => "`",
            Key.OemPeriod => ".",
            Key.OemComma => ",",
            _ => key.ToString()
        });

        return string.Join(" + ", parts);
    }
}
