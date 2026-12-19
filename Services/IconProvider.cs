using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Spotlight.Services;

/// <summary>
/// Shell (Explorer) ikonlarini SHGetFileInfo ile ceker ve cache'ler.
/// - .exe/.lnk/.ico/klasor  -> yola ozel ikon (gercek uygulama ikonu)
/// - digerleri              -> uzantiya gore ikon (tek sefer, cok hizli)
/// Donen BitmapSource Freeze() edilir; UI thread'ine guvenle gecebilir.
/// </summary>
public sealed class IconProvider : IDisposable
{
    private const int MaxCacheEntries = 512;

    private readonly object _cacheSync = new();
    private readonly Dictionary<string, LinkedListNode<(string Key, ImageSource Value)>> _cacheMap =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<(string Key, ImageSource Value)> _lru = new();

    private readonly object _staSync = new();
    private BlockingCollection<(Func<ImageSource?> Work, TaskCompletionSource<ImageSource?> Tcs)>? _staQueue;
    private volatile bool _disposed;

    private static readonly HashSet<string> PerPathExtensions =
        new(StringComparer.OrdinalIgnoreCase) { ".exe", ".lnk", ".ico", ".cpl", ".msc", ".appref-ms", ".url" };

    public ImageSource? GetIcon(string fullPath, bool isFolder)
    {
        if (_disposed)
            return null;

        string ext = Path.GetExtension(fullPath);
        bool perPath = isFolder || PerPathExtensions.Contains(ext);
        string key = perPath ? fullPath : (string.IsNullOrEmpty(ext) ? ".__noext" : ext);

        if (TryGetCached(key, out ImageSource? cached))
            return cached;

        ImageSource? extracted = RunOnSta(() => Extract(fullPath, isFolder, perPath));
        if (extracted is not null)
            CachePut(key, extracted);

        return extracted;
    }

    private static ImageSource? Extract(string fullPath, bool isFolder, bool perPath)
    {
        try
        {
            uint flags = SHGFI_ICON | SHGFI_LARGEICON;
            uint attributes = 0;

            // perPath degilse dosyanin diskte olmasina gerek yok: uzantidan cikar.
            if (!perPath)
            {
                flags |= SHGFI_USEFILEATTRIBUTES;
                attributes = FILE_ATTRIBUTE_NORMAL;
            }
            else if (isFolder)
            {
                attributes = FILE_ATTRIBUTE_DIRECTORY;
            }

            var info = new SHFILEINFO();
            IntPtr result = SHGetFileInfo(fullPath, attributes, ref info, (uint)Marshal.SizeOf<SHFILEINFO>(), flags);
            if (result == IntPtr.Zero || info.hIcon == IntPtr.Zero)
                return null;

            try
            {
                var source = Imaging.CreateBitmapSourceFromHIcon(
                    info.hIcon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                source.Freeze();
                return source;
            }
            finally
            {
                DestroyIcon(info.hIcon);
            }
        }
        catch
        {
            return null;
        }
    }

    // =====================================================================
    //  Uygulama (kabuk ogesi) ikonlari
    // =====================================================================

    /// <summary>
    /// Store/UWP uygulamalari dosya sisteminde bulunmadigi icin SHGetFileInfo ile
    /// ikon alinamaz. Bunun yerine kabuk ogesinden (shell:AppsFolder\...) yuksek
    /// cozunurluklu gorsel istenir.
    /// </summary>
    public ImageSource? GetAppIcon(string parsingName, int size = 48)
    {
        if (_disposed)
            return null;

        string key = $"app|{size}|{parsingName}";
        if (TryGetCached(key, out ImageSource? cached))
            return cached;

        ImageSource? extracted = RunOnSta(() => ExtractShellImage(parsingName, size));
        if (extracted is not null)
            CachePut(key, extracted);

        return extracted;
    }

    private bool TryGetCached(string key, out ImageSource? value)
    {
        lock (_cacheSync)
        {
            if (!_disposed && _cacheMap.TryGetValue(key, out var node))
            {
                _lru.Remove(node);
                _lru.AddFirst(node);
                value = node.Value.Value;
                return true;
            }
        }

        value = null;
        return false;
    }

    private void CachePut(string key, ImageSource value)
    {
        lock (_cacheSync)
        {
            if (_disposed)
                return;

            if (_cacheMap.TryGetValue(key, out var existing))
            {
                existing.Value = (key, value);
                _lru.Remove(existing);
                _lru.AddFirst(existing);
                return;
            }

            while (_cacheMap.Count >= MaxCacheEntries && _lru.Last is { } oldest)
            {
                _lru.RemoveLast();
                _cacheMap.Remove(oldest.Value.Key);
            }

            var node = new LinkedListNode<(string Key, ImageSource Value)>((key, value));
            _lru.AddFirst(node);
            _cacheMap[key] = node;
        }
    }

    private ImageSource? RunOnSta(Func<ImageSource?> work)
    {
        if (_disposed)
            return null;

        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
            return work();

        BlockingCollection<(Func<ImageSource?> Work, TaskCompletionSource<ImageSource?> Tcs)> queue;
        lock (_staSync)
        {
            if (_disposed)
                return null;

            if (_staQueue is null)
            {
                var q = new BlockingCollection<(Func<ImageSource?> Work, TaskCompletionSource<ImageSource?> Tcs)>();
                var thread = new Thread(() => StaWorkerLoop(q))
                {
                    IsBackground = true,
                    Name = "SpotlightIconSta"
                };
                thread.SetApartmentState(ApartmentState.STA);
                _staQueue = q;
                thread.Start();
            }

            queue = _staQueue;
        }

        var tcs = new TaskCompletionSource<ImageSource?>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            queue.Add((work, tcs));
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            return null;
        }

        return tcs.Task.GetAwaiter().GetResult();
    }

    private void StaWorkerLoop(BlockingCollection<(Func<ImageSource?> Work, TaskCompletionSource<ImageSource?> Tcs)> queue)
    {
        try
        {
            foreach (var (work, tcs) in queue.GetConsumingEnumerable())
            {
                if (_disposed)
                {
                    tcs.TrySetResult(null);
                    continue;
                }

                try
                {
                    tcs.TrySetResult(work());
                }
                catch
                {
                    tcs.TrySetResult(null);
                }
            }
        }
        finally
        {
            queue.Dispose();
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;

        lock (_staSync)
        {
            var queue = _staQueue;
            _staQueue = null;
            if (queue is not null)
            {
                try
                {
                    queue.CompleteAdding();
                }
                catch (ObjectDisposedException)
                {
                }

                try
                {
                    while (queue.TryTake(out var item))
                    {
                        item.Tcs.TrySetResult(null);
                    }
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }

        lock (_cacheSync)
        {
            _cacheMap.Clear();
            _lru.Clear();
        }
    }

    private static ImageSource? ExtractShellImage(string parsingName, int size)
    {
        IShellItemImageFactory? factory = null;
        IntPtr bitmap = IntPtr.Zero;

        try
        {
            Guid iid = typeof(IShellItemImageFactory).GUID;
            SHCreateItemFromParsingName(parsingName, IntPtr.Zero, ref iid, out factory);
            if (factory is null) return null;

            factory.GetImage(new SIZE { cx = size, cy = size }, SIIGBF_RESIZETOFIT, out bitmap);
            if (bitmap == IntPtr.Zero) return null;

            return FromHBitmap(bitmap);
        }
        catch
        {
            return null;
        }
        finally
        {
            if (bitmap != IntPtr.Zero) DeleteObject(bitmap);

            if (factory is not null && Marshal.IsComObject(factory))
                Marshal.ReleaseComObject(factory);
        }
    }

    /// <summary>
    /// HBITMAP'i alfa kanalini koruyarak BitmapSource'a cevirir.
    /// (Imaging.CreateBitmapSourceFromHBitmap saydamligi kaybettigi icin
    /// piksel tamponu dogrudan okunur.)
    /// </summary>
    private static ImageSource? FromHBitmap(IntPtr hBitmap)
    {
        if (GetObject(hBitmap, Marshal.SizeOf<BITMAP>(), out BITMAP info) == 0)
            return FallbackFromHBitmap(hBitmap);

        int width = info.bmWidth;
        int height = info.bmHeight == int.MinValue ? 0 : Math.Abs(info.bmHeight);
        int stride = info.bmWidthBytes;

        if (info.bmBits == IntPtr.Zero || info.bmBitsPixel != 32 || width <= 0 || height <= 0 || stride < width * 4)
            return FallbackFromHBitmap(hBitmap);

        byte[] pixels = new byte[checked(stride * height)];
        Marshal.Copy(info.bmBits, pixels, 0, pixels.Length);

        bool hasAlpha = false;
        for (int y = 0; y < height && !hasAlpha; y++)
        {
            int rowOffset = y * stride;
            for (int x = 0; x < width; x++)
            {
                if (pixels[rowOffset + x * 4 + 3] != 0)
                {
                    hasAlpha = true;
                    break;
                }
            }
        }

        PixelFormat format = hasAlpha ? PixelFormats.Pbgra32 : PixelFormats.Bgr32;
        var source = BitmapSource.Create(
            width, height,
            96, 96,
            format,
            null,
            pixels,
            stride);

        source.Freeze();
        return source;
    }

    private static ImageSource? FallbackFromHBitmap(IntPtr hBitmap)
    {
        var source = Imaging.CreateBitmapSourceFromHBitmap(
            hBitmap, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
        source.Freeze();
        return source;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SIZE { public int cx; public int cy; }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAP
    {
        public int bmType;
        public int bmWidth;
        public int bmHeight;
        public int bmWidthBytes;
        public ushort bmPlanes;
        public ushort bmBitsPixel;
        public IntPtr bmBits;
    }

    private const int SIIGBF_RESIZETOFIT = 0x00000000;

    [ComImport]
    [Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemImageFactory
    {
        void GetImage([In] SIZE size, [In] int flags, [Out] out IntPtr phbm);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    private static extern void SHCreateItemFromParsingName(
        [MarshalAs(UnmanagedType.LPWStr)] string path,
        IntPtr pbc,
        ref Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory ppv);

    [DllImport("gdi32.dll")]
    private static extern int GetObject(IntPtr hgdiobj, int cbBuffer, out BITMAP lpvObject);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr hObject);

    // ---- P/Invoke ----
    private const uint SHGFI_ICON = 0x000000100;
    private const uint SHGFI_LARGEICON = 0x000000000;
    private const uint SHGFI_USEFILEATTRIBUTES = 0x000000010;
    private const uint FILE_ATTRIBUTE_NORMAL = 0x80;
    private const uint FILE_ATTRIBUTE_DIRECTORY = 0x10;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEINFO
    {
        public IntPtr hIcon;
        public int iIcon;
        public uint dwAttributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szDisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string szTypeName;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SHGetFileInfo(string pszPath, uint dwFileAttributes,
        ref SHFILEINFO psfi, uint cbFileInfo, uint uFlags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);
}
