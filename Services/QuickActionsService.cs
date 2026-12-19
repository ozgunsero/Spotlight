using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using Spotlight.Models;

namespace Spotlight.Services;

/// <summary>
/// Web URL / arama kisayollari, sistem komutlari, terminalde acma ve
/// dosya/klasor ozellikleri diyalogu gibi hizli eylemleri saglar.
/// </summary>
public static class QuickActionsService
{
    private const uint SEE_MASK_INVOKEIDLIST = 0x0000000C;
    private const int SW_SHOW = 5;
    private const string DefaultGoogleTemplate = "https://www.google.com/search?q={q}";

    private sealed record WebShortcutsCache(string Raw, Dictionary<string, string> Map);
    private static WebShortcutsCache? _shortcutsCache;

    private sealed record SystemCommandDef(
        string Id,
        string Title,
        string Subtitle,
        string Glyph,
        string[] Keywords);

    private static readonly SystemCommandDef[] SystemCommands =
    [
        new("lock", "Kilitle", "Bilgisayarı kilitle", "\uE72E",
            ["kilitle", "ekrani kilitle", "lock"]),
        new("sleep", "Uyku", "Bilgisayarı uyku moduna al", "\uE708",
            ["uyku", "uyut", "sleep"]),
        new("restart", "Yeniden Başlat", "Bilgisayarı yeniden başlat (onay ister)", "\uE777",
            ["yeniden baslat", "restart", "reboot"]),
        new("shutdown", "Bilgisayarı Kapat", "Bilgisayarı kapat (onay ister)", "\uE7E8",
            ["bilgisayari kapat", "kapat", "shutdown"]),
        new("signout", "Oturumu Kapat", "Windows oturumunu kapat (onay ister)", "\uF3B1",
            ["oturumu kapat", "cikis yap", "sign out", "logoff"]),
        new("emptybin", "Çöp Kutusunu Boşalt", "Geri Dönüşüm Kutusunu temizle (onay ister)", "\uE74D",
            ["cop kutusunu bosalt", "copu bosalt", "empty recycle bin", "recycle bin"])
    ];

    public static List<SearchResultItem> Match(string query)
    {
        if (string.IsNullOrWhiteSpace(query))
            return [];

        string trimmed = query.Trim();

        // 1. Dogrudan URL
        if (TryNormalizeDirectUrl(trimmed, out string normalizedUrl))
        {
            return
            [
                new SearchResultItem
                {
                    FullPath = normalizedUrl,
                    FileName = trimmed,
                    WebUrl = normalizedUrl,
                    ActionGlyph = "\uE774",
                    CustomSubtitle = "Tarayıcıda aç",
                    CustomMeta = "Web",
                    Size = -1,
                    Rank = 5_000_000
                }
            ];
        }

        // 2. Ozellestirilebilir web arama onekleri ("g <terim>", "yt <terim>", "? <terim>", ...)
        if (TryBuildWebShortcutResult(trimmed, out SearchResultItem? webShortcut))
            return [webShortcut!];

        // 3. Sistem komutlari
        string folded = TextFold.Fold(trimmed);
        if (folded.Length < 2)
            return [];

        var matches = new List<(int Tier, SearchResultItem Item)>();
        foreach (SystemCommandDef cmd in SystemCommands)
        {
            int bestTier = GetKeywordMatchTier(cmd.Keywords, folded);
            if (bestTier < 0)
                continue;

            matches.Add((bestTier, new SearchResultItem
            {
                FullPath = $"spotlight://system/{cmd.Id}",
                FileName = cmd.Title,
                SystemCommandId = cmd.Id,
                ActionGlyph = cmd.Glyph,
                CustomSubtitle = cmd.Subtitle,
                CustomMeta = "Sistem",
                Size = -1,
                Rank = 4_800_000
            }));
        }

        if (matches.Count == 0)
            return [];

        if (matches.Count > 1)
            matches.Sort((a, b) => a.Tier.CompareTo(b.Tier));

        var results = new List<SearchResultItem>(matches.Count);
        foreach ((_, SearchResultItem item) in matches)
            results.Add(item);

        return results;
    }

    public static bool ExecuteSystemCommand(string commandId, out string? statusMessage)
    {
        statusMessage = null;

        switch (commandId)
        {
            case "lock":
                if (LockWorkStation())
                    return true;
                statusMessage = "Ekran kilitlenemedi.";
                return false;

            case "sleep":
                if (SetSuspendState(false, false, false))
                    return true;
                statusMessage = "Uyku modu başlatılamadı.";
                return false;

            case "restart":
                if (!Confirm("Bilgisayarı yeniden başlatmak istiyor musunuz?", "Yeniden Başlat"))
                {
                    statusMessage = "İşlem iptal edildi.";
                    return false;
                }
                return RunShutdown("/r /t 0", out statusMessage);

            case "shutdown":
                if (!Confirm("Bilgisayarı kapatmak istiyor musunuz?", "Bilgisayarı Kapat"))
                {
                    statusMessage = "İşlem iptal edildi.";
                    return false;
                }
                return RunShutdown("/s /t 0", out statusMessage);

            case "signout":
                if (!Confirm("Windows oturumunu kapatmak istiyor musunuz?", "Oturumu Kapat"))
                {
                    statusMessage = "İşlem iptal edildi.";
                    return false;
                }
                if (ExitWindowsEx(0, 0))
                    return true;
                statusMessage = "Oturum kapatılamadı.";
                return false;

            case "emptybin":
                if (!Confirm("Geri Dönüşüm Kutusunu boşaltmak istiyor musunuz?", "Çöp Kutusunu Boşalt"))
                {
                    statusMessage = "İşlem iptal edildi.";
                    return false;
                }
                int hr = SHEmptyRecycleBin(IntPtr.Zero, null, 0);
                if (hr == 0)
                    return true;
                statusMessage = "Çöp kutusu boşaltılamadı veya zaten boş.";
                return false;

            default:
                statusMessage = $"Bilinmeyen sistem komutu: {commandId}";
                return false;
        }
    }

    public static void OpenInTerminal(string path, bool isFolder)
    {
        string? dir = isFolder ? path : Path.GetDirectoryName(path);
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
            return;

        string? wtPath = WhereWt();
        UnelevatedLauncher.OpenFileOrApp(wtPath ?? "cmd.exe", workingDirectory: dir);
    }

    public static void ShowProperties(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
            return;

        var info = new SHELLEXECUTEINFO
        {
            cbSize = Marshal.SizeOf<SHELLEXECUTEINFO>(),
            fMask = SEE_MASK_INVOKEIDLIST,
            lpVerb = "properties",
            lpFile = fullPath,
            nShow = SW_SHOW
        };

        ShellExecuteEx(ref info);
    }

    private static bool TryBuildWebShortcutResult(string trimmed, out SearchResultItem? item)
    {
        item = null;

        int spaceIndex = trimmed.IndexOf(' ');
        if (spaceIndex <= 0)
            return false;

        string prefix = trimmed[..spaceIndex];
        string term = trimmed[(spaceIndex + 1)..].Trim();
        if (term.Length == 0)
            return false;

        Dictionary<string, string> shortcuts = GetWebShortcuts();
        string effectivePrefix = prefix == "?" ? "g" : prefix;

        if (!shortcuts.TryGetValue(effectivePrefix, out string? template))
        {
            if (prefix == "?")
                template = DefaultGoogleTemplate;
            else
                return false;
        }

        string encodedTerm = Uri.EscapeDataString(term);
        string url = template.Contains("{q}", StringComparison.OrdinalIgnoreCase)
            ? template.Replace("{q}", encodedTerm, StringComparison.OrdinalIgnoreCase)
            : template.Contains("{query}", StringComparison.OrdinalIgnoreCase)
                ? template.Replace("{query}", encodedTerm, StringComparison.OrdinalIgnoreCase)
                : template + encodedTerm;

        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return false;
        }

        string titlePrefix = GetWebShortcutLabel(effectivePrefix);
        item = new SearchResultItem
        {
            FullPath = url,
            FileName = $"{titlePrefix}: {term}",
            WebUrl = url,
            ActionGlyph = "\uE774",
            CustomSubtitle = "Varsayılan tarayıcıda web araması",
            CustomMeta = "Web",
            Size = -1,
            Rank = 4_900_000
        };
        return true;
    }

    private static string GetWebShortcutLabel(string prefix) => prefix.ToLowerInvariant() switch
    {
        "g" => "Google'da ara",
        "yt" => "YouTube'da ara",
        "gh" => "GitHub'da ara",
        "tr" => "Google Çeviri",
        _ => $"{prefix.ToUpperInvariant()} araması"
    };

    private static Dictionary<string, string> GetWebShortcuts()
    {
        string raw = AppSettings.Current.CustomWebShortcuts ?? string.Empty;
        WebShortcutsCache? cached = Volatile.Read(ref _shortcutsCache);
        if (cached is not null && string.Equals(cached.Raw, raw, StringComparison.Ordinal))
            return cached.Map;

        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string[] lines = raw.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        foreach (string line in lines)
        {
            if (line.StartsWith('#'))
                continue;

            int eq = line.IndexOf('=');
            if (eq <= 0)
                continue;

            string key = line[..eq].Trim();
            string template = line[(eq + 1)..].Trim();
            if (key.Length == 0 || template.Length == 0)
                continue;

            map[key] = template;
        }

        Volatile.Write(ref _shortcutsCache, new WebShortcutsCache(raw, map));
        return map;
    }

    private static bool TryNormalizeDirectUrl(string trimmed, out string normalizedUrl)
    {
        normalizedUrl = string.Empty;

        if (!trimmed.Contains('.'))
            return false;

        foreach (char c in trimmed)
        {
            if (char.IsWhiteSpace(c))
                return false;
        }

        if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            normalizedUrl = trimmed;
        }
        else if (trimmed.StartsWith("www.", StringComparison.OrdinalIgnoreCase))
        {
            normalizedUrl = "https://" + trimmed;
        }
        else
        {
            return false;
        }

        return Uri.TryCreate(normalizedUrl, UriKind.Absolute, out Uri? uri)
            && !string.IsNullOrEmpty(uri.Host)
            && uri.Host.Contains('.')
            && !uri.Host.EndsWith('.');
    }

    private static int GetKeywordMatchTier(string[] keywords, string foldedQuery)
    {
        int best = int.MaxValue;
        foreach (string keyword in keywords)
        {
            if (keyword.Equals(foldedQuery, StringComparison.Ordinal))
                return 0;

            if (keyword.StartsWith(foldedQuery, StringComparison.Ordinal))
                best = Math.Min(best, 1);
            else if (keyword.Contains(foldedQuery, StringComparison.Ordinal))
                best = Math.Min(best, 2);
        }

        return best == int.MaxValue ? -1 : best;
    }

    private static bool Confirm(string message, string title) =>
        MessageBox.Show(message, title, MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes;

    private static bool RunShutdown(string arguments, out string? statusMessage)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo("shutdown.exe", arguments)
            {
                CreateNoWindow = true,
                UseShellExecute = false
            });
            statusMessage = null;
            return process is not null;
        }
        catch
        {
            statusMessage = "Sistem komutu çalıştırılamadı.";
            return false;
        }
    }

    private static string? WhereWt()
    {
        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrEmpty(pathEnv))
        {
            foreach (string segment in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                try
                {
                    string candidate = Path.Combine(segment, "wt.exe");
                    if (File.Exists(candidate))
                        return candidate;
                }
                catch
                {
                    // Gecersiz PATH parcasi: atla.
                }
            }
        }

        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrEmpty(localAppData))
        {
            string windowsAppsWt = Path.Combine(localAppData, "Microsoft", "WindowsApps", "wt.exe");
            if (File.Exists(windowsAppsWt))
                return windowsAppsWt;
        }

        return null;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool LockWorkStation();

    [DllImport("powrprof.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetSuspendState(
        [MarshalAs(UnmanagedType.Bool)] bool hibernate,
        [MarshalAs(UnmanagedType.Bool)] bool forceCritical,
        [MarshalAs(UnmanagedType.Bool)] bool disableWakeEvent);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ExitWindowsEx(uint uFlags, uint dwReason);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHEmptyRecycleBin(IntPtr hwnd, string? pszRootPath, uint dwFlags);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShellExecuteEx(ref SHELLEXECUTEINFO lpExecInfo);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHELLEXECUTEINFO
    {
        public int cbSize;
        public uint fMask;
        public IntPtr hwnd;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? lpVerb;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? lpFile;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? lpParameters;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? lpDirectory;
        public int nShow;
        public IntPtr hInstApp;
        public IntPtr lpIDList;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? lpClass;
        public IntPtr hkeyClass;
        public uint dwHotKey;
        public IntPtr hIconOrMonitor;
        public IntPtr hProcess;
    }
}
