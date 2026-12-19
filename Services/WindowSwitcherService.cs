using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Spotlight.Models;

namespace Spotlight.Services;

/// <summary>
/// Acik, gorunur ve gizlenmemis (non-cloaked) ust duzey pencereleri listeler,
/// baslik/islem adina gore arar ve secilen pencereyi one getirir.
/// </summary>
public static class WindowSwitcherService
{
    private const int DWMWA_CLOAKED = 14;
    private const int SW_RESTORE = 9;

    private readonly record struct WindowInfo(nint Hwnd, string Title, string ProcessName);

    /// <summary>Acik pencereler arasinda arama yapar.</summary>
    public static List<SearchResultItem> Search(string query, int limit = 10)
    {
        if (limit <= 0)
            return [];

        List<WindowInfo> windows = EnumerateOpenWindows();
        string trimmed = query?.Trim() ?? string.Empty;
        string folded = trimmed.Length > 0 ? TextFold.Fold(trimmed) : string.Empty;

        var matched = new List<(SearchResultItem Item, int Score)>();

        foreach (WindowInfo w in windows)
        {
            int score;
            if (folded.Length == 0)
            {
                score = 1;
            }
            else if (TextFold.StartsWith(w.Title, folded))
            {
                score = 300;
            }
            else if (TextFold.Contains(w.Title, folded))
            {
                score = 200;
            }
            else if (TextFold.StartsWith(w.ProcessName, folded))
            {
                score = 150;
            }
            else if (TextFold.Contains(w.ProcessName, folded))
            {
                score = 100;
            }
            else
            {
                continue;
            }

            matched.Add((new SearchResultItem
            {
                FullPath = $"hwnd:{w.Hwnd}",
                FileName = w.Title,
                Size = -1,
                WindowHandle = w.Hwnd,
                ActionGlyph = "\uE737",
                Category = "Açık Pencereler",
                CustomSubtitle = $"{w.ProcessName} · Enter: pencereye geç",
                CustomMeta = "Pencere",
                Rank = score
            }, score));
        }

        if (folded.Length > 0)
            matched.Sort((a, b) => b.Score.CompareTo(a.Score));

        int count = Math.Min(limit, matched.Count);
        var results = new List<SearchResultItem>(count);
        for (int i = 0; i < count; i++)
            results.Add(matched[i].Item);

        return results;
    }

    /// <summary>Verilen pencereyi geri yukler (kucultulmussa) ve one getirir.</summary>
    public static bool ActivateWindow(nint hwnd)
    {
        if (hwnd == 0 || !IsWindow(hwnd))
            return false;

        if (IsIconic(hwnd))
            ShowWindow(hwnd, SW_RESTORE);

        if (SetForegroundWindow(hwnd))
            return true;

        // Windows odak kilidi aktifse mevcut on plan/hedef is parcacigiyla gecici baglanti kur.
        IntPtr fgHwnd = GetForegroundWindow();
        uint fgThread = fgHwnd != IntPtr.Zero ? GetWindowThreadProcessId(fgHwnd, out _) : 0;
        uint targetThread = GetWindowThreadProcessId(hwnd, out _);
        uint currentThread = GetCurrentThreadId();

        bool attachedFg = false;
        bool attachedTarget = false;

        try
        {
            if (fgThread != 0 && fgThread != currentThread)
                attachedFg = AttachThreadInput(currentThread, fgThread, true);

            if (targetThread != 0 && targetThread != currentThread && targetThread != fgThread)
                attachedTarget = AttachThreadInput(currentThread, targetThread, true);

            BringWindowToTop(hwnd);
            if (SetForegroundWindow(hwnd))
                return true;

            return GetForegroundWindow() == hwnd;
        }
        finally
        {
            if (attachedTarget)
                AttachThreadInput(currentThread, targetThread, false);

            if (attachedFg)
                AttachThreadInput(currentThread, fgThread, false);
        }
    }

    private static List<WindowInfo> EnumerateOpenWindows()
    {
        int ownPid = Environment.ProcessId;
        var processNames = new Dictionary<uint, string>();
        var windows = new List<WindowInfo>();

        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd))
                return true;

            GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == 0 || (int)pid == ownPid)
                return true;

            int length = GetWindowTextLength(hwnd);
            if (length <= 0)
                return true;

            if (IsWindowCloaked(hwnd))
                return true;

            var sb = new StringBuilder(length + 1);
            if (GetWindowText(hwnd, sb, sb.Capacity) <= 0)
                return true;

            string title = sb.ToString().Trim();
            if (title.Length == 0 || string.Equals(title, "Program Manager", StringComparison.Ordinal))
                return true;

            if (!processNames.TryGetValue(pid, out string? procName))
            {
                procName = ResolveProcessName(pid);
                processNames[pid] = procName;
            }

            windows.Add(new WindowInfo(hwnd, title, procName));
            return true;
        }, IntPtr.Zero);

        return windows;
    }

    private static bool IsWindowCloaked(IntPtr hwnd)
    {
        int hr = DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, out int cloaked, sizeof(int));
        return hr == 0 && cloaked != 0;
    }

    private static string ResolveProcessName(uint pid)
    {
        try
        {
            using Process proc = Process.GetProcessById((int)pid);
            return proc.ProcessName;
        }
        catch
        {
            return "Pencere";
        }
    }

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextLength(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BringWindowToTop(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, [MarshalAs(UnmanagedType.Bool)] bool fAttach);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
}
