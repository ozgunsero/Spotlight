using System.IO;
using System.IO.Enumeration;
using Spotlight.Services;

namespace Spotlight.Services.Indexing;

/// <summary>
/// Ham NTFS okumasina (MFT/USN) erisilemediginde kullanici klasorlerini
/// <see cref="FileSystemEnumerable{TResult}"/> ile tarayan yedek dosya indeksi.
/// </summary>
public sealed class FallbackFileIndex
{
    private const int MaxEntries = 150_000;

    private readonly FileRecord[] _records;

    private FallbackFileIndex(FileRecord[] records)
    {
        _records = records;
    }

    public int Count => _records.Length;

    /// <summary>
    /// Standart kullanici klasorlerini tarayarak salt-okunur bir yedek indeks olusturur.
    /// </summary>
    public static FallbackFileIndex Build(CancellationToken ct, Action<int>? onProgress = null)
    {
        ct.ThrowIfCancellationRequested();

        List<string> roots = CollectRoots();
        var list = new List<FileRecord>(capacity: 4096);
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var options = new EnumerationOptions
        {
            IgnoreInaccessible = true,
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System
        };

        int seen = 0;

        foreach (string root in roots)
        {
            ct.ThrowIfCancellationRequested();
            if (list.Count >= MaxEntries)
                break;

            try
            {
                var enumerable = new FileSystemEnumerable<FileRecord>(
                    root,
                    static (ref FileSystemEntry entry) =>
                        new FileRecord(entry.ToFullPath(), entry.FileName.ToString(), entry.IsDirectory),
                    options);

                foreach (FileRecord record in enumerable)
                {
                    if ((seen++ & 511) == 0)
                        ct.ThrowIfCancellationRequested();

                    if (!seenPaths.Add(record.FullPath))
                        continue;

                    list.Add(record);

                    if (list.Count % 2000 == 0)
                        onProgress?.Invoke(list.Count);

                    if (list.Count >= MaxEntries)
                        break;
                }
            }
            catch (UnauthorizedAccessException)
            {
                // Erisim engellenen kok klasorler diger kokleri durdurmasin.
            }
            catch (IOException)
            {
                // Gecici G/C hatalari diger kokleri durdurmasin.
            }
        }

        return new FallbackFileIndex(list.ToArray());
    }

    /// <summary>
    /// Indeks uzerinde dosya adi, yol (coklu terim), bulanik eslesme, dislanan yol
    /// ve istege bagli uzanti eslemesi yapar.
    /// </summary>
    public List<FileRecord> Search(
        string[] foldedTerms,
        string? extension,
        int limit,
        NameScorer scorer,
        bool smartRanking,
        CancellationToken ct,
        IReadOnlyList<string>? excludedPaths = null,
        bool enableFuzzy = true)
    {
        ct.ThrowIfCancellationRequested();
        if (limit <= 0 || _records.Length == 0)
            return [];

        if (!smartRanking)
        {
            var results = new List<FileRecord>(Math.Min(limit, _records.Length));
            for (int i = 0; i < _records.Length; i++)
            {
                if ((i & 0xFFF) == 0)
                    ct.ThrowIfCancellationRequested();

                ref readonly FileRecord record = ref _records[i];
                if (!TryMatchRecord(in record, foldedTerms, extension, scorer, excludedPaths, enableFuzzy, out _))
                    continue;

                results.Add(record);
                if (results.Count >= limit)
                    break;
            }

            return results;
        }

        int cap = Math.Min(limit, _records.Length);
        var heap = new PriorityQueue<(int Index, int Score), (int Score, int NegIndex)>(cap);
        var comparer = Comparer<(int Score, int NegIndex)>.Default;

        for (int i = 0; i < _records.Length; i++)
        {
            if ((i & 0xFFF) == 0)
                ct.ThrowIfCancellationRequested();

            ref readonly FileRecord record = ref _records[i];
            if (!TryMatchRecord(in record, foldedTerms, extension, scorer, excludedPaths, enableFuzzy, out int score))
                continue;

            var prio = (score, -i);
            if (heap.Count < cap)
            {
                heap.Enqueue((i, score), prio);
            }
            else if (heap.TryPeek(out _, out var minPrio) && comparer.Compare(prio, minPrio) > 0)
            {
                heap.EnqueueDequeue((i, score), prio);
            }
        }

        var ranked = new List<(int Index, int Score)>(heap.Count);
        while (heap.TryDequeue(out var entry, out _))
            ranked.Add(entry);

        ranked.Sort(static (a, b) =>
        {
            int cmp = b.Score.CompareTo(a.Score);
            return cmp != 0 ? cmp : a.Index.CompareTo(b.Index);
        });

        var topResults = new List<FileRecord>(ranked.Count);
        foreach ((int index, _) in ranked)
            topResults.Add(_records[index]);

        return topResults;
    }

    private static List<string> CollectRoots()
    {
        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string downloads = string.IsNullOrWhiteSpace(userProfile)
            ? string.Empty
            : Path.Combine(userProfile, "Downloads");

        string[] candidates =
        [
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            downloads,
            Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
            Environment.GetFolderPath(Environment.SpecialFolder.MyMusic),
            Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
            Environment.GetFolderPath(Environment.SpecialFolder.StartMenu),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu)
        ];

        var unique = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var normalized = new List<string>(candidates.Length);

        foreach (string candidate in candidates)
        {
            if (string.IsNullOrWhiteSpace(candidate) || !Directory.Exists(candidate))
                continue;

            string fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidate));
            if (unique.Add(fullPath))
                normalized.Add(fullPath);
        }

        // Kisa yollari once isleyerek ic ice OneDrive/profil klasorlerinin cift taranmasini onle.
        normalized.Sort(static (a, b) => a.Length.CompareTo(b.Length));

        var selected = new List<string>(normalized.Count);
        foreach (string candidate in normalized)
        {
            bool isSubdirectory = false;
            foreach (string existing in selected)
            {
                if (IsStrictSubdirectory(candidate, existing))
                {
                    isSubdirectory = true;
                    break;
                }
            }

            if (!isSubdirectory)
                selected.Add(candidate);
        }

        return selected;
    }

    private static bool IsStrictSubdirectory(string candidate, string parent)
    {
        if (candidate.Length <= parent.Length)
            return false;

        if (!candidate.StartsWith(parent, StringComparison.OrdinalIgnoreCase))
            return false;

        return parent[^1] == Path.DirectorySeparatorChar
            || parent[^1] == Path.AltDirectorySeparatorChar
            || candidate[parent.Length] == Path.DirectorySeparatorChar
            || candidate[parent.Length] == Path.AltDirectorySeparatorChar;
    }

    private static bool TryMatchRecord(
        in FileRecord record,
        string[] foldedTerms,
        string? extension,
        NameScorer scorer,
        IReadOnlyList<string>? excludedPaths,
        bool enableFuzzy,
        out int score)
    {
        score = 0;

        if (extension is not null && !HasExtension(record.FileName, extension))
            return false;

        if (foldedTerms.Length == 0)
        {
            if (VolumeIndex.IsExcludedPath(record.FullPath, excludedPaths))
                return false;

            score = scorer(record.FileName, foldedTerms);
            return true;
        }

        if (foldedTerms.Length == 1)
        {
            string term = foldedTerms[0];
            if (TextFold.Contains(record.FileName, term))
            {
                if (VolumeIndex.IsExcludedPath(record.FullPath, excludedPaths))
                    return false;

                score = scorer(record.FileName, foldedTerms);
                return true;
            }

            if (enableFuzzy && term.Length >= 2)
            {
                int fuzzy = TextFold.FuzzyScore(record.FileName, term);
                if (fuzzy > 0 && !VolumeIndex.IsExcludedPath(record.FullPath, excludedPaths))
                {
                    score = Math.Min(fuzzy, 150) - 250;
                    return true;
                }
            }

            return false;
        }

        int inName = 0;
        foreach (string term in foldedTerms)
        {
            if (TextFold.Contains(record.FileName, term))
                inName++;
            else if (!TextFold.Contains(record.FullPath, term))
                return false;
        }

        if (VolumeIndex.IsExcludedPath(record.FullPath, excludedPaths))
            return false;

        score = scorer(record.FileName, foldedTerms);
        if (inName < foldedTerms.Length)
            score -= 300;

        return true;
    }

    private static bool HasExtension(ReadOnlySpan<char> name, string foldedExtension)
    {
        int dot = name.LastIndexOf('.');
        if (dot < 0 || dot == name.Length - 1)
            return false;

        ReadOnlySpan<char> ext = name[(dot + 1)..];
        if (ext.Length != foldedExtension.Length)
            return false;

        for (int i = 0; i < ext.Length; i++)
        {
            if (TextFold.FoldChar(ext[i]) != foldedExtension[i])
                return false;
        }

        return true;
    }
}
