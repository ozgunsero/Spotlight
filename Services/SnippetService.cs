using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using Spotlight.Models;

namespace Spotlight.Services;

/// <summary>Kullanıcı tanımlı metin parçacığı (snippet) kaydı.</summary>
public sealed record SnippetEntry(string Keyword, string Title, string Content);

/// <summary>
/// Metin parçacıklarını (snippets) yöneten, yer tutucuları genişleten ve
/// atomik JSON kalıcılığı sağlayan servis.
/// </summary>
public sealed class SnippetService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private static readonly SnippetEntry[] StarterSnippets =
    [
        new("tarih", "Bugünün Tarihi", "{date}"),
        new("saat", "Şu Anki Saat", "{time}"),
        new("imza", "İmza", "İyi çalışmalar,")
    ];

    public static SnippetService Instance { get; } = new();

    private readonly string _storagePath;
    private readonly object _sync = new();
    private List<SnippetEntry> _entries;

    public SnippetService(string? storagePath = null)
    {
        _storagePath = string.IsNullOrWhiteSpace(storagePath)
            ? Path.Combine(AppPaths.SettingsDirectory, "snippets.json")
            : storagePath;

        _entries = LoadInitialEntries();
    }

    public static string Expand(string content, DateTime? now = null)
    {
        if (string.IsNullOrEmpty(content))
            return string.Empty;

        DateTime current = now ?? DateTime.Now;
        string dateStr = current.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture);
        string timeStr = current.ToString("HH:mm", CultureInfo.InvariantCulture);
        string dateTimeStr = current.ToString("dd.MM.yyyy HH:mm", CultureInfo.InvariantCulture);

        return content
            .Replace("{datetime}", dateTimeStr, StringComparison.Ordinal)
            .Replace("{date}", dateStr, StringComparison.Ordinal)
            .Replace("{time}", timeStr, StringComparison.Ordinal);
    }

    public List<SearchResultItem> Search(string query, bool prefixMode, int limit = 10)
    {
        if (limit <= 0)
            return [];

        string trimmed = query?.Trim() ?? string.Empty;
        string folded = TextFold.Fold(trimmed);

        if (!prefixMode && folded.Length < 2)
            return [];

        List<SnippetEntry> snapshot;
        lock (_sync)
        {
            snapshot = [.. _entries];
        }

        if (snapshot.Count == 0)
            return [];

        DateTime now = DateTime.Now;

        if (prefixMode && folded.Length == 0)
        {
            int count = Math.Min(limit, snapshot.Count);
            var allResults = new List<SearchResultItem>(count);
            for (int i = 0; i < count; i++)
                allResults.Add(ToSearchResultItem(snapshot[i], now, 4_600_000 - i));
            return allResults;
        }

        var matches = new List<(int Score, SnippetEntry Entry)>();
        foreach (SnippetEntry entry in snapshot)
        {
            int score = ScoreEntry(entry, folded, prefixMode);
            if (score <= 0)
                continue;

            matches.Add((score, entry));
        }

        if (matches.Count == 0)
            return [];

        matches.Sort(static (a, b) =>
        {
            int cmp = b.Score.CompareTo(a.Score);
            if (cmp != 0) return cmp;
            return string.Compare(a.Entry.Keyword, b.Entry.Keyword, StringComparison.OrdinalIgnoreCase);
        });

        int resultCount = Math.Min(limit, matches.Count);
        var results = new List<SearchResultItem>(resultCount);
        for (int i = 0; i < resultCount; i++)
        {
            (int score, SnippetEntry entry) = matches[i];
            results.Add(ToSearchResultItem(entry, now, 4_600_000 + score));
        }

        return results;
    }

    public string FormatToEditorText()
    {
        List<SnippetEntry> snapshot;
        lock (_sync)
        {
            snapshot = [.. _entries];
        }

        var sb = new StringBuilder();
        foreach (SnippetEntry entry in snapshot)
        {
            string escapedContent = (entry.Content ?? string.Empty)
                .Replace("\r\n", "\n", StringComparison.Ordinal)
                .Replace("\r", "\n", StringComparison.Ordinal)
                .Replace("\\", "\\\\", StringComparison.Ordinal)
                .Replace("\n", "\\n", StringComparison.Ordinal);

            sb.Append(entry.Keyword)
              .Append('=')
              .Append(entry.Title)
              .Append('|')
              .AppendLine(escapedContent);
        }

        return sb.ToString();
    }

    public void ReplaceFromEditorText(string text)
    {
        var parsed = new List<SnippetEntry>();
        var seenKeywords = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrEmpty(text))
        {
            string[] lines = text.Split(["\r\n", "\n", "\r"], StringSplitOptions.None);
            foreach (string rawLine in lines)
            {
                string trimmedStart = rawLine.TrimStart();
                if (string.IsNullOrWhiteSpace(trimmedStart) || trimmedStart.StartsWith('#'))
                    continue;

                int eqIndex = rawLine.IndexOf('=');
                if (eqIndex <= 0)
                    continue;

                string keyword = rawLine[..eqIndex].Trim();
                if (string.IsNullOrEmpty(keyword))
                    continue;

                string rest = rawLine[(eqIndex + 1)..];
                string title;
                string rawContent;

                int pipeIndex = rest.IndexOf('|');
                if (pipeIndex >= 0)
                {
                    title = rest[..pipeIndex].Trim();
                    if (string.IsNullOrEmpty(title))
                        title = keyword;
                    rawContent = rest[(pipeIndex + 1)..];
                }
                else
                {
                    title = keyword;
                    rawContent = rest;
                }

                string content = UnescapeEditorContent(rawContent);

                if (seenKeywords.Add(keyword))
                {
                    parsed.Add(new SnippetEntry(keyword, title, content));
                }
                else
                {
                    int existingIdx = parsed.FindIndex(
                        e => string.Equals(e.Keyword, keyword, StringComparison.OrdinalIgnoreCase));
                    if (existingIdx >= 0)
                        parsed[existingIdx] = new SnippetEntry(keyword, title, content);
                }
            }
        }

        lock (_sync)
        {
            _entries = parsed;
            SaveAtomic(_entries);
        }
    }

    public IReadOnlyList<SnippetEntry> ExportEntries()
    {
        lock (_sync)
        {
            return [.. _entries];
        }
    }

    public void ImportEntries(IReadOnlyList<SnippetEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);

        var cleaned = new List<SnippetEntry>(entries.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (SnippetEntry? entry in entries)
        {
            if (entry is null)
                continue;

            string keyword = (entry.Keyword ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(keyword))
                continue;

            string title = string.IsNullOrWhiteSpace(entry.Title) ? keyword : entry.Title.Trim();
            string content = entry.Content ?? string.Empty;
            var normalized = new SnippetEntry(keyword, title, content);

            if (seen.Add(keyword))
            {
                cleaned.Add(normalized);
            }
            else
            {
                int idx = cleaned.FindIndex(
                    e => string.Equals(e.Keyword, keyword, StringComparison.OrdinalIgnoreCase));
                if (idx >= 0)
                    cleaned[idx] = normalized;
            }
        }

        lock (_sync)
        {
            _entries = cleaned;
            SaveAtomic(_entries);
        }
    }

    private List<SnippetEntry> LoadInitialEntries()
    {
        try
        {
            if (!File.Exists(_storagePath))
                return [.. StarterSnippets];

            string json = File.ReadAllText(_storagePath, Encoding.UTF8);
            var loaded = JsonSerializer.Deserialize<List<SnippetEntry>>(json, JsonOptions);
            if (loaded is null)
                return [];

            var valid = new List<SnippetEntry>(loaded.Count);
            foreach (SnippetEntry entry in loaded)
            {
                if (!string.IsNullOrWhiteSpace(entry.Keyword))
                {
                    string keyword = entry.Keyword.Trim();
                    string title = string.IsNullOrWhiteSpace(entry.Title) ? keyword : entry.Title.Trim();
                    valid.Add(new SnippetEntry(keyword, title, entry.Content ?? string.Empty));
                }
            }

            return valid;
        }
        catch
        {
            return !File.Exists(_storagePath) ? [.. StarterSnippets] : [];
        }
    }

    private void SaveAtomic(List<SnippetEntry> entries)
    {
        try
        {
            string? directory = Path.GetDirectoryName(_storagePath);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);

            string json = JsonSerializer.Serialize(entries, JsonOptions);
            string tempPath = _storagePath + ".tmp";
            File.WriteAllText(tempPath, json, Encoding.UTF8);
            File.Move(tempPath, _storagePath, overwrite: true);
        }
        catch
        {
            // En iyi çaba (best-effort): yazım başarısız olursa bellek durumu korunur.
        }
    }

    private static int ScoreEntry(SnippetEntry entry, string foldedQuery, bool prefixMode)
    {
        if (string.Equals(TextFold.Fold(entry.Keyword), foldedQuery, StringComparison.Ordinal))
            return 200;

        if (TextFold.StartsWith(entry.Keyword, foldedQuery))
            return 150;

        if (TextFold.StartsWith(entry.Title, foldedQuery))
            return 110;

        if (TextFold.Contains(entry.Keyword, foldedQuery))
            return 85;

        if (TextFold.ContainsWordStart(entry.Title, foldedQuery))
            return 75;

        if (TextFold.Contains(entry.Title, foldedQuery))
            return 55;

        if (prefixMode && TextFold.Contains(entry.Content, foldedQuery))
            return 30;

        return 0;
    }

    private static SearchResultItem ToSearchResultItem(SnippetEntry entry, DateTime now, int rank)
    {
        string expanded = Expand(entry.Content, now);
        return new SearchResultItem
        {
            FullPath = $"snippet:{entry.Keyword}",
            FileName = $"{entry.Title} ({entry.Keyword})",
            Size = -1,
            SnippetText = expanded,
            ActionGlyph = "\uE8C8",
            Category = "Metin Parçacıkları",
            CustomSubtitle = $"{ToSingleLinePreview(expanded)} · Enter: kopyala",
            CustomMeta = "Parçacık",
            Rank = rank
        };
    }

    private static string ToSingleLinePreview(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return "(boş)";

        string singleLine = string.Join(
            ' ',
            text.Split(['\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries));

        const int maxLength = 80;
        return singleLine.Length <= maxLength
            ? singleLine
            : string.Concat(singleLine.AsSpan(0, maxLength - 1), "…");
    }

    private static string UnescapeEditorContent(string raw)
    {
        if (!raw.Contains('\\', StringComparison.Ordinal))
            return raw;

        var sb = new StringBuilder(raw.Length);
        for (int i = 0; i < raw.Length; i++)
        {
            if (raw[i] == '\\' && i + 1 < raw.Length)
            {
                char next = raw[i + 1];
                if (next == 'n')
                {
                    sb.Append('\n');
                    i++;
                    continue;
                }
                if (next == '\\')
                {
                    sb.Append('\\');
                    i++;
                    continue;
                }
            }

            sb.Append(raw[i]);
        }

        return sb.ToString();
    }
}
