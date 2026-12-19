using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;

namespace Spotlight.Interop;

[Flags]
public enum HotKeyModifiers : uint
{
    None = 0,
    Alt = 0x0001,
    Control = 0x0002,
    Shift = 0x0004,
    Win = 0x0008,
    /// <summary>Tusu basili tutunca tekrar tetiklenmesini engeller.</summary>
    NoRepeat = 0x4000
}

/// <summary>
/// Global (sistem genelinde) kisayol tusu yoneticisi.
/// Pencere gizliyken de calisir; cunku HWND yok edilmez, sadece gizlenir.
/// </summary>
public sealed class HotKeyManager : IDisposable
{
    private const int WM_HOTKEY = 0x0312;
    private const int HotKeyId = 0xA511;

    private HwndSource? _source;
    private bool _registered;

    public event EventHandler? HotKeyPressed;

    /// <summary>Su an kayitli olan kombinasyon.</summary>
    public HotKeyModifiers CurrentModifiers { get; private set; }
    public Key CurrentKey { get; private set; }

    /// <summary>Pencere yuklendikten (SourceInitialized) sonra cagrilmalidir.</summary>
    public bool Register(Window window, HotKeyModifiers modifiers, Key key)
    {
        var helper = new WindowInteropHelper(window);
        if (helper.Handle == IntPtr.Zero)
            throw new InvalidOperationException("Pencere handle'i henüz oluşmadı (SourceInitialized bekleyin).");

        if (_source is null)
        {
            _source = HwndSource.FromHwnd(helper.Handle);
            _source?.AddHook(WndProc);
        }

        if (_registered)
            Unbind();

        return Bind(modifiers, key);
    }

    /// <summary>
    /// Kisayolu degistirir. Yeni kombinasyon baska bir uygulama tarafindan
    /// tutuluyorsa eskisi geri yuklenir ve false doner.
    /// </summary>
    public bool Rebind(HotKeyModifiers modifiers, Key key)
    {
        if (_source is null) return false;

        var oldModifiers = CurrentModifiers;
        var oldKey = CurrentKey;

        Unbind();

        if (Bind(modifiers, key)) return true;

        // Geri al: eski kisayol calismaya devam etsin.
        Bind(oldModifiers, oldKey);
        return false;
    }

    private bool Bind(HotKeyModifiers modifiers, Key key)
    {
        if (_source is null) return false;
        if (key == Key.None || (modifiers & ~HotKeyModifiers.NoRepeat) == HotKeyModifiers.None)
            return false;

        uint vk = (uint)KeyInterop.VirtualKeyFromKey(key);
        _registered = RegisterHotKey(_source.Handle, HotKeyId, (uint)(modifiers | HotKeyModifiers.NoRepeat), vk);

        if (_registered)
        {
            CurrentModifiers = modifiers & ~HotKeyModifiers.NoRepeat;
            CurrentKey = key;
        }

        return _registered;
    }

    private void Unbind()
    {
        if (_registered && _source is { IsDisposed: false })
            UnregisterHotKey(_source.Handle, HotKeyId);

        _registered = false;
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_HOTKEY && wParam.ToInt32() == HotKeyId)
        {
            HotKeyPressed?.Invoke(this, EventArgs.Empty);
            handled = true;
        }
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        Unbind();

        if (_source is { IsDisposed: false })
            _source.RemoveHook(WndProc);

        _source = null;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
}
