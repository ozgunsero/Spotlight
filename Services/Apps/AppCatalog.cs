using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Spotlight.Services.Apps;

/// <summary>Baslatilabilir bir uygulama (Win32 kisayolu veya Store/UWP uygulamasi).</summary>
public sealed class AppEntry
{
    public required string DisplayName { get; init; }

    /// <summary>
    /// Ya gercek bir dosya yolu (C:\...\python.exe) ya da bir AppUserModelID
    /// (Microsoft.WindowsNotepad_8wekyb3d8bbwe!App).
    /// </summary>
    public required string Target { get; init; }

    public required bool IsFilePath { get; init; }

    /// <summary>Karsilastirma icin katlanmis ad (bir kez hesaplanir).</summary>
    public string FoldedName { get; init; } = string.Empty;

    /// <summary>
    /// Bosluk ve ayirac icermeyen katlanmis ad. Kullanicinin "notdefteri" gibi
    /// bitisik yazmasi durumunda da eslesme saglar.
    /// </summary>
    public string FoldedCompact { get; init; } = string.Empty;

    /// <summary>Kabuk icin ayristirma adi; ikon ve baslatma bunun uzerinden yapilir.</summary>
    public string ShellParsingName => IsFilePath ? Target : @"shell:AppsFolder\" + Target;
}

/// <summary>
/// Windows'un "Uygulamalar" kabuk klasorunu (shell:AppsFolder) okur.
///
/// Bu klasor hem klasik Baslat menusu kisayollarini hem de Store/UWP uygulamalarini
/// SISTEM DILINDEKI gorunen adlariyla icerir. Dosya sisteminde karsiligi olmayan
/// uygulamalar (ornegin Windows 11'de "Not Defteri") yalnizca buradan bulunabilir.
///
/// Enumerasyon ~2,5 saniye surdugu icin bir kez arka planda yuklenip onbelleklenir.
/// </summary>
public sealed class AppCatalog : IDisposable
{
    public static AppCatalog Instance { get; } = new();

    private volatile AppEntry[] _entries = [];
    private int _loading;
    private volatile bool _isLoaded;
    private long _loadedAtTicks;
    private volatile string _statusText = "Uygulama listesi yüklenmedi.";

    private readonly List<FileSystemWatcher> _watchers = new();
    private readonly object _watcherLock = new();
    private System.Threading.Timer? _debounceTimer;
    private bool _watchersStarted;
    private volatile bool _disposed;

    public int Count => _entries.Length;
    public bool IsLoaded { get => _isLoaded; private set => _isLoaded = value; }
    public DateTime? LoadedAt
    {
        get
        {
            long ticks = Interlocked.Read(ref _loadedAtTicks);
            return ticks == 0 ? null : new DateTime(ticks, DateTimeKind.Local);
        }
        private set => Interlocked.Exchange(ref _loadedAtTicks, value?.Ticks ?? 0);
    }
    public string StatusText { get => _statusText; private set => _statusText = value; }

    public event EventHandler? Changed;

    /// <summary>
    /// Acilista cagrilir: once diskteki onbellek okunur (aninda kullanilabilir),
    /// sonra arka planda gercek liste taranip onbellek tazelenir.
    ///
    /// AppsFolder enumerasyonu ~2,5 saniye surdugu icin onbellek olmadan ilk
    /// sorgular uygulama sonucu goremezdi.
    /// </summary>
    public void LoadFromCacheThenRefresh()
    {
        StartWatchers();

        _ = Task.Run(() =>
        {
            TryLoadCache();
            BeginLoad();
        });
    }

    private void StartWatchers()
    {
        lock (_watcherLock)
        {
            if (_disposed || _watchersStarted) return;
            _watchersStarted = true;

            _debounceTimer = new System.Threading.Timer(OnDebounceTimer, null, Timeout.Infinite, Timeout.Infinite);

            string[] dirs =
            [
                Environment.GetFolderPath(Environment.SpecialFolder.StartMenu),
                Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu)
            ];

            foreach (string dir in dirs)
            {
                if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) continue;

                try
                {
                    var watcher = new FileSystemWatcher(dir)
                    {
                        IncludeSubdirectories = true,
                        NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite,
                        EnableRaisingEvents = true
                    };
                    watcher.Created += OnStartMenuChanged;
                    watcher.Deleted += OnStartMenuChanged;
                    watcher.Changed += OnStartMenuChanged;
                    watcher.Renamed += OnStartMenuChanged;
                    _watchers.Add(watcher);
                }
                catch
                {
                    // Izleme baslatilamazsa periyodik/elle yenileme yine calisir.
                }
            }
        }
    }

    private void OnStartMenuChanged(object sender, FileSystemEventArgs e) => ScheduleRefresh();

    private void ScheduleRefresh()
    {
        lock (_watcherLock)
        {
            if (_disposed) return;
            _debounceTimer?.Change(3000, Timeout.Infinite);
        }
    }

    private void OnDebounceTimer(object? state)
    {
        if (_disposed) return;
        BeginLoad();
    }

    public void Dispose()
    {
        lock (_watcherLock)
        {
            if (_disposed) return;
            _disposed = true;

            _debounceTimer?.Dispose();
            _debounceTimer = null;

            foreach (FileSystemWatcher watcher in _watchers)
            {
                watcher.EnableRaisingEvents = false;
                watcher.Created -= OnStartMenuChanged;
                watcher.Deleted -= OnStartMenuChanged;
                watcher.Changed -= OnStartMenuChanged;
                watcher.Renamed -= OnStartMenuChanged;
                watcher.Dispose();
            }

            _watchers.Clear();
        }
    }

    private void TryLoadCache()
    {
        try
        {
            string path = AppPaths.AppCatalogCacheFile;
            if (!File.Exists(path)) return;

            CachedApp[]? cached = JsonSerializer.Deserialize<CachedApp[]>(File.ReadAllText(path));
            if (cached is null || cached.Length == 0) return;

            _entries = cached.Select(c => new AppEntry
            {
                DisplayName = c.Name,
                Target = c.Target,
                IsFilePath = c.IsFile,
                FoldedName = TextFold.Fold(c.Name),
                FoldedCompact = Compact(c.Name)
            }).ToArray();

            IsLoaded = true;
            StatusText = $"{_entries.Length} uygulama (önbellekten) — arka planda tazeleniyor.";
            Changed?.Invoke(this, EventArgs.Empty);
        }
        catch
        {
            // Bozuk onbellek: tam tarama zaten arkadan gelecek.
        }
    }

    private void SaveCache(AppEntry[] entries)
    {
        try
        {
            AppPaths.EnsureCreated();

            CachedApp[] payload = entries
                .Select(e => new CachedApp(e.DisplayName, e.Target, e.IsFilePath))
                .ToArray();

            File.WriteAllText(AppPaths.AppCatalogCacheFile, JsonSerializer.Serialize(payload));
        }
        catch
        {
            // Onbellek yazilamadi: yalnizca acilis biraz yavas olur.
        }
    }

    private sealed record CachedApp(string Name, string Target, bool IsFile);

    /// <summary>
    /// Katalogu arka planda (STA thread'inde) yukler. Ayni anda yalnizca bir
    /// yukleme calisir; tekrar cagrilirsa sessizce yok sayilir.
    /// </summary>
    public void BeginLoad()
    {
        if (Interlocked.Exchange(ref _loading, 1) == 1) return;

        // Shell.Application COM nesnesi STA gerektirir.
        var thread = new Thread(LoadCore)
        {
            IsBackground = true,
            Name = "SpotlightAppCatalog"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    private void LoadCore()
    {
        try
        {
            var entries = Enumerate();
            if (entries.Length == 0 && _entries.Length > 0) return; // tarama bos dondu: onbellegi koru

            _entries = entries;
            IsLoaded = true;
            LoadedAt = DateTime.Now;
            StatusText = $"{entries.Length} uygulama yüklendi.";

            SaveCache(entries);
        }
        catch (Exception ex)
        {
            StatusText = "Uygulama listesi okunamadı: " + ex.Message;
        }
        finally
        {
            Interlocked.Exchange(ref _loading, 0);
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    private static AppEntry[] Enumerate()
    {
        Type? shellType = Type.GetTypeFromProgID("Shell.Application");
        if (shellType is null) return [];

        object? shellObject = Activator.CreateInstance(shellType);
        if (shellObject is null) return [];

        dynamic shell = shellObject;
        var list = new List<AppEntry>(256);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        dynamic? folder = null;
        dynamic? items = null;

        try
        {
            folder = shell.NameSpace("shell:AppsFolder");
            if (folder is null) return [];

            items = folder.Items();
            int count = (int)items.Count;

            for (int i = 0; i < count; i++)
            {
                dynamic? item = null;
                try
                {
                    item = items.Item(i);
                    if (item is null) continue;

                    string name = (string)item.Name;
                    string target = (string)item.Path;

                    if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(target)) continue;
                    if (!seen.Add(target)) continue;

                    bool isFile = target.Length > 2 && target[1] == ':' && File.Exists(target);

                    list.Add(new AppEntry
                    {
                        DisplayName = name,
                        Target = target,
                        IsFilePath = isFile,
                        FoldedName = TextFold.Fold(name),
                        FoldedCompact = Compact(name)
                    });
                }
                catch
                {
                    // Tek bir ogenin okunamamasi tum listeyi bozmasin.
                }
                finally
                {
                    Release(item);
                }
            }
        }
        finally
        {
            Release(items);
            Release(folder);
            Release(shellObject);
        }

        return list.ToArray();
    }

    /// <summary>Katlanmis ad, ayiraclar atilmis hali.</summary>
    private static string Compact(string name)
    {
        Span<char> buffer = name.Length <= 128 ? stackalloc char[name.Length] : new char[name.Length];
        int length = 0;

        foreach (char c in name)
        {
            if (c is ' ' or '-' or '_' or '.' or '(' or ')' or '[' or ']') continue;
            buffer[length++] = TextFold.FoldChar(c);
        }

        return new string(buffer[..length]);
    }

    private static void Release(object? comObject)
    {
        try
        {
            if (comObject is not null && Marshal.IsComObject(comObject))
                Marshal.FinalReleaseComObject(comObject);
        }
        catch
        {
            // Serbest birakma hatasi onemsiz.
        }
    }

    // =====================================================================
    //  Arama
    // =====================================================================

    /// <summary>
    /// Katlanmis terimlerin HEPSI gorunen adda gecen uygulamalari, alaka sirasina
    /// gore dondurur.
    /// </summary>
    public List<(AppEntry Entry, int Score)> Search(string[] foldedTerms, int limit, bool enableFuzzy = true)
    {
        var results = new List<(AppEntry, int)>();
        if (foldedTerms.Length == 0) return results;

        AppEntry[] snapshot = _entries;

        foreach (AppEntry entry in snapshot)
        {
            if (TryScore(entry, foldedTerms, enableFuzzy, out int score)) results.Add((entry, score));
        }

        return results
            .OrderByDescending(x => x.Item2)
            .ThenBy(x => x.Item1.DisplayName.Length)
            .Take(limit)
            .ToList();
    }

    private static bool TryScore(AppEntry entry, string[] foldedTerms, bool enableFuzzy, out int total)
    {
        ReadOnlySpan<char> name = entry.FoldedName;
        total = 0;

        foreach (string term in foldedTerms)
        {
            int termScore;

            if (name.Length == term.Length && name.SequenceEqual(term)) termScore = 1000;
            else if (name.StartsWith(term, StringComparison.Ordinal)) termScore = 700;
            else if (ContainsWordStartOrdinal(name, term)) termScore = 550;
            else if (name.Contains(term, StringComparison.Ordinal)) termScore = 300;
            else if (entry.FoldedCompact.Contains(term, StringComparison.Ordinal)) termScore = 250;
            else if (enableFuzzy && term.Length >= 2)
            {
                int fuzzy = TextFold.FuzzyScore(name, term);
                if (fuzzy <= 0)
                {
                    total = 0;
                    return false;
                }
                termScore = 150 + Math.Min(fuzzy, 90);
            }
            else
            {
                total = 0;
                return false; // terimlerden biri hic gecmiyorsa eleme
            }

            total += termScore;
        }

        // Kisa ad = daha alakali.
        total -= Math.Min(entry.DisplayName.Length, 60);

        // Store uygulamalari genelde "gercek" uygulamadir; kaldirma/yardim
        // kisayollarini biraz geriye it.
        if (entry.FoldedName.Contains("uninstall", StringComparison.Ordinal) ||
            entry.FoldedName.Contains("kaldir", StringComparison.Ordinal) ||
            entry.FoldedName.Contains("help", StringComparison.Ordinal) ||
            entry.FoldedName.Contains("yardim", StringComparison.Ordinal) ||
            entry.FoldedName.Contains("manual", StringComparison.Ordinal) ||
            entry.FoldedName.Contains("release notes", StringComparison.Ordinal))
            total -= 400;

        return true;
    }

    private static bool ContainsWordStartOrdinal(ReadOnlySpan<char> folded, string term)
    {
        if (term.Length == 0 || term.Length > folded.Length) return false;

        for (int i = 0; i <= folded.Length - term.Length; i++)
        {
            if ((i == 0 || folded[i - 1] is ' ' or '-' or '_' or '.' or '(' or '[') &&
                folded[i..].StartsWith(term, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}
