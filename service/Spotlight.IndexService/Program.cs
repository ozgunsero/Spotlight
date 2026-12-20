using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text;
using System.Text.Json;
using Spotlight.Services;
using Spotlight.Services.Indexing;

namespace Spotlight.IndexService;

internal static class Program
{
    public static int Main(string[] args)
    {
        bool consoleMode = args.Any(a =>
            string.Equals(a, "--console", StringComparison.OrdinalIgnoreCase));

        if (consoleMode)
        {
            RunConsole();
            return 0;
        }

        ServiceBase.Run(new SpotlightWindowsService());
        return 0;
    }

    private static void RunConsole()
    {
        using var exitEvent = new ManualResetEventSlim(false);
        using var engine = new IndexServiceEngine(logToConsole: true);

        ConsoleCancelEventHandler cancelHandler = (_, e) =>
        {
            e.Cancel = true;
            exitEvent.Set();
        };

        Console.CancelKeyPress += cancelHandler;
        try
        {
            Console.WriteLine($"[Spotlight.IndexService] Konsol modu baslatildi. Kanal: \\\\.\\pipe\\{IndexIpcProtocol.PipeName}");
            Console.WriteLine("[Spotlight.IndexService] Durdurmak icin Ctrl+C basin.");
            engine.Start();
            exitEvent.Wait();
        }
        finally
        {
            Console.CancelKeyPress -= cancelHandler;
            engine.Stop();
        }
    }
}

internal sealed class SpotlightWindowsService : ServiceBase
{
    private IndexServiceEngine? _engine;

    public SpotlightWindowsService()
    {
        ServiceName = "SpotlightIndexService";
        CanStop = true;
        CanShutdown = true;
    }

    protected override void OnStart(string[] args)
    {
        _engine = new IndexServiceEngine(logToConsole: false);
        _engine.Start();
    }

    protected override void OnStop()
    {
        StopEngine();
    }

    protected override void OnShutdown()
    {
        StopEngine();
    }

    private void StopEngine()
    {
        IndexServiceEngine? engine = Interlocked.Exchange(ref _engine, null);
        engine?.Stop();
        engine?.Dispose();
    }
}

internal sealed class IndexServiceEngine : IDisposable
{
    private sealed class VolumeState
    {
        public required char Drive { get; init; }
        public required VolumeIndex Index { get; set; }
        public bool IsNtfs { get; init; } = true;
        public DirectoryVolumeWatcher? Watcher { get; init; }
        public ulong JournalId { get; set; }
        public long NextUsn { get; set; }
        public bool JournalWarningActive { get; set; }
    }

    private readonly bool _logToConsole;
    private readonly List<VolumeState> _volumes = new();
    private readonly SemaphoreSlim _buildGate = new(1, 1);
    private readonly object _sync = new();
    private readonly object _ctsSync = new();
    private readonly PipeSecurity _pipeSecurity = CreatePipeSecurity();

    private CancellationTokenSource? _shutdownCts;
    private CancellationTokenSource? _buildCts;
    private Timer? _journalTimer;
    private Task? _pipeTask;

    private int _refreshingJournal;
    private volatile bool _disposed;
    private volatile bool _ready;
    private volatile string _baseReadyStatus = string.Empty;
    private volatile string _statusText = "İndeks kuruluyor…";
    private volatile int _totalFiles;
    private long _approximateBytes;

    public IndexServiceEngine(bool logToConsole)
    {
        _logToConsole = logToConsole;
    }

    public void Start()
    {
        if (_disposed) return;

        _shutdownCts = new CancellationTokenSource();
        CancellationToken token = _shutdownCts.Token;

        _pipeTask = Task.Run(() => PipeAcceptLoopAsync(token), CancellationToken.None);
        _ = Task.Run(() => RebuildAsync(token), CancellationToken.None);
    }

    public void Stop()
    {
        if (_disposed) return;

        lock (_sync)
        {
            _journalTimer?.Change(Timeout.Infinite, Timeout.Infinite);
        }

        lock (_ctsSync)
        {
            try { _buildCts?.Cancel(); } catch { }
        }

        try { _shutdownCts?.Cancel(); } catch { }

        try
        {
            _pipeTask?.Wait(TimeSpan.FromSeconds(2));
        }
        catch
        {
            // Kapanis sirasinda yoksay.
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        Stop();

        lock (_sync)
        {
            _journalTimer?.Dispose();
            _journalTimer = null;
            foreach (VolumeState v in _volumes) v.Watcher?.Dispose();
        }

        lock (_ctsSync)
        {
            _buildCts?.Dispose();
            _buildCts = null;
        }

        _shutdownCts?.Dispose();
        _shutdownCts = null;

        try
        {
            _buildGate.Dispose();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    // =====================================================================
    //  Indeks kurma & USN journal
    // =====================================================================

    private async Task RebuildAsync(CancellationToken serviceCt)
    {
        if (_disposed || serviceCt.IsCancellationRequested) return;

        lock (_ctsSync)
        {
            try { _buildCts?.Cancel(); } catch { }
        }

        try
        {
            await _buildGate.WaitAsync(serviceCt).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        if (_disposed || serviceCt.IsCancellationRequested)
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
                _buildCts = CancellationTokenSource.CreateLinkedTokenSource(serviceCt);
                token = _buildCts.Token;
            }

            await BuildAllDrivesAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (!_disposed && !_ready)
                _statusText = "İndeks kurma iptal edildi.";
        }
        catch (Exception ex)
        {
            if (!_disposed)
            {
                _statusText = "İndeks hatası: " + ex.Message;
                Log(_statusText);
            }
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
            }
        }
    }

    private async Task BuildAllDrivesAsync(CancellationToken token)
    {
        _statusText = "İndeks kuruluyor…";
        Log(_statusText);

        var stopwatch = Stopwatch.StartNew();
        List<char> drives = DriveDetection.DetectIndexableDrives();
        var built = new List<VolumeState>(drives.Count);
        int total = 0;

        foreach (char drive in drives)
        {
            token.ThrowIfCancellationRequested();

            char captured = drive;
            DirectoryVolumeWatcher? watcher = DriveDetection.IsNtfs(captured)
                ? null
                : new DirectoryVolumeWatcher(captured, startDirty: false);

            VolumeIndexResult result;
            bool isNtfs;
            try
            {
                (result, isNtfs) = await Task.Run(
                    () => AnyVolumeIndexer.Build(captured, token,
                        progress => _statusText = $"{captured}: indeksleniyor — {total + progress:N0} kayıt"),
                    token).ConfigureAwait(false);
            }
            catch
            {
                watcher?.Dispose();
                foreach (VolumeState v in built) v.Watcher?.Dispose();
                throw;
            }

            if (isNtfs && watcher is not null)
            {
                watcher.Dispose();
                watcher = null;
            }

            if (result.Error != IndexError.None || result.Index is null)
            {
                watcher?.Dispose();
                Log($"{captured}: indekslenemedi ({result.Error}).");
                continue;
            }

            if (!isNtfs)
                watcher ??= new DirectoryVolumeWatcher(captured, startDirty: true);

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

        stopwatch.Stop();

        if (built.Count == 0)
        {
            _ready = false;
            _statusText = "Hiçbir birim indekslenemedi.";
            Log(_statusText);
            return;
        }

        long approxBytes = built.Sum(v => v.Index.ApproximateBytes);

        lock (_sync)
        {
            if (_disposed)
            {
                foreach (VolumeState v in built) v.Watcher?.Dispose();
                return;
            }

            foreach (VolumeState old in _volumes) old.Watcher?.Dispose();
            _volumes.Clear();
            _volumes.AddRange(built);
            _totalFiles = total;
            Interlocked.Exchange(ref _approximateBytes, approxBytes);
        }

        string readyText = $"{total:N0} kayıt · {built.Count} birim · " +
            $"{stopwatch.Elapsed.TotalSeconds:0.0} sn · ~{approxBytes / 1024 / 1024:N0} MB";
        _baseReadyStatus = readyText;
        _statusText = readyText;
        _ready = true;

        Log("Hazir: " + readyText);
        StartJournalTimer();
    }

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

    private static void RefreshDirectoryVolume(VolumeState volume)
    {
        if (volume.Watcher is not { } watcher || !watcher.ShouldRescan())
            return;

        watcher.BeginRescan();

        try
        {
            VolumeIndexResult result = DirectoryVolumeIndexer.Build(volume.Drive, CancellationToken.None);
            if (result.Error != IndexError.None || result.Index is null)
            {
                volume.JournalWarningActive = true;
                watcher.RescanFailed();
                return;
            }

            volume.Index = result.Index;
            volume.JournalWarningActive = false;
        }
        catch
        {
            watcher.RescanFailed();
        }
    }

    private void RefreshFromJournal()
    {
        if (_disposed || !_ready || Interlocked.CompareExchange(ref _refreshingJournal, 1, 0) != 0)
            return;

        try
        {
            VolumeState[] snapshot;
            lock (_sync)
            {
                if (_disposed || !_ready) return;
                snapshot = _volumes.ToArray();
            }

            if (snapshot.Length == 0) return;

            foreach (VolumeState volume in snapshot)
            {
                if (_disposed || !_ready) return;

                if (!volume.IsNtfs)
                {
                    RefreshDirectoryVolume(volume);
                    continue;
                }

                try
                {
                    long next = volume.NextUsn;
                    JournalSyncResult syncResult = VolumeIndexer.ApplyJournal(
                        volume.Drive, volume.Index, volume.JournalId, ref next, CancellationToken.None);

                    if (syncResult == JournalSyncResult.Ok)
                    {
                        volume.NextUsn = next;
                        volume.JournalWarningActive = false;
                    }
                    else if (syncResult is JournalSyncResult.JournalOutOfSync or JournalSyncResult.VolumeUnavailable)
                    {
                        volume.JournalWarningActive = true;
                    }
                }
                catch
                {
                    // Tek birimin guncellenememesi digerlerini durdurmaz.
                }
            }

            int totalFiles = 0;
            long approxBytes = 0;

            lock (_sync)
            {
                if (_disposed || !_ready || !_volumes.SequenceEqual(snapshot))
                    return;

                foreach (VolumeState volume in snapshot)
                {
                    totalFiles += volume.Index.Count;
                    approxBytes += volume.Index.ApproximateBytes;
                }

                _totalFiles = totalFiles;
                Interlocked.Exchange(ref _approximateBytes, approxBytes);
            }

            bool anyWarning = snapshot.Any(v => v.JournalWarningActive);
            string baseStatus = _baseReadyStatus;
            _statusText = anyWarning
                ? baseStatus + "  (journal kesildi, yeniden kurma önerilir)"
                : baseStatus;
        }
        finally
        {
            Volatile.Write(ref _refreshingJournal, 0);
        }
    }

    // =====================================================================
    //  Named Pipe IPC sunucusu
    // =====================================================================

    private static PipeSecurity CreatePipeSecurity()
    {
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null),
            PipeAccessRights.ReadWrite,
            AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl,
            AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            PipeAccessRights.FullControl,
            AccessControlType.Allow));
        return security;
    }

    private async Task PipeAcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = null;
            try
            {
                pipe = NamedPipeServerStreamAcl.Create(
                    IndexIpcProtocol.PipeName,
                    PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous,
                    0,
                    0,
                    _pipeSecurity);

                await pipe.WaitForConnectionAsync(ct).ConfigureAwait(false);

                NamedPipeServerStream connected = pipe;
                pipe = null;
                _ = Task.Run(() => HandleClientAsync(connected, ct), CancellationToken.None);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                pipe?.Dispose();
                break;
            }
            catch
            {
                pipe?.Dispose();
                try
                {
                    await Task.Delay(100, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }

    private async Task HandleClientAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        using (pipe)
        {
            try
            {
                using var reader = new StreamReader(pipe, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
                using var writer = new StreamWriter(pipe, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), leaveOpen: true)
                {
                    AutoFlush = true
                };

                string? line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(line))
                    return;

                IndexIpcRequest? request = JsonSerializer.Deserialize<IndexIpcRequest>(line, ProtocolJsonOptions);
                IndexIpcResponse response = DispatchRequest(request, ct);

                string replyJson = JsonSerializer.Serialize(response, ProtocolJsonOptions);
                await writer.WriteLineAsync(replyJson.AsMemory(), ct).ConfigureAwait(false);
            }
            catch
            {
                // Istemci baglantiyi erken kapattiysa sessizce cik.
            }
        }
    }

    private static readonly JsonSerializerOptions ProtocolJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private IndexIpcResponse DispatchRequest(IndexIpcRequest? request, CancellationToken ct)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.Op))
            return CreateStatusResponse(ok: false, statusOverride: "Geçersiz istek.");

        switch (request.Op.ToLowerInvariant())
        {
            case "status":
                return CreateStatusResponse(ok: true);

            case "rebuild":
                if (_shutdownCts is { IsCancellationRequested: false } cts)
                    _ = Task.Run(() => RebuildAsync(cts.Token), CancellationToken.None);
                return CreateStatusResponse(ok: true);

            case "search":
                if (!_ready)
                    return CreateStatusResponse(ok: true);

                List<FileRecord> hits = Search(
                    request.Query ?? string.Empty,
                    Math.Clamp(request.Limit, 0, 2000),
                    ct,
                    request.SmartRanking,
                    request.ExcludedPaths,
                    request.EnableFuzzy);

                return new IndexIpcResponse(
                    Ok: true,
                    Ready: true,
                    StatusText: _statusText,
                    TotalFiles: _totalFiles,
                    ApproximateBytes: Interlocked.Read(ref _approximateBytes),
                    Hits: hits.ToArray());

            default:
                return CreateStatusResponse(ok: false, statusOverride: "Bilinmeyen işlem.");
        }
    }

    private IndexIpcResponse CreateStatusResponse(bool ok, string? statusOverride = null)
    {
        VolumeStatDto[] volumes;
        lock (_sync)
        {
            volumes = new VolumeStatDto[_volumes.Count];
            for (int i = 0; i < _volumes.Count; i++)
            {
                VolumeState v = _volumes[i];
                volumes[i] = new VolumeStatDto(v.Drive, v.Index.Count, v.Index.ApproximateBytes, v.JournalWarningActive);
            }
        }

        return new IndexIpcResponse(
            Ok: ok,
            Ready: _ready,
            StatusText: statusOverride ?? _statusText,
            TotalFiles: _totalFiles,
            ApproximateBytes: Interlocked.Read(ref _approximateBytes),
            Volumes: volumes);
    }

    // =====================================================================
    //  Arama
    // =====================================================================

    private List<FileRecord> Search(
        string query,
        int limit,
        CancellationToken ct,
        bool smartRanking,
        IReadOnlyList<string>? excludedPaths,
        bool enableFuzzy)
    {
        var results = new List<FileRecord>();
        if (!_ready || limit <= 0 || string.IsNullOrWhiteSpace(query))
            return results;

        (string[] terms, string? extension) = ParseQuery(query);
        if (terms.Length == 0 && extension is null)
            return results;

        VolumeState[] snapshot;
        lock (_sync) snapshot = _volumes.ToArray();

        if (!smartRanking)
        {
            foreach (VolumeState volume in snapshot)
            {
                ct.ThrowIfCancellationRequested();

                int remaining = limit - results.Count;
                if (remaining <= 0) break;

                results.AddRange(volume.Index.SearchInOrder(terms, extension, remaining, ct, excludedPaths));
                if (results.Count >= limit) break;
            }

            return results;
        }

        var scored = new List<(FileRecord Record, int Score)>();

        foreach (VolumeState volume in snapshot)
        {
            ct.ThrowIfCancellationRequested();

            List<(FileRecord Record, int Score)> volumeHits =
                volume.Index.SearchTop(terms, extension, limit, NameScore, ct, excludedPaths, enableFuzzy);

            scored.AddRange(volumeHits);
        }

        foreach ((FileRecord record, int _) in scored.OrderByDescending(x => x.Score).Take(limit))
        {
            ct.ThrowIfCancellationRequested();
            results.Add(record);
        }

        return results;
    }

    private static (string[] Terms, string? Extension) ParseQuery(string query)
    {
        var terms = new List<string>();
        string? extension = null;

        foreach (string part in query.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part.StartsWith("ext:", StringComparison.OrdinalIgnoreCase))
            {
                string value = part[4..].Trim('.');
                if (value.Length > 0) extension = TextFold.Fold(value);
                continue;
            }

            if (part.StartsWith("*.", StringComparison.Ordinal) && part.Length > 2)
            {
                extension = TextFold.Fold(part[2..]);
                continue;
            }

            terms.Add(TextFold.Fold(part));
        }

        return (terms.ToArray(), extension);
    }

    private static int NameScore(ReadOnlySpan<char> name, string[] terms)
    {
        int score = 0;

        int dot = name.LastIndexOf('.');
        ReadOnlySpan<char> stem = dot > 0 ? name[..dot] : name;

        foreach (string term in terms)
        {
            if (name.Length == term.Length && TextFold.StartsWith(name, term)) score += 450;
            else if (stem.Length == term.Length && TextFold.StartsWith(stem, term)) score += 400;
            else if (TextFold.StartsWith(name, term)) score += 200;
        }

        score -= Math.Min(name.Length, 120);

        if (dot > 0)
        {
            ReadOnlySpan<char> ext = name[(dot + 1)..];
            if (ext.Equals("lnk", StringComparison.OrdinalIgnoreCase)) score += 220;
            else if (ext.Equals("exe", StringComparison.OrdinalIgnoreCase)) score += 200;
        }

        return score;
    }

    private void Log(string message)
    {
        if (_logToConsole)
            Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] {message}");
    }
}
