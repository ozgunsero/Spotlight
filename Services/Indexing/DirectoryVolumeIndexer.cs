using System.IO;
using System.IO.Enumeration;

namespace Spotlight.Services.Indexing;

/// <summary>
/// NTFS olmayan birimleri (exFAT, FAT32, ReFS, UDF...) klasor klasor tarayarak
/// <see cref="VolumeIndex"/> olusturur. Bu dosya sistemlerinde MFT ve USN journal
/// olmadigi icin dosya numaralari yapay olarak (1 = kok, 2.. = kayitlar) uretilir.
/// Yonetici hakki gerektirmez. Guncel tutma <see cref="DirectoryVolumeWatcher"/>
/// ile birimin yeniden taranmasiyla yapilir.
/// </summary>
public static class DirectoryVolumeIndexer
{
    internal const ulong RootFrn = 1;

    public static VolumeIndexResult Build(char drive, CancellationToken ct, Action<int>? onProgress = null)
    {
        drive = char.ToUpperInvariant(drive);
        string root = drive + ":\\";

        if (!Directory.Exists(root))
            return new VolumeIndexResult(null, 0, 0, IndexError.Failed);

        var index = new VolumeIndex(drive, capacity: 1 << 14) { RootFrn = RootFrn };

        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            ReturnSpecialDirectories = false,
            // Varsayilan Hidden|System atlar; NTFS indeksiyle tutarli olmasi icin
            // yalnizca dongu riski tasiyan baglanti noktalari atlanir.
            AttributesToSkip = FileAttributes.ReparsePoint
        };

        try
        {
            using var walker = new Walker(root, options, index);
            int seen = 0;

            while (walker.MoveNext())
            {
                if ((++seen & 1023) == 0)
                {
                    ct.ThrowIfCancellationRequested();
                    if ((seen & 16383) == 0)
                        onProgress?.Invoke(index.Count);
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (UnauthorizedAccessException)
        {
            return new VolumeIndexResult(null, 0, 0, IndexError.AccessDenied);
        }
        catch (IOException)
        {
            // Birim tarama sirasinda cikarildi vb.
            return new VolumeIndexResult(null, 0, 0, IndexError.Failed);
        }

        index.Compact();
        return new VolumeIndexResult(index, 0, 0, IndexError.None);
    }

    /// <summary>
    /// Kayitlari dogrudan indekse yazan enumerator. Ust klasor numarasi icin
    /// yalnizca klasor yollari bellekte tutulur; dosya yollari saklanmaz.
    /// Enumerator bir klasorun kayitlarini art arda verdigi icin son ust klasor
    /// onbelleklenir ve yol dizesi her kayit icin yeniden uretilmez.
    /// </summary>
    private sealed class Walker : FileSystemEnumerator<bool>
    {
        private readonly VolumeIndex _index;
        private readonly Dictionary<string, ulong> _directories = new(StringComparer.OrdinalIgnoreCase);
        private string _lastDirectory = string.Empty;
        private ulong _lastParent;
        private ulong _nextFrn = RootFrn + 1;

        public Walker(string root, EnumerationOptions options, VolumeIndex index)
            : base(root, options)
        {
            _index = index;
            _directories[root.TrimEnd('\\')] = RootFrn;
        }

        protected override bool TransformEntry(ref FileSystemEntry entry)
        {
            ReadOnlySpan<char> directory = entry.Directory.TrimEnd('\\');

            if (!directory.Equals(_lastDirectory, StringComparison.Ordinal))
            {
                _lastDirectory = directory.ToString();
                if (!_directories.TryGetValue(_lastDirectory, out _lastParent))
                    _lastParent = 0;
            }

            if (_lastParent == 0)
                return false;

            ulong frn = _nextFrn++;
            _index.Add(frn, _lastParent, entry.FileName, entry.IsDirectory);

            if (entry.IsDirectory)
                _directories[string.Concat(directory, "\\", entry.FileName)] = frn;

            return true;
        }
    }
}

/// <summary>
/// Birimin dosya sistemine gore uygun indeksleyiciyi secer: NTFS ise MFT/USN,
/// degilse (ya da birim USN desteklemiyorsa) klasor taramasi.
/// </summary>
public static class AnyVolumeIndexer
{
    public static (VolumeIndexResult Result, bool IsNtfs) Build(char drive, CancellationToken ct, Action<int>? onProgress = null)
    {
        if (DriveDetection.IsNtfs(drive))
        {
            VolumeIndexResult ntfs = VolumeIndexer.Build(drive, ct, onProgress);
            if (ntfs.Error != IndexError.NotNtfs)
                return (ntfs, true);
        }

        return (DirectoryVolumeIndexer.Build(drive, ct, onProgress), false);
    }
}

/// <summary>
/// NTFS olmayan bir birimdeki degisiklikleri <see cref="FileSystemWatcher"/> ile
/// izler. Degisiklik oldugunda birim "kirli" isaretlenir; degisiklikler durulunca
/// (<see cref="ShouldRescan"/>) birim yeniden taranir.
/// </summary>
public sealed class DirectoryVolumeWatcher : IDisposable
{
    private static readonly TimeSpan QuietPeriod = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan MinRescanInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan UnwatchedRescanInterval = TimeSpan.FromMinutes(5);

    private readonly FileSystemWatcher? _watcher;
    private long _lastChangeTicks;
    private long _lastRescanTicks = long.MinValue / 2;
    private int _dirty;

    public DirectoryVolumeWatcher(char drive, bool startDirty)
    {
        _lastChangeTicks = Environment.TickCount64;
        _dirty = startDirty ? 1 : 0;

        try
        {
            var watcher = new FileSystemWatcher(char.ToUpperInvariant(drive) + ":\\")
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName,
                InternalBufferSize = 64 * 1024
            };

            watcher.Created += OnChanged;
            watcher.Deleted += OnChanged;
            watcher.Renamed += OnChanged;
            watcher.Error += OnError;
            watcher.EnableRaisingEvents = true;
            _watcher = watcher;
        }
        catch
        {
            // Izlenemeyen birim: belirli araliklarla yeniden taranir.
            _watcher = null;
        }
    }

    private void OnChanged(object sender, FileSystemEventArgs e) => MarkDirty();

    private void OnError(object sender, ErrorEventArgs e) => MarkDirty();

    private void MarkDirty()
    {
        Interlocked.Exchange(ref _lastChangeTicks, Environment.TickCount64);
        Volatile.Write(ref _dirty, 1);
    }

    /// <summary>Degisiklik olmus ve degisiklikler durulmussa true.</summary>
    public bool ShouldRescan()
    {
        long elapsed = Environment.TickCount64 - Interlocked.Read(ref _lastChangeTicks);

        if (_watcher is null)
            return Volatile.Read(ref _dirty) == 1 || elapsed >= (long)UnwatchedRescanInterval.TotalMilliseconds;

        // Buyuk birimlerde tarama uzun surebilir: surekli degisen birim art arda taranmaz.
        long sinceRescan = Environment.TickCount64 - Interlocked.Read(ref _lastRescanTicks);

        return Volatile.Read(ref _dirty) == 1 &&
               elapsed >= (long)QuietPeriod.TotalMilliseconds &&
               sinceRescan >= (long)MinRescanInterval.TotalMilliseconds;
    }

    /// <summary>
    /// Taramaya baslamadan once cagrilir; tarama sirasinda gelen degisiklikler
    /// birimi yeniden kirli isaretler.
    /// </summary>
    public void BeginRescan()
    {
        Volatile.Write(ref _dirty, 0);
        Interlocked.Exchange(ref _lastRescanTicks, Environment.TickCount64);
        if (_watcher is null)
            Interlocked.Exchange(ref _lastChangeTicks, Environment.TickCount64);
    }

    /// <summary>Tarama basarisiz olduysa birimi tekrar kirli isaretler.</summary>
    public void RescanFailed() => MarkDirty();

    public void Dispose()
    {
        if (_watcher is null) return;

        try
        {
            _watcher.EnableRaisingEvents = false;
            _watcher.Dispose();
        }
        catch
        {
            // Birim cikarilmis olabilir.
        }
    }
}
