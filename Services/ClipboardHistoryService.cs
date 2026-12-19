using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using Spotlight.Models;

namespace Spotlight.Services;

/// <summary>Pano gecmisindeki tek bir metin kaydi.</summary>
public sealed record ClipboardEntry(
    string Id,
    string Text,
    DateTime CapturedAt,
    bool IsPinned,
    string? SourceProcess);

/// <summary>
/// Windows panosunu (WM_CLIPBOARDUPDATE) dinler, parola yoneticilerini haric tutar,
/// sabitlenen ogeleri koruyan sinirli bir halka tamponunda saklar ve atomik olarak diske yazar.
/// </summary>
public sealed class ClipboardHistoryService
{
    public const int WM_CLIPBOARDUPDATE = 0x031D;
    private const int MaxTextLength = 32768;
    private const int DefaultMaxItems = 50;
    private const int PreviewMaxLength = 90;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private static readonly HashSet<string> ExcludedProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "KeePass",
        "KeePassXC",
        "1Password",
        "Bitwarden",
        "LastPass",
        "Dashlane"
    };

    private static readonly Lazy<ClipboardHistoryService> s_instance = new(() => new ClipboardHistoryService());
    public static ClipboardHistoryService Instance => s_instance.Value;

    private readonly object _sync = new();
    private readonly string _storagePath;
    private readonly int? _fixedMaxItems;
    private readonly List<ClipboardEntry> _entries;
    private IntPtr _attachedHwnd;

    /// <summary>
    /// Yeni bir pano gecmisi servisi olusturur.
    /// <paramref name="storagePath"/> null ise varsayilan uygulama veri yolu ve
    /// <see cref="AppSettings.Current"/> siniri kullanilir; ozel yol verilirse
    /// testlerin <see cref="AppSettings.Current"/> nesnesine dokunmamasi icin
    /// <paramref name="maxItems"/> (varsayilan 50) kullanilir.
    /// </summary>
    public ClipboardHistoryService(string? storagePath = null, int? maxItems = null)
    {
        if (storagePath is null)
        {
            _storagePath = Path.Combine(AppPaths.SettingsDirectory, "clipboard.json");
            _fixedMaxItems = maxItems is > 0 ? maxItems : null;
        }
        else
        {
            _storagePath = storagePath;
            _fixedMaxItems = Math.Max(1, maxItems ?? DefaultMaxItems);
        }

        _entries = LoadBestEffort(_storagePath);
    }

    /// <summary>Verilen islem adinin haric tutulan bir parola yoneticisine ait olup olmadigini dondurur.</summary>
    public static bool IsExcludedProcess(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName))
            return false;

        string normalized = processName.Trim();
        if (normalized.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            normalized = normalized[..^4];

        return ExcludedProcesses.Contains(normalized);
    }

    /// <summary>Pencere tutamacina pano format dinleyicisi baglar.</summary>
    public void Attach(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
            return;

        lock (_sync)
        {
            if (_attachedHwnd == hwnd)
                return;

            if (_attachedHwnd != IntPtr.Zero)
            {
                RemoveClipboardFormatListener(_attachedHwnd);
                _attachedHwnd = IntPtr.Zero;
            }

            if (AddClipboardFormatListener(hwnd))
                _attachedHwnd = hwnd;
        }
    }

    /// <summary>Bagli pencere tutamacindan pano format dinleyicisini kaldirir.</summary>
    public void Detach()
    {
        lock (_sync)
        {
            if (_attachedHwnd == IntPtr.Zero)
                return;

            RemoveClipboardFormatListener(_attachedHwnd);
            _attachedHwnd = IntPtr.Zero;
        }
    }

    /// <summary>
    /// Pencere mesajini isler; <see cref="WM_CLIPBOARDUPDATE"/> ise panodaki metni okuyup ekler.
    /// </summary>
    public bool ProcessWindowMessage(int msg)
    {
        if (msg != WM_CLIPBOARDUPDATE)
            return false;

        string? text = null;
        try
        {
            if (System.Windows.Clipboard.ContainsText())
                text = System.Windows.Clipboard.GetText();
        }
        catch (ExternalException)
        {
            // Pano baska bir islem tarafindan kilitlenmis olabilir; COMException dahil yoksayilir.
            return true;
        }

        if (!string.IsNullOrEmpty(text))
        {
            string? procName = GetForegroundProcessName();
            AddText(text, procName);
        }

        return true;
    }

    /// <summary>Yeni bir metin girdisini gecmise ekler (yinelenenleri basa tasir, siniri korur).</summary>
    public void AddText(string text, string? sourceProcess = null)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > MaxTextLength)
            return;

        if (IsExcludedProcess(sourceProcess))
            return;

        int maxItems = GetMaxItems();

        lock (_sync)
        {
            bool isPinned = false;
            string id = Guid.NewGuid().ToString("N");

            int existingIdx = _entries.FindIndex(e => string.Equals(e.Text, text, StringComparison.Ordinal));
            if (existingIdx >= 0)
            {
                ClipboardEntry existing = _entries[existingIdx];
                isPinned = existing.IsPinned;
                id = existing.Id;
                _entries.RemoveAt(existingIdx);
            }

            _entries.Insert(0, new ClipboardEntry(id, text, DateTime.Now, isPinned, sourceProcess));

            TrimToLimitLocked(maxItems);
            SaveBestEffortLocked();
        }
    }

    /// <summary>Verilen kimlige sahip kaydin sabitleme durumunu degistirir.</summary>
    public void TogglePin(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return;

        lock (_sync)
        {
            int idx = _entries.FindIndex(e => string.Equals(e.Id, id, StringComparison.Ordinal));
            if (idx < 0)
                return;

            ClipboardEntry current = _entries[idx];
            _entries[idx] = current with { IsPinned = !current.IsPinned };
            SaveBestEffortLocked();
        }
    }

    /// <summary>Verilen kimlige sahip kaydi siler.</summary>
    public void Delete(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return;

        lock (_sync)
        {
            int removed = _entries.RemoveAll(e => string.Equals(e.Id, id, StringComparison.Ordinal));
            if (removed > 0)
                SaveBestEffortLocked();
        }
    }

    /// <summary>Gecmisi temizler; <paramref name="keepPinned"/> true ise sabitlenenler korunur.</summary>
    public void Clear(bool keepPinned = true)
    {
        lock (_sync)
        {
            if (_entries.Count == 0)
                return;

            if (keepPinned)
                _entries.RemoveAll(e => !e.IsPinned);
            else
                _entries.Clear();

            SaveBestEffortLocked();
        }
    }

    /// <summary>Tum kayitlarin anlik kopyasini dondurur.</summary>
    public List<ClipboardEntry> GetAll()
    {
        lock (_sync)
        {
            return new List<ClipboardEntry>(_entries);
        }
    }

    /// <summary>Pano gecmisinde arama yapar ve <see cref="SearchResultItem"/> listesi dondurur.</summary>
    public List<SearchResultItem> Search(string filter, int limit = 20)
    {
        if (limit <= 0)
            return [];

        List<ClipboardEntry> snapshot;
        lock (_sync)
        {
            snapshot = new List<ClipboardEntry>(_entries);
        }

        string trimmed = filter?.Trim() ?? string.Empty;
        string folded = trimmed.Length > 0 ? TextFold.Fold(trimmed) : string.Empty;

        var results = new List<SearchResultItem>(Math.Min(limit, snapshot.Count));

        // Sabitlenenleri ustte tut, kendi aralarinda en yeni sirayi koru.
        foreach (ClipboardEntry entry in snapshot.OrderByDescending(e => e.IsPinned))
        {
            if (folded.Length > 0)
            {
                bool matchesText = TextFold.Contains(entry.Text, folded);
                bool matchesProc = entry.SourceProcess is not null && TextFold.Contains(entry.SourceProcess, folded);
                if (!matchesText && !matchesProc)
                    continue;
            }

            results.Add(new SearchResultItem
            {
                FullPath = entry.Id,
                FileName = MakeSingleLinePreview(entry.Text, PreviewMaxLength),
                Size = -1,
                IsPinned = entry.IsPinned,
                ClipboardText = entry.Text,
                ActionGlyph = "\uE77F",
                Category = "Pano Geçmişi",
                CustomSubtitle = (entry.SourceProcess ?? "Pano") + " · Enter: kopyala",
                CustomMeta = entry.CapturedAt.ToString("HH:mm")
            });

            if (results.Count >= limit)
                break;
        }

        return results;
    }

    private int GetMaxItems() => _fixedMaxItems ?? Math.Max(1, AppSettings.Current.ClipboardMaxItems);

    private void TrimToLimitLocked(int maxItems)
    {
        while (_entries.Count > maxItems)
        {
            int oldestUnpinned = _entries.FindLastIndex(e => !e.IsPinned);
            if (oldestUnpinned < 0)
                break;

            _entries.RemoveAt(oldestUnpinned);
        }
    }

    private static string MakeSingleLinePreview(string text, int maxLength)
    {
        string singleLine = text
            .Replace("\r\n", " ", StringComparison.Ordinal)
            .Replace('\r', ' ')
            .Replace('\n', ' ')
            .Replace('\t', ' ')
            .Trim();

        if (singleLine.Length <= maxLength)
            return singleLine;

        return string.Concat(singleLine.AsSpan(0, maxLength - 1), "…");
    }

    private static List<ClipboardEntry> LoadBestEffort(string path)
    {
        try
        {
            if (!File.Exists(path))
                return [];

            string json = File.ReadAllText(path);
            return JsonSerializer.Deserialize<List<ClipboardEntry>>(json, JsonOptions) ?? [];
        }
        catch
        {
            return [];
        }
    }

    private void SaveBestEffortLocked()
    {
        string? dir = Path.GetDirectoryName(_storagePath);
        string tempPath = Path.Combine(
            string.IsNullOrEmpty(dir) ? "." : dir,
            $"{Path.GetFileName(_storagePath)}.{Guid.NewGuid():N}.tmp");

        try
        {
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            string json = JsonSerializer.Serialize(_entries, JsonOptions);
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, _storagePath, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(tempPath))
                    File.Delete(tempPath);
            }
            catch
            {
                // En iyi caba temizligi.
            }
        }
    }

    private static string? GetForegroundProcessName()
    {
        try
        {
            IntPtr fg = GetForegroundWindow();
            if (fg == IntPtr.Zero)
                return null;

            GetWindowThreadProcessId(fg, out uint pid);
            if (pid == 0)
                return null;

            using Process proc = Process.GetProcessById((int)pid);
            return proc.ProcessName;
        }
        catch
        {
            return null;
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AddClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
}
