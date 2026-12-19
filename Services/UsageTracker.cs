using System.IO;
using System.Text.Json;

namespace Spotlight.Services;

/// <summary>
/// Kullanilan dosya, klasor ve uygulamalarin siklik + yakinlik (frecency) bilgisini
/// bellekte tutar ve 3 saniyelik gecikmeli (debounced) atomik yazimla diske kaydeder.
/// </summary>
public sealed class UsageTracker : IDisposable
{
    private const int SaveDebounceMs = 3000;
    private const int MaxBonus = 450;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    public static UsageTracker Instance { get; } = new();

    private readonly object _sync = new();
    private readonly object _writeSync = new();
    private readonly Dictionary<string, UsageEntry> _entries;
    private readonly Dictionary<string, PinnedEntry> _pinned;
    private System.Threading.Timer? _saveTimer;
    private bool _dirty;
    private bool _disposed;

    private UsageTracker()
    {
        (_entries, _pinned) = LoadBestEffort();
    }

    /// <summary>Verilen anahtar icin kullanimi kaydeder ve gecikmeli disk yazimini zamanlar.</summary>
    public void RecordUse(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
            return;

        lock (_sync)
        {
            if (_disposed)
                return;

            DateTime now = DateTime.UtcNow;
            if (_entries.TryGetValue(key, out UsageEntry? entry))
            {
                entry.Count++;
                entry.LastUsedUtc = now;
            }
            else
            {
                _entries[key] = new UsageEntry
                {
                    Count = 1,
                    LastUsedUtc = now
                };
            }

            ScheduleSaveLocked();
        }
    }

    /// <summary>Siklik ve son kullanim yakinligina gore 0..450 arasi siralama bonusu dondurur.</summary>
    public int GetBonus(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
            return 0;

        lock (_sync)
        {
            if (!_entries.TryGetValue(key, out UsageEntry? entry))
                return 0;

            return CalculateBonus(entry, DateTime.UtcNow);
        }
    }

    /// <summary>Verilen anahtarin sabitlenmis olup olmadigini dondurur.</summary>
    public bool IsPinned(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
            return false;

        lock (_sync)
        {
            return _pinned.ContainsKey(key);
        }
    }

    /// <summary>Sabitleme durumunu degistirir, yeni durumu dondurur ve gecikmeli kaydi zamanlar.</summary>
    public bool TogglePin(string key, string displayName, bool isApp, bool isFolder)
    {
        if (string.IsNullOrWhiteSpace(key))
            return false;

        lock (_sync)
        {
            if (_disposed)
                return _pinned.ContainsKey(key);

            bool isNowPinned;
            if (_pinned.Remove(key))
            {
                isNowPinned = false;
            }
            else
            {
                _pinned[key] = new PinnedEntry
                {
                    DisplayName = string.IsNullOrWhiteSpace(displayName)
                        ? GetFallbackDisplayName(key, isApp)
                        : displayName,
                    IsApp = isApp,
                    IsFolder = isFolder,
                    PinnedAtUtc = DateTime.UtcNow
                };
                isNowPinned = true;
            }

            ScheduleSaveLocked();
            return isNowPinned;
        }
    }

    /// <summary>
    /// Sabitlenmis ogeleri basta, ardindan en yuksek frecency puanli mevcut ogeleri
    /// en fazla <paramref name="maxCount"/> adet olacak sekilde dondurur.
    /// </summary>
    public IReadOnlyList<(string Key, string DisplayName, bool IsApp, bool IsFolder, bool IsPinned, int Score)> GetTopSuggestions(int maxCount)
    {
        if (maxCount <= 0)
            return Array.Empty<(string, string, bool, bool, bool, int)>();

        List<(string Key, string DisplayName, bool IsApp, bool IsFolder, DateTime PinnedAtUtc, int Score)> pinnedSnapshot;
        List<(string Key, DateTime LastUsedUtc, int Score)> frequentSnapshot;

        lock (_sync)
        {
            DateTime now = DateTime.UtcNow;

            pinnedSnapshot = new List<(string, string, bool, bool, DateTime, int)>(_pinned.Count);
            foreach ((string key, PinnedEntry pin) in _pinned)
            {
                int bonus = _entries.TryGetValue(key, out UsageEntry? entry)
                    ? CalculateBonus(entry, now)
                    : 0;
                pinnedSnapshot.Add((key, pin.DisplayName, pin.IsApp, pin.IsFolder, pin.PinnedAtUtc, 10_000 + bonus));
            }

            frequentSnapshot = new List<(string, DateTime, int)>(_entries.Count);
            foreach ((string key, UsageEntry entry) in _entries)
            {
                if (_pinned.ContainsKey(key))
                    continue;

                frequentSnapshot.Add((key, entry.LastUsedUtc, CalculateBonus(entry, now)));
            }
        }

        pinnedSnapshot.Sort((a, b) =>
        {
            int scoreCmp = b.Score.CompareTo(a.Score);
            return scoreCmp != 0 ? scoreCmp : a.PinnedAtUtc.CompareTo(b.PinnedAtUtc);
        });

        var results = new List<(string Key, string DisplayName, bool IsApp, bool IsFolder, bool IsPinned, int Score)>(maxCount);

        foreach (var item in pinnedSnapshot)
        {
            if (results.Count >= maxCount)
                break;

            bool isShellApp = IsShellAppKey(item.Key);
            if (!isShellApp && !(item.IsFolder ? Directory.Exists(item.Key) : File.Exists(item.Key) || Directory.Exists(item.Key)))
                continue;

            string displayName = string.IsNullOrWhiteSpace(item.DisplayName)
                ? GetFallbackDisplayName(item.Key, item.IsApp || isShellApp)
                : item.DisplayName;

            results.Add((item.Key, displayName, item.IsApp, item.IsFolder, true, item.Score));
        }

        if (results.Count < maxCount && frequentSnapshot.Count > 0)
        {
            frequentSnapshot.Sort((a, b) =>
            {
                int scoreCmp = b.Score.CompareTo(a.Score);
                return scoreCmp != 0 ? scoreCmp : b.LastUsedUtc.CompareTo(a.LastUsedUtc);
            });

            foreach (var item in frequentSnapshot)
            {
                if (results.Count >= maxCount)
                    break;

                if (IsShellAppKey(item.Key))
                {
                    results.Add((item.Key, GetFallbackDisplayName(item.Key, isApp: true), true, false, false, item.Score));
                }
                else if (Directory.Exists(item.Key))
                {
                    results.Add((item.Key, GetFallbackDisplayName(item.Key, isApp: false), false, true, false, item.Score));
                }
                else if (File.Exists(item.Key))
                {
                    results.Add((item.Key, GetFallbackDisplayName(item.Key, isApp: false), false, false, false, item.Score));
                }
            }
        }

        return results;
    }

    /// <summary>Kullanim gecmisini (istege bagli olarak sabitlenenleri de) temizler ve hemen diske yazar.</summary>
    public void Clear(bool clearPins = false)
    {
        lock (_sync)
        {
            if (_disposed)
                return;

            _entries.Clear();
            if (clearPins)
                _pinned.Clear();

            _dirty = true;
            _saveTimer?.Change(Timeout.Infinite, Timeout.Infinite);
        }

        Flush();
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
                return;

            _disposed = true;
            _saveTimer?.Dispose();
            _saveTimer = null;
        }

        Flush();
    }

    private void ScheduleSaveLocked()
    {
        _dirty = true;

        if (_saveTimer is null)
            _saveTimer = new System.Threading.Timer(_ => Flush(), null, SaveDebounceMs, Timeout.Infinite);
        else
            _saveTimer.Change(SaveDebounceMs, Timeout.Infinite);
    }

    private static int CalculateBonus(UsageEntry entry, DateTime nowUtc)
    {
        TimeSpan age = nowUtc - entry.LastUsedUtc;
        int recencyBonus = age switch
        {
            _ when age < TimeSpan.FromHours(1) => 120,
            _ when age < TimeSpan.FromHours(24) => 80,
            _ when age < TimeSpan.FromDays(7) => 40,
            _ when age < TimeSpan.FromDays(30) => 15,
            _ => 0
        };

        int frequencyBonus = (int)Math.Min((long)entry.Count * 25, 330);
        return Math.Min(recencyBonus + frequencyBonus, MaxBonus);
    }

    private static bool IsShellAppKey(string key) =>
        key.StartsWith("shell:", StringComparison.OrdinalIgnoreCase);

    private static string GetFallbackDisplayName(string key, bool isApp)
    {
        if (isApp && IsShellAppKey(key))
        {
            const string appsPrefix = @"shell:AppsFolder\";
            string trimmed = key.StartsWith(appsPrefix, StringComparison.OrdinalIgnoreCase)
                ? key[appsPrefix.Length..]
                : key["shell:".Length..];

            int slash = trimmed.LastIndexOf('\\');
            if (slash >= 0 && slash < trimmed.Length - 1)
                trimmed = trimmed[(slash + 1)..];

            int bang = trimmed.IndexOf('!');
            if (bang > 0)
                trimmed = trimmed[..bang];

            int underscore = trimmed.LastIndexOf('_');
            if (underscore > 0 && trimmed.Length - underscore - 1 == 13)
                trimmed = trimmed[..underscore];

            return string.IsNullOrWhiteSpace(trimmed) ? key : trimmed;
        }

        string clean = key.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string name = Path.GetFileName(clean);
        return string.IsNullOrWhiteSpace(name) ? key : name;
    }

    private void Flush()
    {
        lock (_writeSync)
        {
            string? json;
            lock (_sync)
            {
                if (!_dirty)
                    return;

                var payload = new UsageStoreData
                {
                    Entries = _entries,
                    Pinned = _pinned
                };
                json = JsonSerializer.Serialize(payload, JsonOptions);
                _dirty = false;
            }

            try
            {
                string path = AppPaths.UsageFile;
                string? directory = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(directory))
                    Directory.CreateDirectory(directory);

                string tempPath = path + ".tmp";
                File.WriteAllText(tempPath, json);
                File.Move(tempPath, path, overwrite: true);
            }
            catch
            {
                // En iyi caba (best-effort): yazim basarisiz olursa bellek durumu korunur.
            }
        }
    }

    private static (Dictionary<string, UsageEntry> Entries, Dictionary<string, PinnedEntry> Pinned) LoadBestEffort()
    {
        var entries = new Dictionary<string, UsageEntry>(StringComparer.OrdinalIgnoreCase);
        var pinned = new Dictionary<string, PinnedEntry>(StringComparer.OrdinalIgnoreCase);

        try
        {
            string path = AppPaths.UsageFile;
            if (File.Exists(path))
            {
                string json = File.ReadAllText(path);
                using JsonDocument doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    bool isNewFormat =
                        doc.RootElement.TryGetProperty(nameof(UsageStoreData.Entries), out _) ||
                        doc.RootElement.TryGetProperty(nameof(UsageStoreData.Pinned), out _);

                    if (isNewFormat)
                    {
                        var loaded = doc.RootElement.Deserialize<UsageStoreData>(JsonOptions);
                        if (loaded?.Entries is not null)
                        {
                            foreach ((string key, UsageEntry value) in loaded.Entries)
                                entries[key] = value;
                        }

                        if (loaded?.Pinned is not null)
                        {
                            foreach ((string key, PinnedEntry value) in loaded.Pinned)
                                pinned[key] = value;
                        }
                    }
                    else
                    {
                        var legacy = doc.RootElement.Deserialize<Dictionary<string, UsageEntry>>(JsonOptions);
                        if (legacy is not null)
                        {
                            foreach ((string key, UsageEntry value) in legacy)
                                entries[key] = value;
                        }
                    }
                }
            }
        }
        catch
        {
            // Bozuk veya okunamayan dosya: bos sozluklerle devam.
        }

        return (entries, pinned);
    }

    private sealed class UsageStoreData
    {
        public Dictionary<string, UsageEntry>? Entries { get; set; }
        public Dictionary<string, PinnedEntry>? Pinned { get; set; }
    }

    private sealed class UsageEntry
    {
        public int Count { get; set; }
        public DateTime LastUsedUtc { get; set; }
    }

    private sealed class PinnedEntry
    {
        public string DisplayName { get; set; } = string.Empty;
        public bool IsApp { get; set; }
        public bool IsFolder { get; set; }
        public DateTime PinnedAtUtc { get; set; }
    }
}
