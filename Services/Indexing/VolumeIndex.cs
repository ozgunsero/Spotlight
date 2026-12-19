using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace Spotlight.Services.Indexing;

public delegate int NameScorer(ReadOnlySpan<char> name, string[] foldedTerms);

/// <summary>
/// Tek bir NTFS biriminin bellek ici dosya indeksi.
///
/// Bellek dostu olmasi icin klasik nesne listesi yerine "diziler demeti"
/// (struct-of-arrays) kullanilir: isimler tek bir buyuk char tamponunda ardisik
/// durur, kayitlar yalnizca (baslangic, uzunluk) tutar. Boylece milyonlarca dosya
/// icin nesne basi GC yuku ve parcalanma olusmaz.
/// </summary>
public sealed class VolumeIndex
{
    private const int MaxPathDepth = 256;

    private ulong[] _frn;
    private ulong[] _parent;
    private int[] _nameStart;
    private ushort[] _nameLength;
    private bool[] _isDirectory;

    private char[] _names;
    private int _nameCursor;
    private int _slotCount;
    private int _deadSlots;
    private long _deadChars;
    private int[][]? _firstCharBuckets;
    private long _mutationCount;

    private readonly Dictionary<ulong, int> _byFrn;

    /// <summary>
    /// Journal guncellemeleri ile aramalar ayni anda calisabildigi icin
    /// mutasyon ve tarama bu kilit altinda yapilir. Kurma asamasi (Add) yayina
    /// alinmadan once tek thread'de kostugu icin kilitsizdir.
    /// </summary>
    private readonly object _sync = new();

    public char Drive { get; }
    public ulong RootFrn { get; internal set; }
    public int Count
    {
        get
        {
            lock (_sync) return _byFrn.Count;
        }
    }

    public long MutationCount
    {
        get
        {
            lock (_sync) return _mutationCount;
        }
    }

    /// <summary>Yaklasik bellek kullanimi (bayt).</summary>
    public long ApproximateBytes
    {
        get
        {
            lock (_sync)
            {
                return (long)_frn.Length * 8
                     + (long)_parent.Length * 8
                     + (long)_nameStart.Length * 4
                     + (long)_nameLength.Length * 2
                     + (long)_isDirectory.Length
                     + (long)_names.Length * 2
                     + (long)_byFrn.Count * 28;
            }
        }
    }

    public VolumeIndex(char drive, int capacity = 1 << 16)
    {
        Drive = char.ToUpperInvariant(drive);

        _frn = new ulong[capacity];
        _parent = new ulong[capacity];
        _nameStart = new int[capacity];
        _nameLength = new ushort[capacity];
        _isDirectory = new bool[capacity];
        _names = new char[capacity * 16];
        _byFrn = new Dictionary<ulong, int>(capacity);
    }

    private VolumeIndex(char drive, ulong rootFrn, int slotCount, int nameCursor)
    {
        Drive = char.ToUpperInvariant(drive);
        RootFrn = rootFrn;
        _slotCount = slotCount;
        _nameCursor = nameCursor;

        int slotAlloc = Math.Max(slotCount, 1);
        int nameAlloc = Math.Max(nameCursor, 1);

        _frn = new ulong[slotAlloc];
        _parent = new ulong[slotAlloc];
        _nameStart = new int[slotAlloc];
        _nameLength = new ushort[slotAlloc];
        _isDirectory = new bool[slotAlloc];
        _names = new char[nameAlloc];
        _byFrn = new Dictionary<ulong, int>(slotCount);
    }

    // =====================================================================
    //  Ikili onbellek (disk cache)
    // =====================================================================

    public void WriteTo(BinaryWriter writer)
    {
        lock (_sync)
        {
            if (_deadSlots > 0)
                CompactDeadEntries();

            writer.Write((ushort)Drive);
            writer.Write(RootFrn);
            writer.Write(_slotCount);
            writer.Write(_nameCursor);

            if (_slotCount > 0)
            {
                writer.Write(MemoryMarshal.AsBytes(_frn.AsSpan(0, _slotCount)));
                writer.Write(MemoryMarshal.AsBytes(_parent.AsSpan(0, _slotCount)));
                writer.Write(MemoryMarshal.AsBytes(_nameStart.AsSpan(0, _slotCount)));
                writer.Write(MemoryMarshal.AsBytes(_nameLength.AsSpan(0, _slotCount)));
                writer.Write(MemoryMarshal.AsBytes(_isDirectory.AsSpan(0, _slotCount)));
            }

            if (_nameCursor > 0)
            {
                writer.Write(MemoryMarshal.AsBytes(_names.AsSpan(0, _nameCursor)));
            }
        }
    }

    public static VolumeIndex ReadFrom(BinaryReader reader)
    {
        char drive = (char)reader.ReadUInt16();
        ulong rootFrn = reader.ReadUInt64();
        int slotCount = reader.ReadInt32();
        int nameCursor = reader.ReadInt32();

        if (slotCount < 0 || nameCursor < 0 ||
            (long)slotCount * 8 > Array.MaxLength ||
            (long)nameCursor * 2 > Array.MaxLength)
        {
            throw new InvalidDataException("Invalid VolumeIndex header in cache.");
        }

        var index = new VolumeIndex(drive, rootFrn, slotCount, nameCursor);

        if (slotCount > 0)
        {
            ReadSpanExactly(reader, MemoryMarshal.AsBytes(index._frn.AsSpan(0, slotCount)));
            ReadSpanExactly(reader, MemoryMarshal.AsBytes(index._parent.AsSpan(0, slotCount)));
            ReadSpanExactly(reader, MemoryMarshal.AsBytes(index._nameStart.AsSpan(0, slotCount)));
            ReadSpanExactly(reader, MemoryMarshal.AsBytes(index._nameLength.AsSpan(0, slotCount)));
            ReadSpanExactly(reader, MemoryMarshal.AsBytes(index._isDirectory.AsSpan(0, slotCount)));
        }

        if (nameCursor > 0)
        {
            ReadSpanExactly(reader, MemoryMarshal.AsBytes(index._names.AsSpan(0, nameCursor)));
        }

        for (int i = 0; i < slotCount; i++)
        {
            ushort len = index._nameLength[i];
            if (len == 0) continue;

            int start = index._nameStart[i];
            if ((uint)start > (uint)nameCursor || (long)start + len > nameCursor)
                throw new InvalidDataException("Corrupt name offset/length in VolumeIndex cache.");

            index._byFrn[index._frn[i]] = i;
        }

        return index;
    }

    private static void ReadSpanExactly(BinaryReader reader, Span<byte> destination)
    {
        while (!destination.IsEmpty)
        {
            int read = reader.Read(destination);
            if (read <= 0)
                throw new EndOfStreamException("Unexpected end of VolumeIndex cache stream.");

            destination = destination[read..];
        }
    }

    // =====================================================================
    //  Kurma
    // =====================================================================

    /// <summary>Yalnizca kurma asamasinda (tek thread) cagrilir.</summary>
    public void Add(ulong frn, ulong parentFrn, ReadOnlySpan<char> name, bool isDirectory)
    {
        if (_byFrn.TryGetValue(frn, out int oldIndex) && _nameLength[oldIndex] > 0)
        {
            _deadChars += _nameLength[oldIndex];
            _nameLength[oldIndex] = 0;
            _deadSlots++;
        }

        int storedLen = Math.Min(name.Length, ushort.MaxValue);
        if (_slotCount == _frn.Length) GrowRecords();
        if ((long)_nameCursor + storedLen > _names.Length) GrowNames(storedLen);

        name[..storedLen].CopyTo(_names.AsSpan(_nameCursor));

        _frn[_slotCount] = frn;
        _parent[_slotCount] = parentFrn;
        _nameStart[_slotCount] = _nameCursor;
        _nameLength[_slotCount] = (ushort)storedLen;
        _isDirectory[_slotCount] = isDirectory;

        _byFrn[frn] = _slotCount;
        _nameCursor += storedLen;
        _slotCount++;
        _firstCharBuckets = null;
    }

    private void GrowRecords()
    {
        int current = _frn.Length;
        if (current >= Array.MaxLength)
            throw new InvalidOperationException("VolumeIndex record capacity reached Array.MaxLength.");

        int size = (int)Math.Min((long)current * 2, Array.MaxLength);
        if (size == 0) size = 1;

        Array.Resize(ref _frn, size);
        Array.Resize(ref _parent, size);
        Array.Resize(ref _nameStart, size);
        Array.Resize(ref _nameLength, size);
        Array.Resize(ref _isDirectory, size);
    }

    private void GrowNames(int needed)
    {
        long required = (long)_nameCursor + needed;
        if (required > Array.MaxLength)
            throw new InvalidOperationException("VolumeIndex name buffer capacity exceeded Array.MaxLength.");

        long doubled = (long)_names.Length * 2;
        int size = (int)Math.Min(Math.Max(doubled, required), Array.MaxLength);
        Array.Resize(ref _names, size);
    }

    /// <summary>
    /// Journal'dan gelen yeni/degismis kayit. Var olan kayit "mezar tasi" yapilip
    /// yenisi sona eklenir; isimler ardisik tamponda durdugu icin yerinde
    /// degistirme guvenli degildir.
    /// </summary>
    public void AddOrUpdate(ulong frn, ulong parentFrn, ReadOnlySpan<char> name, bool isDirectory)
    {
        lock (_sync)
        {
            if (_byFrn.TryGetValue(frn, out int existing) && _nameLength[existing] > 0)
            {
                _deadChars += _nameLength[existing];
                _nameLength[existing] = 0;
                _deadSlots++;
            }

            Add(frn, parentFrn, name, isDirectory);
            _mutationCount++;
            _firstCharBuckets = null;
            CompactDeadEntriesIfNeeded();
        }
    }

    /// <summary>Kaydi aramadan dusurur (isim uzunlugu 0 = mezar tasi).</summary>
    public void Remove(ulong frn)
    {
        lock (_sync)
        {
            if (!_byFrn.Remove(frn, out int existing)) return;
            if (_nameLength[existing] > 0)
            {
                _deadChars += _nameLength[existing];
                _nameLength[existing] = 0;
                _deadSlots++;
            }

            _mutationCount++;
            _firstCharBuckets = null;
            CompactDeadEntriesIfNeeded();
        }
    }

    private void CompactDeadEntriesIfNeeded()
    {
        if ((_deadSlots >= 16_384 && (long)_deadSlots * 4 >= _slotCount) ||
            (_deadChars >= 16L * 1024 * 1024 && _deadChars * 3 >= _nameCursor))
        {
            CompactDeadEntries();
        }
    }

    private void CompactDeadEntries()
    {
        int liveCount = 0;
        long liveCharsLong = 0;
        for (int i = 0; i < _slotCount; i++)
        {
            ushort len = _nameLength[i];
            if (len > 0)
            {
                liveCount++;
                liveCharsLong += len;
            }
        }

        int liveChars = (int)liveCharsLong;

        var newFrn = new ulong[liveCount];
        var newParent = new ulong[liveCount];
        var newNameStart = new int[liveCount];
        var newNameLength = new ushort[liveCount];
        var newIsDirectory = new bool[liveCount];
        var newNames = new char[liveChars];

        _byFrn.Clear();
        _byFrn.EnsureCapacity(liveCount);

        int dstSlot = 0;
        int dstChar = 0;
        for (int i = 0; i < _slotCount; i++)
        {
            ushort len = _nameLength[i];
            if (len == 0) continue;

            ulong frn = _frn[i];
            newFrn[dstSlot] = frn;
            newParent[dstSlot] = _parent[i];
            newNameStart[dstSlot] = dstChar;
            newNameLength[dstSlot] = len;
            newIsDirectory[dstSlot] = _isDirectory[i];

            _names.AsSpan(_nameStart[i], len).CopyTo(newNames.AsSpan(dstChar));
            _byFrn[frn] = dstSlot;

            dstSlot++;
            dstChar += len;
        }

        _frn = newFrn;
        _parent = newParent;
        _nameStart = newNameStart;
        _nameLength = newNameLength;
        _isDirectory = newIsDirectory;
        _names = newNames;

        _slotCount = dstSlot;
        _nameCursor = dstChar;
        _deadSlots = 0;
        _deadChars = 0;
        _firstCharBuckets = null;
    }

    /// <summary>Kurma bitince fazladan ayrilan yeri geri verir.</summary>
    public void Compact()
    {
        lock (_sync)
        {
            if (_deadSlots > 0)
            {
                CompactDeadEntries();
                return;
            }

            if (_slotCount < _frn.Length)
            {
                Array.Resize(ref _frn, _slotCount);
                Array.Resize(ref _parent, _slotCount);
                Array.Resize(ref _nameStart, _slotCount);
                Array.Resize(ref _nameLength, _slotCount);
                Array.Resize(ref _isDirectory, _slotCount);
            }

            if (_nameCursor < _names.Length)
                Array.Resize(ref _names, _nameCursor);
        }
    }

    // =====================================================================
    //  Okuma
    // =====================================================================

    private ReadOnlySpan<char> NameOfCore(int index) =>
        _names.AsSpan(_nameStart[index], _nameLength[index]);

    public bool IsDirectory(int index)
    {
        lock (_sync)
        {
            if (index < 0 || index >= _slotCount || _nameLength[index] == 0)
                return false;

            return _isDirectory[index];
        }
    }

    /// <summary>
    /// Kaydin tam yolunu ust klasorleri zincirleyerek kurar.
    /// Yalnizca gosterilecek sonuclar icin cagrilir; indeks tam yol saklamaz.
    /// </summary>
    public string? ResolvePath(int index)
    {
        lock (_sync)
        {
            return ResolvePathCore(index);
        }
    }

    private string? ResolvePathCore(int index)
    {
        if (index < 0 || index >= _slotCount || _nameLength[index] == 0)
            return null;

        Span<int> chain = stackalloc int[MaxPathDepth];
        int depth = 0;
        bool reachedRoot = false;

        int current = index;
        while (depth < MaxPathDepth)
        {
            if (chain[..depth].Contains(current))
                return null;

            chain[depth++] = current;

            ulong parent = _parent[current];
            if (parent == 0)
            {
                reachedRoot = false;
                break;
            }

            if (parent == RootFrn || (RootFrn == 0 && (parent & 0x0000FFFFFFFFFFFFUL) == 5))
            {
                reachedRoot = true;
                break;
            }

            if (!_byFrn.TryGetValue(parent, out int parentIndex) || _nameLength[parentIndex] == 0)
            {
                reachedRoot = false;
                break;
            }

            current = parentIndex;
        }

        if (!reachedRoot)
            return null;

        var builder = new StringBuilder(MaxPathDepth);
        builder.Append(Drive).Append(':').Append('\\');

        for (int i = depth - 1; i >= 0; i--)
        {
            builder.Append(NameOfCore(chain[i]));
            if (i > 0) builder.Append('\\');
        }

        return builder.ToString();
    }

    // =====================================================================
    //  Arama
    // =====================================================================

    /// <summary>
    /// Tum terimleri (AND) dosya adinda gecen kayitlarin indekslerini toplar.
    /// Terimler kucuk harfe cevrilmis olarak verilmelidir.
    /// </summary>
    public void Search(string[] lowerTerms, string? extension, List<int> hits, int limit, CancellationToken ct)
    {
        lock (_sync)
        {
            SearchCore(lowerTerms, extension, hits, limit, ct);
        }
    }

    /// <summary>
    /// Tum terimleri (AND) iceren tum kayitlari tarar, her worker icinde sinirli bir
    /// min-heap tutarak tam hacim uzerinde en yuksek puanli sonuclari dondurur.
    /// Coklu terimde dosya yolu eslesmesini, tek terimde istege bagli bulanik eslesmeyi
    /// ve dislanan yol filtresini destekler.
    /// </summary>
    public List<(FileRecord Record, int Score)> SearchTop(
        string[] lowerTerms,
        string? extension,
        int topLimit,
        NameScorer scorer,
        CancellationToken ct,
        IReadOnlyList<string>? excludedPaths = null,
        bool enableFuzzy = true,
        string[]? excludeTerms = null,
        bool onlyFolders = false,
        bool onlyFiles = false)
    {
        lock (_sync)
        {
            ct.ThrowIfCancellationRequested();
            if (topLimit <= 0 || _slotCount == 0 || (onlyFolders && onlyFiles))
                return [];

            if (_slotCount > 1024)
                _ = EnsureFirstCharBucketsCore();

            const int ParallelThreshold = 50_000;
            int workerCap = (int)Math.Min(Math.Max((long)topLimit * 2, (long)topLimit + 64), 4096L);
            int workers = Math.Min(Environment.ProcessorCount, 16);

            List<(int Index, int Score)> merged;

            if (_slotCount < ParallelThreshold || workers <= 1)
            {
                merged = ScanTopRange(0, _slotCount, lowerTerms, extension, scorer, workerCap, enableFuzzy, excludeTerms, onlyFolders, onlyFiles, ct);
                ct.ThrowIfCancellationRequested();
            }
            else
            {
                int chunk = (_slotCount + workers - 1) / workers;
                var buckets = new List<(int Index, int Score)>[workers];

                var options = new ParallelOptions
                {
                    CancellationToken = ct,
                    MaxDegreeOfParallelism = workers
                };

                Parallel.For(0, workers, options, worker =>
                {
                    int start = worker * chunk;
                    int end = Math.Min(_slotCount, start + chunk);

                    buckets[worker] = start < end
                        ? ScanTopRange(start, end, lowerTerms, extension, scorer, workerCap, enableFuzzy, excludeTerms, onlyFolders, onlyFiles, ct)
                        : [];
                });

                ct.ThrowIfCancellationRequested();

                merged = new List<(int Index, int Score)>();
                foreach (List<(int Index, int Score)> bucket in buckets)
                {
                    if (bucket is not null && bucket.Count > 0)
                        merged.AddRange(bucket);
                }
            }

            merged.Sort(static (a, b) =>
            {
                int cmp = b.Score.CompareTo(a.Score);
                return cmp != 0 ? cmp : a.Index.CompareTo(b.Index);
            });

            string[]? requiredPathTerms = lowerTerms.Length >= 2 ? lowerTerms : null;
            var results = new List<(FileRecord Record, int Score)>(Math.Min(topLimit, merged.Count));
            foreach ((int index, int score) in merged)
            {
                ct.ThrowIfCancellationRequested();

                if (!TryCreateFileRecordCore(index, excludedPaths, requiredPathTerms, excludeTerms, out FileRecord record))
                    continue;

                results.Add((record, score));

                if (results.Count == topLimit)
                    break;
            }

            return results;
        }
    }

    /// <summary>
    /// Tum terimleri (AND) iceren kayitlari artan indeks sirasinda toplar
    /// ve yollari cozulmus en fazla <paramref name="topLimit"/> sonuc dondurur.
    /// </summary>
    public List<FileRecord> SearchInOrder(
        string[] lowerTerms,
        string? extension,
        int topLimit,
        CancellationToken ct,
        IReadOnlyList<string>? excludedPaths = null,
        string[]? excludeTerms = null,
        bool onlyFolders = false,
        bool onlyFiles = false)
    {
        lock (_sync)
        {
            ct.ThrowIfCancellationRequested();
            if (topLimit <= 0 || _slotCount == 0 || (onlyFolders && onlyFiles))
                return [];

            if (_slotCount > 1024)
                _ = EnsureFirstCharBucketsCore();

            bool pathSearch = lowerTerms.Length >= 2;
            bool hasExclusions = excludedPaths is { Count: > 0 } ||
                                 excludeTerms is { Length: > 0 } ||
                                 onlyFolders ||
                                 onlyFiles;
            int fetchCap = pathSearch || hasExclusions
                ? Math.Max((int)Math.Min(Math.Max((long)topLimit * 4, (long)topLimit + 256), 16_384L), 4096)
                : (int)Math.Min(Math.Max((long)topLimit * 2, (long)topLimit + 64), 4096L);

            var hits = new List<int>();
            SearchCore(lowerTerms, extension, hits, fetchCap, ct, matchAnyTerm: pathSearch, excludeTerms, onlyFolders, onlyFiles);

            string[]? requiredPathTerms = pathSearch ? lowerTerms : null;
            var results = new List<FileRecord>(Math.Min(topLimit, hits.Count));
            foreach (int index in hits)
            {
                ct.ThrowIfCancellationRequested();

                if (!TryCreateFileRecordCore(index, excludedPaths, requiredPathTerms, excludeTerms, out FileRecord record))
                    continue;

                results.Add(record);

                if (results.Count == topLimit)
                    break;
            }

            return results;
        }
    }

    internal static bool IsExcludedPath(string path, IReadOnlyList<string>? excludedPaths)
    {
        if (excludedPaths is null || excludedPaths.Count == 0)
            return false;

        for (int i = 0; i < excludedPaths.Count; i++)
        {
            string ex = excludedPaths[i];
            if (!string.IsNullOrEmpty(ex) && path.Contains(ex, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private int[][] EnsureFirstCharBucketsCore()
    {
        if (_firstCharBuckets is not null)
            return _firstCharBuckets;

        var counts = new int[129];
        for (int i = 0; i < _slotCount; i++)
        {
            if (_nameLength[i] == 0) continue;
            int bucket = GetFirstCharBucket(_names[_nameStart[i]]);
            counts[bucket]++;
        }

        var buckets = new int[129][];
        for (int b = 0; b < 129; b++)
            buckets[b] = counts[b] > 0 ? new int[counts[b]] : [];

        Array.Clear(counts);
        for (int i = 0; i < _slotCount; i++)
        {
            if (_nameLength[i] == 0) continue;
            int bucket = GetFirstCharBucket(_names[_nameStart[i]]);
            buckets[bucket][counts[bucket]++] = i;
        }

        _firstCharBuckets = buckets;
        return buckets;
    }

    private static int GetFirstCharBucket(char raw)
    {
        char c = char.ToUpperInvariant(TextFold.FoldChar(raw));
        return c < 128 ? c : 128;
    }

    private bool TryCreateFileRecordCore(
        int index,
        IReadOnlyList<string>? excludedPaths,
        string[]? requiredPathTerms,
        string[]? excludeTerms,
        out FileRecord record)
    {
        string? path = ResolvePathCore(index);
        if (path is null || IsExcludedPath(path, excludedPaths))
        {
            record = default;
            return false;
        }

        if (excludeTerms is { Length: > 0 } && ContainsAnyExcludeTermInPath(path, excludeTerms))
        {
            record = default;
            return false;
        }

        if (requiredPathTerms is not null && !MatchesAllTermsInPath(path, requiredPathTerms))
        {
            record = default;
            return false;
        }

        string name = System.IO.Path.GetFileName(path);
        record = new FileRecord(path, name.Length > 0 ? name : path, _isDirectory[index]);
        return true;
    }

    private static bool ContainsAnyExcludeTerm(ReadOnlySpan<char> name, string[]? excludeTerms)
    {
        if (excludeTerms is null || excludeTerms.Length == 0)
            return false;

        foreach (string term in excludeTerms)
        {
            if (term.Length > 0 && ContainsIgnoreCase(name, term))
                return true;
        }

        return false;
    }

    private static bool ContainsAnyExcludeTermInPath(string path, string[] excludeTerms)
    {
        foreach (string term in excludeTerms)
        {
            if (term.Length > 0 && TextFold.Contains(path, term))
                return true;
        }

        return false;
    }

    private static bool MatchesAllTermsInPath(string path, string[] lowerTerms)
    {
        foreach (string term in lowerTerms)
        {
            if (!TextFold.Contains(path, term))
                return false;
        }

        return true;
    }

    private List<(int Index, int Score)> ScanTopRange(
        int start,
        int end,
        string[] lowerTerms,
        string? extension,
        NameScorer scorer,
        int workerCap,
        bool enableFuzzy,
        string[]? excludeTerms,
        bool onlyFolders,
        bool onlyFiles,
        CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
            return [];

        var heap = new PriorityQueue<(int Index, int Score), (int Score, int NegIndex)>(workerCap);
        var comparer = Comparer<(int Score, int NegIndex)>.Default;

        for (int i = start; i < end; i++)
        {
            if ((i & 0xFFF) == 0 && ct.IsCancellationRequested)
                return [];

            int length = _nameLength[i];
            if (length == 0) continue;

            if (onlyFolders && !_isDirectory[i]) continue;
            if (onlyFiles && _isDirectory[i]) continue;

            ReadOnlySpan<char> name = _names.AsSpan(_nameStart[i], length);
            if (extension is not null && !HasExtension(name, extension)) continue;
            if (ContainsAnyExcludeTerm(name, excludeTerms)) continue;

            int score;
            if (lowerTerms.Length == 0)
            {
                score = scorer(name, lowerTerms);
            }
            else if (lowerTerms.Length == 1)
            {
                string term = lowerTerms[0];
                if (ContainsIgnoreCase(name, term))
                {
                    score = scorer(name, lowerTerms);
                }
                else if (enableFuzzy && term.Length >= 2)
                {
                    int fuzzy = TextFold.FuzzyScore(name, term);
                    if (fuzzy <= 0) continue;
                    score = Math.Min(fuzzy, 150) - 250;
                }
                else
                {
                    continue;
                }
            }
            else
            {
                int matchedCount = 0;
                foreach (string term in lowerTerms)
                {
                    if (ContainsIgnoreCase(name, term))
                        matchedCount++;
                }

                if (matchedCount == 0) continue;

                score = scorer(name, lowerTerms);
                if (matchedCount < lowerTerms.Length)
                    score -= 300;
            }

            var prio = (score, -i);
            if (heap.Count < workerCap)
            {
                heap.Enqueue((i, score), prio);
            }
            else if (heap.TryPeek(out _, out var minPrio) && comparer.Compare(prio, minPrio) > 0)
            {
                heap.EnqueueDequeue((i, score), prio);
            }
        }

        var list = new List<(int Index, int Score)>(heap.Count);
        while (heap.TryDequeue(out var entry, out _))
            list.Add(entry);

        return list;
    }

    /// <summary>
    /// Milyonlarca ismi taramak tek cekirdekte ~400 ms suruyordu; tarama
    /// cekirdeklere bolunur ve her parca kendi listesine yazar. Sonuclar parca
    /// sirasiyla birlestirildigi icin sira yine artan indeks sirasidir.
    /// </summary>
    private void SearchCore(
        string[] lowerTerms,
        string? extension,
        List<int> hits,
        int limit,
        CancellationToken ct,
        bool matchAnyTerm = false,
        string[]? excludeTerms = null,
        bool onlyFolders = false,
        bool onlyFiles = false)
    {
        const int ParallelThreshold = 50_000;

        ct.ThrowIfCancellationRequested();
        if (limit <= 0 || _slotCount == 0 || (onlyFolders && onlyFiles)) return;

        int workers = Math.Min(Environment.ProcessorCount, 16);

        if (_slotCount < ParallelThreshold || workers <= 1)
        {
            int singleHits = 0;
            ScanRange(0, _slotCount, lowerTerms, extension, hits, limit, ref singleHits, matchAnyTerm, excludeTerms, onlyFolders, onlyFiles, ct);
            ct.ThrowIfCancellationRequested();
            return;
        }

        int chunk = (_slotCount + workers - 1) / workers;
        var buckets = new List<int>[workers];
        int globalHits = 0;

        var options = new ParallelOptions
        {
            CancellationToken = ct,
            MaxDegreeOfParallelism = workers
        };

        Parallel.For(0, workers, options, worker =>
        {
            int start = worker * chunk;
            int end = Math.Min(_slotCount, start + chunk);

            var local = new List<int>();
            if (start < end)
                ScanRange(start, end, lowerTerms, extension, local, limit, ref globalHits, matchAnyTerm, excludeTerms, onlyFolders, onlyFiles, ct);

            buckets[worker] = local;
        });

        ct.ThrowIfCancellationRequested();

        foreach (List<int> bucket in buckets)
        {
            if (bucket is null) continue;
            foreach (int hit in bucket)
            {
                if (hits.Count >= limit) return;
                hits.Add(hit);
            }
        }
    }

    private void ScanRange(int start, int end, string[] lowerTerms, string? extension,
        List<int> hits, int limit, ref int globalHits, bool matchAnyTerm,
        string[]? excludeTerms, bool onlyFolders, bool onlyFiles, CancellationToken ct)
    {
        if (ct.IsCancellationRequested || Volatile.Read(ref globalHits) >= limit) return;

        for (int i = start; i < end; i++)
        {
            if ((i & 0xFFF) == 0)
            {
                if (ct.IsCancellationRequested || Volatile.Read(ref globalHits) >= limit) return;
            }

            int length = _nameLength[i];
            if (length == 0) continue;

            if (onlyFolders && !_isDirectory[i]) continue;
            if (onlyFiles && _isDirectory[i]) continue;

            ReadOnlySpan<char> name = _names.AsSpan(_nameStart[i], length);
            if (ContainsAnyExcludeTerm(name, excludeTerms)) continue;

            bool matched = matchAnyTerm
                ? MatchesNameAnyTerm(name, lowerTerms, extension)
                : MatchesName(name, lowerTerms, extension);

            if (!matched) continue;

            if (Interlocked.Increment(ref globalHits) > limit) return;
            hits.Add(i);
        }
    }

    private static bool MatchesName(ReadOnlySpan<char> name, string[] lowerTerms, string? extension)
    {
        if (extension is not null && !HasExtension(name, extension)) return false;

        foreach (string term in lowerTerms)
        {
            if (!ContainsIgnoreCase(name, term)) return false;
        }

        return true;
    }

    private static bool MatchesNameAnyTerm(ReadOnlySpan<char> name, string[] lowerTerms, string? extension)
    {
        if (extension is not null && !HasExtension(name, extension)) return false;
        if (lowerTerms.Length == 0) return true;

        foreach (string term in lowerTerms)
        {
            if (ContainsIgnoreCase(name, term)) return true;
        }

        return false;
    }

    private static bool HasExtension(ReadOnlySpan<char> name, string extensionLower)
    {
        int dot = name.LastIndexOf('.');
        if (dot < 0 || dot == name.Length - 1) return false;

        ReadOnlySpan<char> ext = name[(dot + 1)..];
        if (ext.Length != extensionLower.Length) return false;

        for (int i = 0; i < ext.Length; i++)
        {
            if (ToLower(ext[i]) != extensionLower[i]) return false;
        }

        return true;
    }

    /// <summary>
    /// Ordinal, buyuk/kucuk harf duyarsiz alt dizi aramasi.
    /// Milyonlarca kayitta calistigi icin ASCII hizli yolu ayri tutulur.
    /// </summary>
    private static bool ContainsIgnoreCase(ReadOnlySpan<char> haystack, string needleLower)
    {
        int n = needleLower.Length;
        if (n == 0) return true;
        if (haystack.Length < n) return false;

        char first = needleLower[0];
        int last = haystack.Length - n;

        // Sicak dongu: isimlerin buyuk cogunlugu ASCII oldugu icin katlama
        // burada satir ici yapilir; yalnizca ASCII disi karakterlerde tabloya
        // (TextFold.FoldChar) gidilir. Cagri basina fark kucuk gorunse de
        // milyonlarca kayitta toplam sureyi belirleyen sey budur.
        for (int i = 0; i <= last; i++)
        {
            char h = haystack[i];
            if (h < 128)
            {
                if (h >= 'A' && h <= 'Z') h = (char)(h + 32);
            }
            else
            {
                h = TextFold.FoldChar(h);
            }

            if (h != first) continue;

            int j = 1;
            while (j < n)
            {
                char c = haystack[i + j];
                if (c < 128)
                {
                    if (c >= 'A' && c <= 'Z') c = (char)(c + 32);
                }
                else
                {
                    c = TextFold.FoldChar(c);
                }

                if (c != needleLower[j]) break;
                j++;
            }

            if (j == n) return true;
        }

        return false;
    }

    /// <summary>
    /// Kucuk harf + aksan/Turkce sadelestirme. Kullanicinin "gunluk" yazip
    /// "Günlük" dosyasini bulabilmesi icin (bkz. <see cref="TextFold"/>).
    /// </summary>
    private static char ToLower(char c) => TextFold.FoldChar(c);
}
