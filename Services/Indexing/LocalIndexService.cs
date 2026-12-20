using System.Diagnostics;
using System.IO;
using Spotlight.Models;

namespace Spotlight.Services.Indexing;

public enum IndexState
{
    Bos,
    Kuruluyor,
    Hazir,
    YetkiYok,
    Hata
}

public readonly record struct VolumeStat(char Drive, int FileCount, long ApproximateBytes, bool JournalWarning);

/// <summary>
/// Uygulamanin dosya indeksi.
///
/// NTFS birimlerinin MFT kayitlari, diger dosya sistemlerinin (exFAT, FAT32,
/// ReFS...) ise klasor taramasi sonucu bellege alinir; arama bu bellek indeksinde
/// yapilir. Ham NTFS okumasi YONETICI hakki gerektirir; hak yoksa kullanici
/// klasorleri yedek modda taranir (NTFS olmayan birimler yine tam indekslenir).
/// </summary>
public sealed class LocalIndexService : IDisposable
{
    private sealed class VolumeState
    {
        public required char Drive { get; init; }
        public required VolumeIndex Index { get; set; }

        /// <summary>true: MFT/USN ile; false: klasor taramasi + izleyici ile (exFAT, FAT32...).</summary>
        public bool IsNtfs { get; init; } = true;
        public DirectoryVolumeWatcher? Watcher { get; init; }
        public ulong JournalId { get; set; }
        public long NextUsn { get; set; }
        public bool JournalWarningActive { get; set; }
    }

    private const uint CacheMagic = 0x58444953;
    private const int CacheVersion = 3; // 3: NTFS kok FRN duzeltmesi (eski onbellek yeniden kurulur)
    private const int DirtyJournalFlushThreshold = 200;

    private readonly List<VolumeState> _volumes = new();
    private readonly SemaphoreSlim _buildGate = new(1, 1);
    private readonly object _sync = new();
    private readonly object _ctsSync = new();

    private CancellationTokenSource? _buildCts;
    private Timer? _journalTimer;
    private volatile FallbackFileIndex? _fallbackIndex;
    private int _refreshingJournal;
    private int _dirtyJournalChanges;
    private volatile bool _disposed;
    private volatile bool _usingIndexService;
    private volatile string _baseReadyStatus = string.Empty;

    private volatile IndexState _state = IndexState.Bos;
    private volatile string _statusText = "İndeks kurulmadı.";
    private volatile int _totalFiles;
    private long _approximateBytes;
    private long _builtAtTicks;
    private long _buildDurationTicks;

    /// <summary>Uygulama genelinde tek indeks ornegi.</summary>
    public static LocalIndexService Instance { get; } = new();

    public IndexState State => _state;
    public string StatusText => _statusText;
    public int TotalFiles => _totalFiles;
    public long ApproximateBytes => Interlocked.Read(ref _approximateBytes);
    public DateTime? BuiltAt
    {
        get
        {
            long ticks = Interlocked.Read(ref _builtAtTicks);
            return ticks > 0 ? new DateTime(ticks, DateTimeKind.Local) : null;
        }
    }
    public TimeSpan BuildDuration => TimeSpan.FromTicks(Interlocked.Read(ref _buildDurationTicks));

    /// <summary>Durum veya ilerleme degistiginde tetiklenir (UI thread'i degildir).</summary>
    public event EventHandler? StateChanged;

    public bool IsReady => State == IndexState.Hazir || (AppSettings.Current.PreferIndexService && _usingIndexService);
    public bool IsFallbackMode => _fallbackIndex is not null;
    public bool IsUsingIndexService => _usingIndexService;

    /// <summary>
    /// Arka plan Windows indeksleme hizmetine baglanmayi dener; hazirsa
    /// yerel durumu gunceller ve true doner.
    /// </summary>
    public bool TryConnectIndexService()
    {
        if (_disposed || !AppSettings.Current.PreferIndexService)
            return false;

        if (IndexServiceClient.TryGetStatus(out IndexIpcResponse? svc) && svc is { Ok: true, Ready: true })
        {
            ApplyServiceStatus(svc);
            return true;
        }

        return false;
    }

    private void ApplyServiceStatus(IndexIpcResponse svc)
    {
        _usingIndexService = true;
        _totalFiles = svc.TotalFiles;
        Interlocked.Exchange(ref _approximateBytes, svc.ApproximateBytes);

        string statusText = svc.StatusText.EndsWith(" (Hizmet)", StringComparison.Ordinal)
            ? svc.StatusText
            : svc.StatusText + " (Hizmet)";
        _baseReadyStatus = statusText;

        if (State != IndexState.Hazir || !string.Equals(StatusText, statusText, StringComparison.Ordinal))
            SetState(IndexState.Hazir, statusText);
    }

    public IReadOnlyList<VolumeStat> GetVolumeStats()
    {
        bool hasLocalVolumes;
        lock (_sync)
            hasLocalVolumes = _volumes.Count > 0;

        if (AppSettings.Current.PreferIndexService &&
            (_usingIndexService || !hasLocalVolumes) &&
            IndexServiceClient.TryGetStatus(out IndexIpcResponse? resp) &&
            resp is { Ok: true, Ready: true })
        {
            ApplyServiceStatus(resp);

            if (resp.Volumes is { } vols)
            {
                var mapped = new List<VolumeStat>(vols.Length);
                foreach (VolumeStatDto v in vols)
                    mapped.Add(new VolumeStat(v.Drive, v.FileCount, v.ApproximateBytes, v.JournalWarning));
                return mapped;
            }
        }

        lock (_sync)
        {
            if (_volumes.Count == 0)
                return [];

            var stats = new List<VolumeStat>(_volumes.Count);
            foreach (VolumeState volume in _volumes)
                stats.Add(new VolumeStat(volume.Drive, volume.Index.Count, volume.Index.ApproximateBytes, volume.JournalWarningActive));
            return stats;
        }
    }

    // =====================================================================
    //  Kurma
    // =====================================================================

    /// <summary>
    /// Indekslenebilecek tum sabit ve cikarilabilir birimlerin surucu harfleri
    /// (NTFS, exFAT, FAT32, ReFS... Windows'un okuyabildigi her dosya sistemi).
    /// </summary>
    public static IReadOnlyList<char> DetectIndexableDrives() => DriveDetection.DetectIndexableDrives();

    public async Task BuildAsync(IReadOnlyList<char> drives, CancellationToken ct = default)
    {
        await RunExclusiveBuildAsync(token => BuildVolumesOrFallbackAsync(drives, token), ct).ConfigureAwait(false);
    }

    public async Task BuildFallbackAsync(CancellationToken ct = default)
    {
        if (TryConnectIndexService())
            return;

        await RunExclusiveBuildAsync(token => BuildFallbackCore(Stopwatch.StartNew(), token, []), ct).ConfigureAwait(false);
    }

    private async Task RunExclusiveBuildAsync(Func<CancellationToken, Task> buildAction, CancellationToken ct)
    {
        if (_disposed) return;

        lock (_ctsSync) _buildCts?.Cancel();

        try
        {
            await _buildGate.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        if (_disposed)
        {
            try { _buildGate.Release(); } catch (ObjectDisposedException) { }
            return;
        }

        try
        {
            lock (_sync)
            {
                if (_disposed) return;
                _journalTimer?.Change(Timeout.Infinite, Timeout.Infinite);
            }

            CancellationToken token;
            lock (_ctsSync)
            {
                if (_disposed) return;
                _buildCts?.Dispose();
                _buildCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                token = _buildCts.Token;
            }

            await buildAction(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (!_disposed)
                SetState(IndexState.Bos, "İndeks kurma iptal edildi.");
        }
        catch (Exception ex)
        {
            if (!_disposed)
                SetState(IndexState.Hata, "İndeks hatası: " + ex.Message);
        }
        finally
        {
            lock (_ctsSync)
            {
                _buildCts?.Dispose();
                _buildCts = null;
            }

            try
            {
                _buildGate.Release();
            }
            catch (ObjectDisposedException)
            {
                // Dispose sirasinda semafor kapatilmis olabilir.
            }
        }
    }

    private async Task BuildVolumesOrFallbackAsync(IReadOnlyList<char> drives, CancellationToken token)
    {
        SetState(IndexState.Kuruluyor, "İndeks kuruluyor…");
        var stopwatch = Stopwatch.StartNew();

        var built = new List<VolumeState>();
        int total = 0;
        bool ntfsBuilt = false;
        bool ntfsAccessDenied = false;

        try
        {
            foreach (char drive in drives)
            {
                token.ThrowIfCancellationRequested();

                char captured = char.ToUpperInvariant(drive);

                // NTFS olmayan birimde izleyici taramadan ONCE baslatilir; tarama
                // sirasinda olan degisiklikler kacmaz (birim yeniden taranir).
                DirectoryVolumeWatcher? watcher = DriveDetection.IsNtfs(captured)
                    ? null
                    : new DirectoryVolumeWatcher(captured, startDirty: false);

                (VolumeIndexResult result, bool isNtfs) = await Task.Run(
                    () => AnyVolumeIndexer.Build(captured, token,
                        progress => SetState(IndexState.Kuruluyor,
                            $"{captured}: indeksleniyor — {total + progress:N0} kayıt")),
                    token).ConfigureAwait(false);

                if (isNtfs && watcher is not null)
                {
                    watcher.Dispose();
                    watcher = null;
                }

                if (result.Error != IndexError.None || result.Index is null)
                {
                    watcher?.Dispose();
                    if (isNtfs && result.Error == IndexError.AccessDenied)
                        ntfsAccessDenied = true;
                    continue;
                }

                if (!isNtfs)
                    watcher ??= new DirectoryVolumeWatcher(captured, startDirty: true);
                else
                    ntfsBuilt = true;

                built.Add(new VolumeState
                {
                    Drive = captured,
                    Index = result.Index,
                    IsNtfs = isNtfs,
                    Watcher = watcher,
                    JournalId = result.JournalId,
                    NextUsn = result.NextUsn
                });

                total += result.Index.Count;
            }
        }
        catch
        {
            DisposeWatchers(built);
            throw;
        }

        if (ntfsAccessDenied && !ntfsBuilt)
        {
            // Yonetici hakki yok: NTFS icin kullanici klasorleri yedek modda
            // taranir; NTFS olmayan birimler tam indeksle kalir.
            await BuildFallbackCore(stopwatch, token, built).ConfigureAwait(false);
            return;
        }

        if (built.Count == 0)
        {
            stopwatch.Stop();
            if (!_disposed)
                SetState(IndexState.Hata, "İndeks kurulamadı.");
            return;
        }

        stopwatch.Stop();

        long approxBytes = built.Sum(v => v.Index.ApproximateBytes);

        lock (_sync)
        {
            if (_disposed)
            {
                DisposeWatchers(built);
                return;
            }

            _usingIndexService = false;
            _fallbackIndex = null;
            ReplaceVolumes(built);

            _totalFiles = total;
            Interlocked.Exchange(ref _approximateBytes, approxBytes);
        }

        Interlocked.Exchange(ref _builtAtTicks, DateTime.Now.Ticks);
        Interlocked.Exchange(ref _buildDurationTicks, stopwatch.Elapsed.Ticks);

        string readyText = $"{total:N0} kayıt · {built.Count} birim · " +
            $"{stopwatch.Elapsed.TotalSeconds:0.0} sn · ~{approxBytes / 1024 / 1024:N0} MB";
        _baseReadyStatus = readyText;

        SetState(IndexState.Hazir, readyText);

        StartJournalTimer();
        Interlocked.Exchange(ref _dirtyJournalChanges, 0);
        SaveCacheToDisk(built);
    }

    private async Task BuildFallbackCore(Stopwatch stopwatch, CancellationToken token, IReadOnlyList<VolumeState> extraVolumes)
    {
        if (!stopwatch.IsRunning)
            stopwatch.Start();

        SetState(IndexState.Kuruluyor, "Kullanıcı klasörleri taranıyor…");

        FallbackFileIndex fallback;
        try
        {
            fallback = await Task.Run(
                () => FallbackFileIndex.Build(token,
                    progress => SetState(IndexState.Kuruluyor,
                        $"Kullanıcı klasörleri taranıyor — {progress:N0} kayıt")),
                token).ConfigureAwait(false);
        }
        catch
        {
            DisposeWatchers(extraVolumes);
            throw;
        }

        stopwatch.Stop();

        int volumeFiles = extraVolumes.Sum(v => v.Index.Count);
        long approxBytes = extraVolumes.Sum(v => v.Index.ApproximateBytes);

        lock (_sync)
        {
            if (_disposed)
            {
                DisposeWatchers(extraVolumes);
                return;
            }

            _journalTimer?.Change(Timeout.Infinite, Timeout.Infinite);
            _usingIndexService = false;
            ReplaceVolumes(extraVolumes);
            _fallbackIndex = fallback;

            _totalFiles = fallback.Count + volumeFiles;
            Interlocked.Exchange(ref _approximateBytes, approxBytes);
        }

        Interlocked.Exchange(ref _builtAtTicks, DateTime.Now.Ticks);
        Interlocked.Exchange(ref _buildDurationTicks, stopwatch.Elapsed.Ticks);

        string volumePart = extraVolumes.Count > 0
            ? $" + {volumeFiles:N0} kayıt ({string.Join(", ", extraVolumes.Select(v => v.Drive + ":"))})"
            : string.Empty;
        string readyText = $"{fallback.Count:N0} kayıt (kullanıcı klasörleri · yedek mod){volumePart} · " +
            $"{stopwatch.Elapsed.TotalSeconds:0.0} sn";
        _baseReadyStatus = readyText;

        SetState(IndexState.Hazir, readyText);

        if (extraVolumes.Count > 0)
            StartJournalTimer();
    }

    /// <summary>_sync kilidi altinda cagrilir; artik kullanilmayan izleyicileri kapatir.</summary>
    private void ReplaceVolumes(IReadOnlyList<VolumeState> next)
    {
        foreach (VolumeState old in _volumes)
        {
            if (!next.Contains(old))
                old.Watcher?.Dispose();
        }

        _volumes.Clear();
        _volumes.AddRange(next);
    }

    private static void DisposeWatchers(IEnumerable<VolumeState> volumes)
    {
        foreach (VolumeState volume in volumes)
            volume.Watcher?.Dispose();
    }

    // =====================================================================
    //  Disk onbellegi (binary index cache)
    // =====================================================================

    public static IReadOnlyList<string> ParseExclusions(string? setting)
    {
        if (string.IsNullOrWhiteSpace(setting))
            return [];

        return setting.Split([',', ';'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
    }

    private static void SaveCacheToDisk(List<VolumeState> built)
    {
        if (!AppSettings.Current.EnableIndexDiskCache)
            return;

        string tempPath = AppPaths.IndexCacheFile + ".tmp";
        try
        {
            AppPaths.EnsureCreated();

            using (var stream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
            using (var writer = new BinaryWriter(stream))
            {
                writer.Write(CacheMagic);
                writer.Write(CacheVersion);
                writer.Write(built.Count);

                foreach (VolumeState volume in built)
                {
                    writer.Write((ushort)volume.Drive);
                    writer.Write(volume.IsNtfs);
                    writer.Write(volume.JournalId);
                    writer.Write(volume.NextUsn);
                    volume.Index.WriteTo(writer);
                }
            }

            File.Move(tempPath, AppPaths.IndexCacheFile, overwrite: true);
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
                // Gecici dosya silinemezse bir sonraki yazmada uzerine yazilir.
            }
        }
    }

    public void SaveCacheIfDirty()
    {
        if (_disposed || _fallbackIndex is not null || _usingIndexService)
            return;

        if (Interlocked.Exchange(ref _dirtyJournalChanges, 0) <= 0)
            return;

        List<VolumeState> snapshot;
        lock (_sync)
        {
            if (_disposed || _volumes.Count == 0)
                return;

            snapshot = new List<VolumeState>(_volumes);
        }

        SaveCacheToDisk(snapshot);
    }

    public void ClearDiskCache()
    {
        TryDeleteCacheFile(AppPaths.IndexCacheFile);
        TryDeleteCacheFile(AppPaths.IndexCacheFile + ".tmp");
    }

    private static void TryDeleteCacheFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // Dosya baska bir islem tarafindan kilitliyse sessizce gec.
        }
    }

    public bool TryLoadFromCache(IReadOnlyList<char> expectedDrives)
    {
        if (_disposed)
            return false;

        if (TryConnectIndexService())
            return true;

        if (expectedDrives.Count == 0 ||
            !AppSettings.Current.EnableIndexDiskCache ||
            !File.Exists(AppPaths.IndexCacheFile))
        {
            return false;
        }

        try
        {
            if (!_buildGate.Wait(0))
                return false;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }

        try
        {
            if (_disposed)
                return false;

            var stopwatch = Stopwatch.StartNew();
            var expectedSet = new HashSet<char>(expectedDrives.Count);
            foreach (char drive in expectedDrives)
                expectedSet.Add(char.ToUpperInvariant(drive));

            var loaded = new List<VolumeState>();
            var cachedSet = new HashSet<char>();
            int total = 0;
            long approxBytes = 0;

            using (var stream = new FileStream(AppPaths.IndexCacheFile, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16))
            using (var reader = new BinaryReader(stream))
            {
                uint magic = reader.ReadUInt32();
                int version = reader.ReadInt32();
                int volumeCount = reader.ReadInt32();

                if (magic != CacheMagic || version != CacheVersion || volumeCount <= 0 || volumeCount > 64)
                    return false;

                loaded.Capacity = volumeCount;

                for (int i = 0; i < volumeCount; i++)
                {
                    char drive = char.ToUpperInvariant((char)reader.ReadUInt16());
                    bool isNtfs = reader.ReadBoolean();
                    ulong journalId = reader.ReadUInt64();
                    long nextUsn = reader.ReadInt64();
                    VolumeIndex index = VolumeIndex.ReadFrom(reader);

                    if (char.ToUpperInvariant(index.Drive) != drive || !cachedSet.Add(drive))
                        return false;

                    loaded.Add(new VolumeState
                    {
                        Drive = drive,
                        Index = index,
                        IsNtfs = isNtfs,
                        JournalId = journalId,
                        NextUsn = nextUsn
                    });

                    total += index.Count;
                    approxBytes += index.ApproximateBytes;
                }
            }

            if (!cachedSet.SetEquals(expectedSet))
                return false;

            // NTFS olmayan birimlerin uygulama kapaliyken degisip degismedigi
            // bilinemez: izleyici "kirli" baslar, birim arka planda yeniden taranir.
            for (int i = 0; i < loaded.Count; i++)
            {
                VolumeState v = loaded[i];
                if (v.IsNtfs) continue;

                loaded[i] = new VolumeState
                {
                    Drive = v.Drive,
                    Index = v.Index,
                    IsNtfs = false,
                    Watcher = new DirectoryVolumeWatcher(v.Drive, startDirty: true)
                };
            }

            stopwatch.Stop();

            lock (_sync)
            {
                if (_disposed)
                {
                    DisposeWatchers(loaded);
                    return false;
                }

                _usingIndexService = false;
                _fallbackIndex = null;
                ReplaceVolumes(loaded);

                _totalFiles = total;
                Interlocked.Exchange(ref _approximateBytes, approxBytes);
            }

            Interlocked.Exchange(ref _builtAtTicks, DateTime.Now.Ticks);
            Interlocked.Exchange(ref _buildDurationTicks, stopwatch.Elapsed.Ticks);

            string readyText = $"{total:N0} kayıt (önbellekten) · {loaded.Count} birim · ~{approxBytes / 1024 / 1024:N0} MB";
            _baseReadyStatus = readyText;

            SetState(IndexState.Hazir, readyText);
            Interlocked.Exchange(ref _dirtyJournalChanges, 0);
            StartJournalTimer();

            char[] drivesCopy = expectedDrives.ToArray();
            _ = Task.Run(() => CatchUpCacheFromJournalAsync(drivesCopy));

            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            try
            {
                _buildGate.Release();
            }
            catch (ObjectDisposedException)
            {
                // Dispose sirasinda semafor kapatilmis olabilir.
            }
        }
    }

    private async Task CatchUpCacheFromJournalAsync(IReadOnlyList<char> expectedDrives)
    {
        if (_disposed)
            return;

        RefreshFromJournal();

        bool needsRebuild;
        lock (_sync)
        {
            needsRebuild = !_disposed && _volumes.Any(v => v.IsNtfs && v.JournalWarningActive);
        }

        if (needsRebuild)
            await BuildAsync(expectedDrives).ConfigureAwait(false);
    }

    // =====================================================================
    //  Guncel tutma (USN journal)
    // =====================================================================

    private void StartJournalTimer()
    {
        lock (_sync)
        {
            if (_disposed) return;

            if (_journalTimer is null)
            {
                _journalTimer = new Timer(_ => RefreshFromJournal(), null,
                    TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
            }
            else
            {
                _journalTimer.Change(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
            }
        }
    }

    /// <summary>Son okumadan bu yana olusan dosya degisikliklerini indekse isler.</summary>
    public void RefreshFromJournal()
    {
        if (_disposed || Interlocked.CompareExchange(ref _refreshingJournal, 1, 0) != 0)
            return;

        try
        {
            VolumeState[] snapshot;
            lock (_sync)
            {
                if (_disposed || State != IndexState.Hazir) return;
                snapshot = _volumes.ToArray();
            }

            if (snapshot.Length == 0) return;

            foreach (VolumeState volume in snapshot)
            {
                if (_disposed || State != IndexState.Hazir) return;

                if (!volume.IsNtfs)
                {
                    RefreshDirectoryVolume(volume);
                    continue;
                }

                try
                {
                    long prevMutations = volume.Index.MutationCount;
                    long next = volume.NextUsn;
                    JournalSyncResult syncResult = VolumeIndexer.ApplyJournal(
                        volume.Drive, volume.Index, volume.JournalId, ref next, CancellationToken.None);

                    if (syncResult == JournalSyncResult.Ok)
                    {
                        volume.NextUsn = next;
                        volume.JournalWarningActive = false;

                        long delta = volume.Index.MutationCount - prevMutations;
                        if (delta > 0)
                            Interlocked.Add(ref _dirtyJournalChanges, (int)Math.Min(delta, int.MaxValue));
                    }
                    else if (syncResult is JournalSyncResult.JournalOutOfSync or JournalSyncResult.VolumeUnavailable)
                    {
                        // Journal kesilmis: bir sonraki tam kurmaya kadar eski veriyle devam.
                        volume.JournalWarningActive = true;
                    }
                }
                catch
                {
                    // Tek birimin guncellenememesi aramayi durdurmaz.
                }
            }

            int totalFiles = 0;
            long approxBytes = 0;

            lock (_sync)
            {
                if (_disposed || State != IndexState.Hazir || !_volumes.SequenceEqual(snapshot))
                    return;

                foreach (VolumeState volume in snapshot)
                {
                    totalFiles += volume.Index.Count;
                    approxBytes += volume.Index.ApproximateBytes;
                }

                if (_fallbackIndex is { } fallbackIndex)
                    totalFiles += fallbackIndex.Count;

                _totalFiles = totalFiles;
                Interlocked.Exchange(ref _approximateBytes, approxBytes);
            }

            bool anyWarning = snapshot.Any(v => v.JournalWarningActive);
            string baseStatus = _baseReadyStatus;
            string nextStatus = anyWarning
                ? baseStatus + "  (journal kesildi, yeniden kurma önerilir)"
                : baseStatus;

            if (State == IndexState.Hazir && !string.Equals(StatusText, nextStatus, StringComparison.Ordinal))
                SetState(IndexState.Hazir, nextStatus);

            if (Volatile.Read(ref _dirtyJournalChanges) >= DirtyJournalFlushThreshold)
                SaveCacheIfDirty();
        }
        finally
        {
            Volatile.Write(ref _refreshingJournal, 0);
        }
    }

    /// <summary>
    /// NTFS olmayan birim: izleyici degisiklik bildirdiyse ve degisiklikler
    /// durulduysa birimi yeniden tarar ve indeksi degistirir.
    /// </summary>
    private void RefreshDirectoryVolume(VolumeState volume)
    {
        if (volume.Watcher is not { } watcher || !watcher.ShouldRescan())
            return;

        watcher.BeginRescan();

        try
        {
            VolumeIndexResult result = DirectoryVolumeIndexer.Build(volume.Drive, CancellationToken.None);
            if (result.Error != IndexError.None || result.Index is null)
            {
                // Birim cikarilmis olabilir: eski veriyle devam.
                volume.JournalWarningActive = true;
                watcher.RescanFailed();
                return;
            }

            volume.Index = result.Index;
            volume.JournalWarningActive = false;
            Interlocked.Add(ref _dirtyJournalChanges, DirtyJournalFlushThreshold);
        }
        catch
        {
            watcher.RescanFailed();
        }
    }

    // =====================================================================
    //  Arama
    // =====================================================================

    /// <summary>
    /// Indekste arar. Sorgu bosluklarla ayrilmis terimlere bolunur (hepsi eslesmeli);
    /// "ext:pdf" bicimindeki terim uzanti filtresi olarak yorumlanir.
    /// </summary>
    public List<FileRecord> Search(
        string query,
        int limit,
        CancellationToken ct,
        bool smartRanking = true,
        IReadOnlyList<string>? excludedPaths = null,
        bool enableFuzzy = true)
    {
        var results = new List<FileRecord>();
        if (limit <= 0 || string.IsNullOrWhiteSpace(query)) return results;

        ct.ThrowIfCancellationRequested();

        ParsedQuery parsed = QueryParser.Parse(query);
        if (parsed.OnlyFolders && parsed.OnlyFiles) return results;

        if (AppSettings.Current.PreferIndexService &&
            IndexServiceClient.TrySearch(query, limit, smartRanking, excludedPaths, enableFuzzy, out List<FileRecord>? svcHits))
        {
            _usingIndexService = true;
            return FilterRecords(svcHits!, parsed, limit);
        }

        _usingIndexService = false;
        if (!IsReady) return results;

        if (parsed.IncludeTerms.Length == 0 &&
            parsed.Extensions.Length == 0 &&
            !parsed.OnlyFolders &&
            !parsed.OnlyFiles &&
            !parsed.HasMetadataFilters)
        {
            return results;
        }

        string? singleExtension = parsed.Extensions.Length == 1
            ? parsed.Extensions[0].TrimStart('.')
            : null;

        if (_fallbackIndex is { } fallback)
        {
            bool hasPostFilters = parsed.ExcludeTerms.Length > 0 ||
                                  parsed.OnlyFolders ||
                                  parsed.OnlyFiles ||
                                  parsed.Extensions.Length > 1;
            int fetchLimit = hasPostFilters ? Math.Min(limit * 4, 4096) : limit;
            List<FileRecord> fallbackHits = fallback.Search(
                parsed.IncludeTerms, singleExtension, fetchLimit, NameScore, smartRanking, ct, excludedPaths, enableFuzzy);

            VolumeState[] extraVolumes;
            lock (_sync) extraVolumes = _volumes.ToArray();

            if (extraVolumes.Length == 0)
                return FilterRecords(fallbackHits, parsed, limit);

            // Yedek mod + NTFS olmayan birimler: sonuclar ad puanina gore birlestirilir.
            var merged = new List<(FileRecord Record, int Score)>(fallbackHits.Count);
            foreach (FileRecord record in fallbackHits)
                merged.Add((record, NameScore(record.FileName, parsed.IncludeTerms)));

            foreach (VolumeState volume in extraVolumes)
            {
                ct.ThrowIfCancellationRequested();
                merged.AddRange(volume.Index.SearchTop(
                    parsed.IncludeTerms, singleExtension, fetchLimit, NameScore, ct, excludedPaths,
                    enableFuzzy, parsed.ExcludeTerms, parsed.OnlyFolders, parsed.OnlyFiles));
            }

            IEnumerable<(FileRecord Record, int Score)> ordered = smartRanking
                ? merged.OrderByDescending(x => x.Score)
                : merged;
            return FilterRecords(ordered.Select(x => x.Record).ToList(), parsed, limit);
        }

        VolumeState[] snapshot;
        lock (_sync) snapshot = _volumes.ToArray();

        int perVolumeLimit = parsed.Extensions.Length > 1 ? Math.Min(limit * 4, 4096) : limit;

        if (!smartRanking)
        {
            foreach (VolumeState volume in snapshot)
            {
                ct.ThrowIfCancellationRequested();

                int remaining = perVolumeLimit - results.Count;
                if (remaining <= 0) break;

                results.AddRange(volume.Index.SearchInOrder(
                    parsed.IncludeTerms,
                    singleExtension,
                    remaining,
                    ct,
                    excludedPaths,
                    parsed.ExcludeTerms,
                    parsed.OnlyFolders,
                    parsed.OnlyFiles));
                if (results.Count >= perVolumeLimit) break;
            }

            return parsed.Extensions.Length > 1
                ? FilterRecords(results, parsed, limit)
                : results;
        }

        var scored = new List<(FileRecord Record, int Score)>();

        foreach (VolumeState volume in snapshot)
        {
            ct.ThrowIfCancellationRequested();

            List<(FileRecord Record, int Score)> volumeHits = volume.Index.SearchTop(
                parsed.IncludeTerms,
                singleExtension,
                perVolumeLimit,
                NameScore,
                ct,
                excludedPaths,
                enableFuzzy,
                parsed.ExcludeTerms,
                parsed.OnlyFolders,
                parsed.OnlyFiles);

            scored.AddRange(volumeHits);
        }

        foreach ((FileRecord record, int _) in scored.OrderByDescending(x => x.Score))
        {
            ct.ThrowIfCancellationRequested();

            if (parsed.Extensions.Length > 1 && !MatchesAnyExtension(record.FileName, parsed.Extensions))
                continue;

            results.Add(record);
            if (results.Count >= limit)
                break;
        }

        return results;
    }

    private static List<FileRecord> FilterRecords(List<FileRecord> records, ParsedQuery parsed, int limit)
    {
        bool needsFilter = parsed.OnlyFolders ||
                           parsed.OnlyFiles ||
                           parsed.ExcludeTerms.Length > 0 ||
                           parsed.Extensions.Length > 1;

        if (!needsFilter)
            return records.Count <= limit ? records : records.GetRange(0, limit);

        var filtered = new List<FileRecord>(Math.Min(limit, records.Count));
        foreach (FileRecord record in records)
        {
            if (parsed.OnlyFolders && !record.IsFolder) continue;
            if (parsed.OnlyFiles && record.IsFolder) continue;
            if (parsed.Extensions.Length > 1 && !MatchesAnyExtension(record.FileName, parsed.Extensions)) continue;
            if (MatchesAnyExcludeTerm(record.FileName, record.FullPath, parsed.ExcludeTerms)) continue;

            filtered.Add(record);
            if (filtered.Count >= limit)
                break;
        }

        return filtered;
    }

    private static bool MatchesAnyExcludeTerm(string fileName, string fullPath, string[] excludeTerms)
    {
        foreach (string term in excludeTerms)
        {
            if (term.Length == 0) continue;
            if (TextFold.Contains(fileName, term) || TextFold.Contains(fullPath, term))
                return true;
        }

        return false;
    }

    private static bool MatchesAnyExtension(string fileName, string[] extensions)
    {
        string? ext = Path.GetExtension(fileName);
        if (string.IsNullOrEmpty(ext))
            return false;

        string foldedExt = TextFold.Fold(ext);
        foreach (string candidate in extensions)
        {
            if (string.Equals(foldedExt, candidate, StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    /// <summary>Yol cozumu yapmadan, yalnizca dosya adina bakan on puanlama.</summary>
    private static int NameScore(ReadOnlySpan<char> name, string[] terms)
    {
        int score = 0;

        int dot = name.LastIndexOf('.');
        ReadOnlySpan<char> stem = dot > 0 ? name[..dot] : name;

        foreach (string term in terms)
        {
            if (name.Length == term.Length && StartsWithIgnoreCase(name, term)) score += 450;
            else if (stem.Length == term.Length && StartsWithIgnoreCase(stem, term)) score += 400;
            else if (StartsWithIgnoreCase(name, term)) score += 200;
        }

        // Kisa isim = daha alakali.
        score -= Math.Min(name.Length, 120);

        if (dot > 0)
        {
            ReadOnlySpan<char> ext = name[(dot + 1)..];
            if (ext.Equals("lnk", StringComparison.OrdinalIgnoreCase)) score += 220;
            else if (ext.Equals("exe", StringComparison.OrdinalIgnoreCase)) score += 200;
        }

        return score;
    }

    private static bool StartsWithIgnoreCase(ReadOnlySpan<char> value, string prefix) =>
        TextFold.StartsWith(value, prefix);

    // =====================================================================
    //  Durum
    // =====================================================================

    private void SetState(IndexState state, string text)
    {
        _state = state;
        _statusText = text;
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        lock (_sync)
        {
            _journalTimer?.Dispose();
            _journalTimer = null;
            _fallbackIndex = null;
            DisposeWatchers(_volumes);
        }

        lock (_ctsSync)
        {
            _buildCts?.Cancel();
            _buildCts?.Dispose();
            _buildCts = null;
        }

        try
        {
            _buildGate.Dispose();
        }
        catch (ObjectDisposedException)
        {
            // Zaten kapatilmis.
        }
    }
}
