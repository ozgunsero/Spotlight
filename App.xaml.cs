using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using Spotlight.Interop;
using Spotlight.Models;
using Spotlight.Services;
using Spotlight.Services.Apps;
using Spotlight.Services.Indexing;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace Spotlight;

public partial class App : Application
{
    private const string MutexName = "Spotlight.Launcher.SingleInstance";
    private const string ActivateEventName = "Spotlight.Launcher.ActivateEvent";
    private const string IconResourcePath = "Resources/spotlight.ico";

    private Mutex? _instanceMutex;
    private EventWaitHandle? _activateEvent;
    private ManualResetEventSlim? _shutdownSignal;
    private Thread? _activateListenerThread;
    private Forms.NotifyIcon? _trayIcon;
    private Drawing.Icon? _ownedTrayIcon;
    private Drawing.Font? _menuFont;
    private Drawing.Font? _menuBoldFont;
    private MainWindow? _window;
    private HotKeyManager? _clipboardHotKey;
    private Window? _clipboardHotKeyHost;

    private void OnStartup(object sender, StartupEventArgs e)
    {
        // ---- Tek ornek (single instance) ----
        _instanceMutex = new Mutex(initiallyOwned: true, MutexName, out bool isFirstInstance);
        if (!isFirstInstance)
        {
            try
            {
                using var existing = EventWaitHandle.OpenExisting(ActivateEventName);
                existing.Set();
                Shutdown();
                return;
            }
            catch
            {
                MessageBox.Show("Spotlight zaten çalışıyor. Sistem tepsisine bakın veya kısayola basın.",
                    "Spotlight", MessageBoxButton.OK, MessageBoxImage.Information);
                Shutdown();
                return;
            }
        }

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
        SessionEnding += OnSessionEnding;

        // Ayar/onbellek klasorleri ilk calistirmada burada olusur.
        AppPaths.EnsureCreated();

        LocalizationManager.Apply(AppSettings.Current.Language);

        // Kurulu uygulamalar (Baslat menusu + Store) once onbellekten, sonra tazelenir.
        AppCatalog.Instance.LoadFromCacheThenRefresh();

        // ---- Pencere: olustur ama gosterme ----
        // EnsureHandle(), pencereyi ekranda gostermeden HWND olusturur; global
        // kisayolun kaydi ve OnSourceInitialized bu sayede simdi calisir.
        _window = new MainWindow();
        _window.EnsureInitialized();
        RegisterClipboardHotKey();

        // Ilk gosterimin maliyetini simdi, bosta kalinca ode.
        Dispatcher.BeginInvoke(new Action(_window.WarmUp),
            System.Windows.Threading.DispatcherPriority.ApplicationIdle);

        BuildTrayIcon();

        // Tema degisince tepsi menusu de yeni renklere boyansin.
        ThemeManager.ThemeChanged += (_, _) => RebuildTrayMenu();
        ThemeManager.StartSystemThemeWatch(() => AppSettings.Current);
        AppSettings.Current.PropertyChanged += OnSettingsPropertyChanged;

        _activateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateEventName);
        _shutdownSignal = new ManualResetEventSlim(false);
        _activateListenerThread = new Thread(ListenForActivation)
        {
            Name = "SpotlightActivateListener",
            IsBackground = true
        };
        _activateListenerThread.Start();

        StartIndexBuild();
        ScheduleAutoUpdateCheck();
    }

    private void RegisterClipboardHotKey()
    {
        try
        {
            HotKeyModifiers mods = AppSettings.Current.ClipboardHotKeyModifiers;
            Key key = AppSettings.Current.ClipboardHotKeyKey;
            if ((mods & ~HotKeyModifiers.NoRepeat) == HotKeyModifiers.None || key == Key.None)
                return;

            _clipboardHotKeyHost = new Window
            {
                Width = 0,
                Height = 0,
                WindowStyle = WindowStyle.None,
                ShowInTaskbar = false,
                ShowActivated = false,
                Visibility = Visibility.Hidden
            };
            new WindowInteropHelper(_clipboardHotKeyHost).EnsureHandle();

            var manager = new HotKeyManager();
            if (manager.Register(_clipboardHotKeyHost, mods, key))
            {
                manager.HotKeyPressed += (_, _) => _window?.OpenWithQuery("cb ");
                _clipboardHotKey = manager;
            }
            else
            {
                manager.Dispose();
                _clipboardHotKeyHost.Close();
                _clipboardHotKeyHost = null;
            }
        }
        catch
        {
            // Ikincil kisayol baska bir uygulama tarafindan tutuluyorsa sessizce gec.
        }
    }

    private void DisposeClipboardHotKey()
    {
        _clipboardHotKey?.Dispose();
        _clipboardHotKey = null;
        _clipboardHotKeyHost?.Close();
        _clipboardHotKeyHost = null;
    }

    private void ScheduleAutoUpdateCheck()
    {
        if (!AppSettings.Current.AutoCheckUpdates)
            return;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(4)).ConfigureAwait(false);
                UpdateCheckResult result = await UpdateService
                    .CheckForUpdatesAsync(AppSettings.Current.GitHubRepo, CancellationToken.None)
                    .ConfigureAwait(false);

                if (result.IsUpdateAvailable)
                {
                    string title = LocalizationManager.Get("Str_UpdateAvailable", "Yeni sürüm mevcut");
                    string message = $"Spotlight v{result.LatestVersion} hazır (mevcut: v{result.CurrentVersion}).";
                    _ = Dispatcher.BeginInvoke(() =>
                    {
                        _trayIcon?.ShowBalloonTip(4000, title, message, Forms.ToolTipIcon.Info);
                    });
                }
            }
            catch
            {
                // Arka plan guncelleme denetimi sessizce basarisiz olabilir.
            }
        });
    }

    private void ListenForActivation()
    {
        EventWaitHandle? activateEvent = _activateEvent;
        ManualResetEventSlim? shutdownSignal = _shutdownSignal;
        if (activateEvent is null || shutdownSignal is null) return;

        WaitHandle[] handles = [activateEvent, shutdownSignal.WaitHandle];

        try
        {
            while (true)
            {
                int index = WaitHandle.WaitAny(handles);
                if (index == 0)
                {
                    Dispatcher.BeginInvoke(() => _window?.ShowLauncher());
                }
                else
                {
                    break;
                }
            }
        }
        catch (ObjectDisposedException)
        {
            // Kapanis sirasinda wait handle kapatildi.
        }
    }

    private void OnSettingsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AppSettings.HotKeyDisplay))
            RebuildTrayMenu();
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        LogCrash("Dispatcher", e.Exception);
        TrySaveSettings();
    }

    private void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        LogCrash("AppDomain", e.ExceptionObject as Exception);
        TrySaveSettings();
    }

    private void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        e.SetObserved();
        LogCrash("TaskScheduler", e.Exception);
    }

    /// <summary>
    /// Guncelleme kurulumu baslatildiktan sonra uygulamayi tamamen kapatir ki
    /// kurulum Spotlight.exe ve dosyalarinin uzerine yazabilsin.
    /// </summary>
    internal void ExitForUpdate()
    {
        // Normal kapanis bir sebeple takilirsa (on plan thread'i vb.) surec yine
        // de birkac saniye icinde sonlanir; kurulum kilitli dosyada beklemez.
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            Environment.Exit(0);
        });

        if (_window is not null)
            _window.ShutdownForReal();
        else
            Shutdown();
    }

    private void OnSessionEnding(object sender, SessionEndingCancelEventArgs e)
    {
        LocalIndexService.Instance.SaveCacheIfDirty();
        ClipboardHistoryService.Instance.Detach();
        DisposeClipboardHotKey();
        _window?.ShutdownForReal();
    }

    private static void LogCrash(string source, Exception? ex)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.CacheDirectory);
            string path = Path.Combine(AppPaths.CacheDirectory, "crash.log");
            string entry = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [{source}] {ex}{Environment.NewLine}{Environment.NewLine}";
            File.AppendAllText(path, entry);
        }
        catch
        {
            // Gunluk yazilamasa da kapanis/hata akisi bozulmasin.
        }
    }

    private static void TrySaveSettings()
    {
        try
        {
            AppSettings.Current.Save();
        }
        catch
        {
            // Ikincil istisna firlatma.
        }
    }

    /// <summary>
    /// Dosya indeksini arka planda kurar; ham disk okumasi icin yonetici hakki gerekir.
    /// </summary>
    private static void StartIndexBuild(bool force = false)
    {
        if (!force && !AppSettings.Current.AutoBuildIndex) return;

        if (!ElevationService.IsElevated)
        {
            _ = Task.Run(() => LocalIndexService.Instance.BuildFallbackAsync());
            return;
        }

        IReadOnlyList<char> drives = ParseDrives(AppSettings.Current.IndexDrives);

        if (!force && AppSettings.Current.EnableIndexDiskCache)
            _ = Task.Run(() => LocalIndexService.Instance.TryLoadFromCache(drives) ? Task.CompletedTask : LocalIndexService.Instance.BuildAsync(drives));
        else
            _ = Task.Run(() => LocalIndexService.Instance.BuildAsync(drives));
    }

    private static IReadOnlyList<char> ParseDrives(string setting)
    {
        var chosen = setting
            .Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(part => part.Trim())
            .Where(part => part.Length > 0)
            .Select(part => char.ToUpperInvariant(part[0]))
            .ToList();

        return chosen.Count > 0 ? chosen : LocalIndexService.DetectIndexableDrives();
    }

    // =====================================================================
    //  Sistem tepsisi
    // =====================================================================

    private void BuildTrayIcon()
    {
        (Drawing.Icon icon, bool owned) = LoadTrayIcon();
        _ownedTrayIcon = owned ? icon : null;

        _trayIcon = new Forms.NotifyIcon
        {
            Icon = icon,
            Text = "Spotlight",
            Visible = true
        };

        _trayIcon.MouseClick += (_, args) =>
        {
            if (args.Button != Forms.MouseButtons.Left) return;

            switch (AppSettings.Current.TrayLeftClick)
            {
                case TrayClickAction.AramayiAc:
                    _window?.Toggle();
                    break;
                case TrayClickAction.AyarlariAc:
                    OpenSettings();
                    break;
            }
        };

        RebuildTrayMenu();
    }

    /// <summary>
    /// Tepsi sag tik menusunu aktif temanin renkleriyle ve simgelerle yeniden kurar.
    /// Ayarlar penceresine YALNIZCA buradan erisilir.
    /// </summary>
    private void RebuildTrayMenu()
    {
        if (_trayIcon is null) return;

        var theme = ThemeManager.Current;
        Drawing.Color text = Drawing.Color.FromArgb(
            theme.IsDark ? 240 : 24, theme.IsDark ? 240 : 24, theme.IsDark ? 245 : 28);
        Drawing.Color accent = Drawing.Color.FromArgb(theme.Accent.R, theme.Accent.G, theme.Accent.B);

        var old = _trayIcon.ContextMenuStrip;
        int iconSize = MenuIcons.GetMenuIconSize();

        var menu = new Forms.ContextMenuStrip
        {
            RenderMode = Forms.ToolStripRenderMode.Professional,
            Renderer = new Forms.ToolStripProfessionalRenderer(new TrayMenuColorTable(theme)),
            BackColor = Drawing.Color.FromArgb(theme.OpaqueSurface.R, theme.OpaqueSurface.G, theme.OpaqueSurface.B),
            ForeColor = text,
            ShowImageMargin = true,
            ImageScalingSize = new Drawing.Size(iconSize, iconSize),
            Font = _menuFont ??= new Drawing.Font("Segoe UI", 9f)
        };

        var open = Item("Aramayı aç", MenuIcons.Get(MenuIcons.Search, accent, iconSize), text,
            (_, _) => _window?.ShowLauncher());
        open.ShortcutKeyDisplayString = AppSettings.Current.HotKeyDisplay;
        open.ShowShortcutKeys = true;
        open.Font = _menuBoldFont ??= new Drawing.Font("Segoe UI", 9f, Drawing.FontStyle.Bold);
        menu.Items.Add(open);

        menu.Items.Add(Item("Ayarlar…",
            MenuIcons.Get(MenuIcons.Settings, accent, iconSize), text, (_, _) => OpenSettings()));

        menu.Items.Add(new Forms.ToolStripSeparator());

        menu.Items.Add(Item("İndeksi yeniden kur",
            MenuIcons.Get(MenuIcons.Bolt, accent, iconSize), text, (_, _) => RebuildIndex()));

        menu.Items.Add(Item("Durum",
            MenuIcons.Get(MenuIcons.Info, accent, iconSize), text, (_, _) => ShowStatus()));

        menu.Items.Add(new Forms.ToolStripSeparator());

        menu.Items.Add(Item("Çıkış",
            MenuIcons.Get(MenuIcons.Power, accent, iconSize), text, (_, _) => _window?.ShutdownForReal()));

        _trayIcon.ContextMenuStrip = menu;
        _trayIcon.Text = "Spotlight  —  " + AppSettings.Current.HotKeyDisplay;

        old?.Dispose();
        MenuIcons.PruneExcept(accent);
    }

    private static Forms.ToolStripMenuItem Item(string text, Drawing.Image icon,
        Drawing.Color foreColor, EventHandler onClick)
    {
        var item = new Forms.ToolStripMenuItem(text, icon, onClick)
        {
            ForeColor = foreColor,
            ImageScaling = Forms.ToolStripItemImageScaling.None,
            Padding = new Forms.Padding(2, 3, 2, 3)
        };
        return item;
    }

    /// <summary>
    /// Tepsi simgesini gomulu .ico kaynagindan, sistemin kucuk simge boyutunda yukler.
    /// (ExtractAssociatedIcon her zaman 32x32 dondurur ve tepside bulanik gorunur.)
    /// </summary>
    private static (Drawing.Icon Icon, bool Owned) LoadTrayIcon()
    {
        try
        {
            var uri = new Uri("pack://application:,,,/" + IconResourcePath, UriKind.Absolute);
            using Stream stream = GetResourceStream(uri).Stream;
            return (new Drawing.Icon(stream, Forms.SystemInformation.SmallIconSize), true);
        }
        catch
        {
            return (Drawing.SystemIcons.Application, false);
        }
    }

    // =====================================================================
    //  Menu eylemleri
    // =====================================================================

    private void OpenSettings()
    {
        if (_window is null) return;
        SettingsWindow.ShowSingleton(_window);
    }

    /// <summary>Dosya indeksini bastan kurar (tepsi menusunden).</summary>
    private static void RebuildIndex()
    {
        if (!ElevationService.IsElevated)
        {
            _ = Task.Run(() => LocalIndexService.Instance.BuildFallbackAsync());
            MessageBox.Show(
                "Yönetici hakkı olmadığı için yalnızca kullanıcı klasörleri yenileniyor.\n\n" +
                "Tam disk NTFS indeksi için Ayarlar > Yönetici & İndeks bölümünden yönetici olarak yeniden başlatabilirsiniz.",
                "Spotlight", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        StartIndexBuild(force: true);
    }

    /// <summary>
    /// Arama durumunu ozetler: dosya indeksi ve uygulama listesi.
    /// </summary>
    private static void ShowStatus()
    {
        LocalIndexService index = LocalIndexService.Instance;
        AppCatalog catalog = AppCatalog.Instance;

        string message =
            "Dosya indeksi: " + index.StatusText + "\n" +
            "Uygulamalar: " + catalog.StatusText;

        bool ready = index.IsReady;

        if (!ready)
            message += "\n\nDosya araması şu an yapılamıyor. Tepsi menüsünden \"İndeksi yeniden kur\" deneyin.";

        MessageBox.Show(message, "Spotlight", MessageBoxButton.OK,
            ready ? MessageBoxImage.Information : MessageBoxImage.Warning);
    }

    private void OnExit(object sender, ExitEventArgs e)
    {
        DispatcherUnhandledException -= OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException -= OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException -= OnUnobservedTaskException;
        SessionEnding -= OnSessionEnding;
        AppSettings.Current.PropertyChanged -= OnSettingsPropertyChanged;
        ThemeManager.StopSystemThemeWatch();

        _shutdownSignal?.Set();
        _activateListenerThread?.Join(500);
        _activateListenerThread = null;
        _activateEvent?.Dispose();
        _activateEvent = null;
        _shutdownSignal?.Dispose();
        _shutdownSignal = null;

        if (_trayIcon is not null)
        {
            _trayIcon.Visible = false;
            _trayIcon.ContextMenuStrip?.Dispose();
            _trayIcon.Dispose();
        }

        _ownedTrayIcon?.Dispose();
        _ownedTrayIcon = null;
        _menuFont?.Dispose();
        _menuFont = null;
        _menuBoldFont?.Dispose();
        _menuBoldFont = null;

        LocalIndexService.Instance.SaveCacheIfDirty();
        ClipboardHistoryService.Instance.Detach();
        DisposeClipboardHotKey();

        LocalIndexService.Instance.Dispose();
        AppCatalog.Instance.Dispose();
        UsageTracker.Instance.Dispose();
        MenuIcons.Clear();
        _instanceMutex?.Dispose();
    }
}
