using System.IO;
using System.Security;
using Spotlight.Models;

namespace Spotlight.Services;

/// <summary>
/// "content:" veya "icerik:" onekiyle baslayan sorgular icin metin/kod dosyalarinin
/// iceriginde satir bazli arama yapar.
/// </summary>
public static class ContentSearchService
{
    private const long MaxFileSizeBytes = 2 * 1024 * 1024; // 2 MB
    private const int BinaryProbeBytes = 1024;
    private const int MaxSnippetLength = 120;

    private static readonly string[] Prefixes = ["content:", "icerik:", "içerik:"];

    private static readonly HashSet<string> SupportedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".md", ".cs", ".json", ".xml", ".xaml", ".ps1",
        ".log", ".ini", ".yaml", ".yml", ".js", ".ts", ".py",
        ".html", ".css", ".csv"
    };

    private static readonly HashSet<string> ExcludedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        "node_modules", ".git", "bin", "obj"
    };

    public static Task<List<SearchResultItem>> SearchAsync(
        string query,
        CancellationToken ct,
        int limit = 25,
        IReadOnlyList<string>? customRoots = null)
    {
        if (limit <= 0 || !TryExtractTerm(query, out string term))
            return Task.FromResult(new List<SearchResultItem>());

        string foldedTerm = TextFold.Fold(term);
        if (foldedTerm.Length == 0)
            return Task.FromResult(new List<SearchResultItem>());

        List<string> roots = ResolveRoots(customRoots);
        if (roots.Count == 0)
            return Task.FromResult(new List<SearchResultItem>());

        return Task.Run(() => ExecuteSearch(roots, foldedTerm, limit, ct), ct);
    }

    private static bool TryExtractTerm(string query, out string term)
    {
        term = string.Empty;
        if (string.IsNullOrWhiteSpace(query))
            return false;

        string trimmed = query.TrimStart();
        foreach (string prefix in Prefixes)
        {
            if (trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                term = trimmed[prefix.Length..].Trim();
                return term.Length > 0;
            }
        }

        return false;
    }

    private static List<string> ResolveRoots(IReadOnlyList<string>? customRoots)
    {
        IEnumerable<string> candidates = customRoots ?? new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads")
        };

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var roots = new List<string>();

        foreach (string dir in candidates)
        {
            if (string.IsNullOrWhiteSpace(dir))
                continue;

            string full;
            try
            {
                full = Path.GetFullPath(dir);
            }
            catch
            {
                continue;
            }

            if (seen.Add(full) && Directory.Exists(full))
                roots.Add(full);
        }

        return roots;
    }

    private static List<SearchResultItem> ExecuteSearch(
        List<string> roots,
        string foldedTerm,
        int limit,
        CancellationToken ct)
    {
        var results = new List<SearchResultItem>(Math.Min(limit, 32));
        var pendingDirs = new Stack<string>(roots);
        byte[] probeBuffer = new byte[BinaryProbeBytes];

        while (pendingDirs.Count > 0 && results.Count < limit)
        {
            ct.ThrowIfCancellationRequested();
            string currentDir = pendingDirs.Pop();

            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(currentDir);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or SecurityException)
            {
                continue;
            }

            foreach (string filePath in files)
            {
                ct.ThrowIfCancellationRequested();
                if (results.Count >= limit)
                    break;

                if (!SupportedExtensions.Contains(Path.GetExtension(filePath)))
                    continue;

                if (TryMatchFile(filePath, foldedTerm, probeBuffer, ct, out SearchResultItem? item) &&
                    item is not null)
                {
                    results.Add(item);
                }
            }

            if (results.Count >= limit)
                break;

            IEnumerable<string> subDirs;
            try
            {
                subDirs = Directory.EnumerateDirectories(currentDir);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or SecurityException)
            {
                continue;
            }

            foreach (string subDir in subDirs)
            {
                ct.ThrowIfCancellationRequested();
                string name = Path.GetFileName(subDir);
                if (ExcludedDirectories.Contains(name))
                    continue;

                pendingDirs.Push(subDir);
            }
        }

        return results;
    }

    private static bool TryMatchFile(
        string filePath,
        string foldedTerm,
        byte[] probeBuffer,
        CancellationToken ct,
        out SearchResultItem? item)
    {
        item = null;

        try
        {
            var fileInfo = new FileInfo(filePath);
            if (!fileInfo.Exists || fileInfo.Length == 0 || fileInfo.Length > MaxFileSizeBytes)
                return false;

            using var stream = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite,
                bufferSize: 4096,
                FileOptions.SequentialScan);

            int probeRead = stream.Read(probeBuffer, 0, probeBuffer.Length);
            if (Array.IndexOf(probeBuffer, (byte)0, 0, probeRead) >= 0)
                return false;

            stream.Position = 0;
            using var reader = new StreamReader(stream, detectEncodingFromByteOrderMarks: true);

            int lineNumber = 0;
            string? line;
            while ((line = reader.ReadLine()) is not null)
            {
                ct.ThrowIfCancellationRequested();
                lineNumber++;

                if (!TextFold.Contains(line.AsSpan(), foldedTerm))
                    continue;

                string snippet = BuildSnippet(line);
                item = new SearchResultItem
                {
                    FullPath = filePath,
                    FileName = Path.GetFileName(filePath),
                    Size = fileInfo.Length,
                    Modified = fileInfo.LastWriteTime,
                    ActionGlyph = "\uE8A5",
                    Category = "İçerik Eşleşmeleri",
                    CustomMeta = "İçerik",
                    CustomSubtitle = $"Satır {lineNumber}: {snippet}"
                };
                return true;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Kilitli veya okunamayan dosyalar atlanir.
        }

        return false;
    }

    private static string BuildSnippet(string line)
    {
        string trimmed = line.Trim();
        if (trimmed.Length <= MaxSnippetLength)
            return trimmed;

        return string.Concat(trimmed.AsSpan(0, MaxSnippetLength - 1), "…");
    }
}
