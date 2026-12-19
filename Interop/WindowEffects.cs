using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace Spotlight.Interop;

/// <summary>
/// Saydamlik, bulaniklastirma, yuvarlak kose, konumlandirma ve one getirme yardimcilari.
///
/// Arama penceresi katmanli (AllowsTransparency) bir penceredir: saydamligi
/// WPF'in kendi alfa kanali verir, bu yuzden Windows'un "Saydamlik efektleri"
/// ayarina bagli degildir. Bulaniklik ise istege bagli bir ek katmandir.
/// </summary>
public static class WindowEffects
{
    /// <summary>Windows 11 (build 22000+) DWM yuvarlak kose destegi.</summary>
    public static bool SupportsRoundedBlur => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000);

    /// <summary>
    /// Pencerenin arkasini bulaniklastirir ya da bulanikligi kaldirir.
    /// SourceInitialized SONRASI cagirin; ayar degistiginde tekrar cagrilabilir.
    /// Donus: bulaniklik gercekten etkin mi?
    /// </summary>
    public static bool ApplyBackdrop(Window window, bool blur, bool darkMode)
    {
        IntPtr hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return false;

        SetDarkMode(hwnd, darkMode);
        DisableTransitions(hwnd);

        bool blurred = SetAccent(hwnd, blur ? ACCENT_ENABLE_ACRYLICBLURBEHIND : ACCENT_DISABLED) && blur;

        // Bulaniklik pencerenin tum dikdortgenini doldurur; koselerden tasmamasi
        // icin DWM'in kendi yuvarlatmasina ihtiyac var. Bulaniklik yokken koseleri
        // WPF cizer (ayarlanabilir yaricap), DWM karismasin. Windows 10'da gereksiz
        // DWM cagrisi yapilmaz.
        if (SupportsRoundedBlur)
            SetCornerPreference(hwnd, blurred ? DWMWCP_ROUND : DWMWCP_DONOTROUND);

        return blurred;
    }

    /// <summary>
    /// Windows'un pencere acilis/kapanis animasyonunu kapatir; arama cubugu
    /// kisayola basilir basilmaz, solma efekti beklemeden gorunur.
    /// </summary>
    private static void DisableTransitions(IntPtr hwnd)
    {
        try
        {
            int disabled = 1;
            DwmSetWindowAttribute(hwnd, DWMWA_TRANSITIONS_FORCEDISABLED, ref disabled, sizeof(int));
        }
        catch (DllNotFoundException) { }
        catch (EntryPointNotFoundException) { }
    }

    /// <summary>Baslik cubugu / kenarlik icin koyu mod bayragi.</summary>
    public static void SetDarkMode(Window window, bool darkMode)
    {
        IntPtr hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd != IntPtr.Zero) SetDarkMode(hwnd, darkMode);
    }

    private static void SetDarkMode(IntPtr hwnd, bool darkMode)
    {
        try
        {
            int dark = darkMode ? 1 : 0;
            DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
        }
        catch (DllNotFoundException) { }
        catch (EntryPointNotFoundException) { }
    }

    /// <summary>Windows 11 sistem yuvarlak koseleri.</summary>
    public static void SetRoundedCorners(Window window)
    {
        IntPtr hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd != IntPtr.Zero) SetRoundedCorners(hwnd);
    }

    private static void SetRoundedCorners(IntPtr hwnd) => SetCornerPreference(hwnd, DWMWCP_ROUND);

    private static void SetCornerPreference(IntPtr hwnd, int corner)
    {
        try
        {
            DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, sizeof(int));
        }
        catch (DllNotFoundException) { }
        catch (EntryPointNotFoundException) { }
    }

    private static bool SetAccent(IntPtr hwnd, int accentState)
    {
        try
        {
            var accent = new AccentPolicy
            {
                AccentState = accentState,
                // Bayrak 2 renk tonunu opak boyar ve saydamligi yok eder; 0 olmali.
                AccentFlags = 0,
                // AABBGGRR. Renk tonunu WPF zemini veriyor; burada yalnizca
                // bulanikligin devreye girmesi icin sifirdan farkli bir alfa gerekli.
                GradientColor = 0x01000000
            };

            int size = Marshal.SizeOf(accent);
            IntPtr ptr = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(accent, ptr, false);
                var data = new WindowCompositionAttributeData
                {
                    Attribute = WCA_ACCENT_POLICY,
                    SizeOfData = size,
                    Data = ptr
                };
                return SetWindowCompositionAttribute(hwnd, ref data) != 0;
            }
            finally { Marshal.FreeHGlobal(ptr); }
        }
        catch { return false; }
    }

    /// <summary>
    /// Pencereyi, farenin bulundugu ekranda yatayda ortalar ve dikeyde
    /// ustten %[topRatio] kadar asagiya yerlestirir (Spotlight yerlesimi).
    /// Karma DPI coklu monitor kurulumlari icin hedef monitor DPI'ina gore
    /// genisligi olcekler ve calisma alani sinirlarina sabitler.
    /// </summary>
    public static void PositionOnActiveScreen(Window window, double topRatio = 0.20)
    {
        IntPtr hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;

        if (!GetWindowRect(hwnd, out RECT wr)) return;

        var cursor = System.Windows.Forms.Cursor.Position;
        var screen = System.Windows.Forms.Screen.FromPoint(cursor);
        var area = screen.WorkingArea;

        uint dpiX = GetMonitorDpi(cursor.X, cursor.Y);
        int w = !double.IsNaN(window.Width) && window.Width > 0
            ? (int)Math.Round(window.Width * (dpiX / 96.0))
            : (wr.Right - wr.Left);
        int h = wr.Bottom - wr.Top;

        int x = Math.Clamp(area.Left + (area.Width - w) / 2, area.Left, Math.Max(area.Left, area.Right - w));
        int y = area.Top + (int)Math.Round(area.Height * topRatio);
        if (h > 0 && y + h > area.Bottom)
            y = Math.Max(area.Top, area.Bottom - h);

        SetWindowPos(hwnd, IntPtr.Zero, x, y, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
    }

    private static uint GetMonitorDpi(int x, int y)
    {
        try
        {
            IntPtr hMonitor = MonitorFromPoint(new POINT { X = x, Y = y }, MONITOR_DEFAULTTONEAREST);
            if (hMonitor != IntPtr.Zero && GetDpiForMonitor(hMonitor, MDT_EFFECTIVE_DPI, out uint dpiX, out _) == 0 && dpiX > 0)
                return dpiX;
        }
        catch { }
        return 96;
    }

    /// <summary>WPF'in Activate() cagrisinin yetmedigi durumlar icin zorlayici one getirme.</summary>
    public static void ForceForeground(Window window)
    {
        IntPtr hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;

        IntPtr foreHwnd = GetForegroundWindow();
        uint foreThread = foreHwnd != IntPtr.Zero ? GetWindowThreadProcessId(foreHwnd, IntPtr.Zero) : 0;
        uint thisThread = GetCurrentThreadId();

        if (foreThread != 0 && foreThread != thisThread)
        {
            AttachThreadInput(thisThread, foreThread, true);
            SetForegroundWindow(hwnd);
            AttachThreadInput(thisThread, foreThread, false);
        }
        else
        {
            SetForegroundWindow(hwnd);
        }
    }

    // ---- DWM ----
    private const int DWMWA_TRANSITIONS_FORCEDISABLED = 3;
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWCP_DONOTROUND = 1;
    private const int DWMWCP_ROUND = 2;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    // ---- Bulaniklik (accent policy) ----
    private const int WCA_ACCENT_POLICY = 19;
    private const int ACCENT_DISABLED = 0;
    private const int ACCENT_ENABLE_ACRYLICBLURBEHIND = 4;

    [StructLayout(LayoutKind.Sequential)]
    private struct AccentPolicy
    {
        public int AccentState;
        public int AccentFlags;
        public int GradientColor;
        public int AnimationId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowCompositionAttributeData
    {
        public int Attribute;
        public IntPtr Data;
        public int SizeOfData;
    }

    [DllImport("user32.dll")]
    private static extern int SetWindowCompositionAttribute(IntPtr hwnd, ref WindowCompositionAttributeData data);

    // ---- Konum / foreground ----
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint MONITOR_DEFAULTTONEAREST = 2;
    private const int MDT_EFFECTIVE_DPI = 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, IntPtr lpdwProcessId);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);
}
