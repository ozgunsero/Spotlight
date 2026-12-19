using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Spotlight.Models;

namespace Spotlight.Services;

public sealed record FilePreviewData(
    string Title,
    string Subtitle,
    string? TextContent,
    ImageSource? Image,
    string? ColorHex,
    string? LanguageHint = null);

/// <summary>
/// Secili sonuc ogesi icin Quick Look onizleme verisini asenkron olarak yukler.
/// </summary>
public static partial class FilePreviewService
{
    private const long MaxImageBytes = 15L * 1024 * 1024;
    private const int MaxTextBytes = 12 * 1024;
    private const int MaxZipEntries = 80;
    private const int MaxPdfChunkBytes = 64 * 1024;
    private const int ImageDecodePixelWidth = 320;

    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".ico", ".webp"
    };

    private static readonly HashSet<string> TextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".md", ".json", ".xml", ".cs", ".xaml", ".ps1", ".bat", ".cmd",
        ".log", ".ini", ".yaml", ".yml", ".csv", ".js", ".ts", ".py", ".html",
        ".css", ".sbproj", ".csproj", ".sln"
    };

    private static readonly HashSet<string> CodeLanguageHints = new(StringComparer.OrdinalIgnoreCase)
    {
        "cs", "json", "xml", "xaml", "ps1", "md", "js", "ts", "py"
    };

    public static async Task<FilePreviewData?> LoadAsync(SearchResultItem item, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        if (item.HasColorPreview)
            return new FilePreviewData(item.FileName, item.Directory, null, null, item.PreviewColorHex);

        if (item.IsCalculation || item.IsWebAction || item.IsSystemCommand)
            return new FilePreviewData(item.FileName, item.Directory, item.CalculationExpression ?? item.WebUrl, null, null);

        if (item.IsApp || item.IsFolder)
            return new FilePreviewData(item.FileName, item.FullPath, item.IsFolder ? "Klasör" : "Uygulama", null, null);

        return await Task.Run(() => LoadFilePreview(item, ct), ct).ConfigureAwait(false);
    }

    private static FilePreviewData LoadFilePreview(SearchResultItem item, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        string path = item.FullPath;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return BuildMetadataSummary(item);

        string ext = Path.GetExtension(path);

        try
        {
            if (ImageExtensions.Contains(ext))
                return LoadImagePreview(item, path, ct);

            if (ext.Equals(".zip", StringComparison.OrdinalIgnoreCase))
                return LoadZipPreview(item, path, ct);

            if (ext.Equals(".pdf", StringComparison.OrdinalIgnoreCase))
                return LoadPdfPreview(item, path, ct);

            if (TextExtensions.Contains(ext))
                return LoadTextPreview(item, path, ext, ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Bozuk veya erisilemeyen dosyalarda meta ozetine dus.
        }

        return BuildMetadataSummary(item);
    }

    private static FilePreviewData LoadImagePreview(SearchResultItem item, string path, CancellationToken ct)
    {
        var info = new FileInfo(path);
        if (info.Length <= 0 || info.Length > MaxImageBytes)
            return BuildMetadataSummary(item);

        ct.ThrowIfCancellationRequested();
        byte[] bytes = File.ReadAllBytes(path);
        ct.ThrowIfCancellationRequested();

        using var ms = new MemoryStream(bytes);
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.DecodePixelWidth = ImageDecodePixelWidth;
        bitmap.StreamSource = ms;
        bitmap.EndInit();
        bitmap.Freeze();

        return new FilePreviewData(item.FileName, item.Directory, item.Meta, bitmap, null);
    }

    private static FilePreviewData LoadTextPreview(SearchResultItem item, string path, string ext, CancellationToken ct)
    {
        using var fs = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);

        byte[] buffer = new byte[MaxTextBytes];
        int totalRead = 0;

        while (totalRead < buffer.Length)
        {
            ct.ThrowIfCancellationRequested();
            int read = fs.Read(buffer, totalRead, buffer.Length - totalRead);
            if (read <= 0)
                break;
            totalRead += read;
        }

        if (buffer.AsSpan(0, totalRead).Contains((byte)0))
            return BuildMetadataSummary(item);

        using var ms = new MemoryStream(buffer, 0, totalRead, writable: false);
        using var reader = new StreamReader(ms, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        string snippet = reader.ReadToEnd();

        if (fs.Length > totalRead)
            snippet += "\n…";

        return new FilePreviewData(item.FileName, item.Directory, snippet, null, null, ResolveLanguageHint(ext));
    }

    private static FilePreviewData LoadZipPreview(SearchResultItem item, string path, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        using ZipArchive archive = ZipFile.OpenRead(path);

        int totalCount = archive.Entries.Count;
        long totalCompressed = 0;
        long totalUncompressed = 0;
        var entryLines = new List<string>(Math.Min(totalCount, MaxZipEntries));

        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            ct.ThrowIfCancellationRequested();
            totalCompressed += entry.CompressedLength;
            totalUncompressed += entry.Length;

            if (entryLines.Count < MaxZipEntries)
            {
                bool isDir = entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\');
                entryLines.Add(isDir
                    ? $"[DIR] {entry.FullName}"
                    : $"{entry.FullName}  ({FormatSize(entry.Length)})");
            }
        }

        var sb = new StringBuilder();
        sb.AppendLine($"{totalCount} öğe · Sıkıştırılmış: {FormatSize(totalCompressed)} · Açık: {FormatSize(totalUncompressed)}");
        sb.AppendLine(new string('─', 40));

        foreach (string line in entryLines)
            sb.AppendLine(line);

        if (totalCount > MaxZipEntries)
            sb.AppendLine($"… (+{totalCount - MaxZipEntries} öğe daha)");

        return new FilePreviewData(item.FileName, item.Directory, sb.ToString().TrimEnd(), null, null, "zip");
    }

    private static FilePreviewData LoadPdfPreview(SearchResultItem item, string path, CancellationToken ct)
    {
        using var fs = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);

        long fileLength = fs.Length;
        string headText = ReadPdfChunk(fs, 0, MaxPdfChunkBytes, ct);
        string tailText = fileLength > MaxPdfChunkBytes
            ? ReadPdfChunk(fs, fileLength - MaxPdfChunkBytes, MaxPdfChunkBytes, ct)
            : string.Empty;

        string? version = MatchGroup(PdfVersionRegex(), headText);
        string? title = CleanPdfLiteral(MatchGroup(PdfTitleRegex(), headText) ?? MatchGroup(PdfTitleRegex(), tailText));
        string? author = CleanPdfLiteral(MatchGroup(PdfAuthorRegex(), headText) ?? MatchGroup(PdfAuthorRegex(), tailText));

        int? pageCount = null;
        foreach (string chunk in new[] { headText, tailText })
        {
            if (string.IsNullOrEmpty(chunk))
                continue;

            foreach (Match m in PdfPageCountRegex().Matches(chunk))
            {
                if (int.TryParse(m.Groups[1].Value, out int count) && count > 0)
                {
                    if (pageCount is null || count > pageCount.Value)
                        pageCount = count;
                }
            }
        }

        var sb = new StringBuilder();
        sb.AppendLine(version is not null ? $"PDF {version}" : "PDF Belgesi");
        sb.AppendLine($"Boyut: {FormatSize(fileLength)}");

        if (pageCount is not null)
            sb.AppendLine($"Sayfa sayısı: {pageCount.Value}");
        if (!string.IsNullOrWhiteSpace(title))
            sb.AppendLine($"Başlık: {title}");
        if (!string.IsNullOrWhiteSpace(author))
            sb.AppendLine($"Yazar: {author}");

        return new FilePreviewData(item.FileName, item.Directory, sb.ToString().TrimEnd(), null, null, "pdf");
    }

    private static string ReadPdfChunk(FileStream fs, long offset, int maxBytes, CancellationToken ct)
    {
        fs.Seek(offset, SeekOrigin.Begin);
        byte[] buffer = new byte[Math.Min(maxBytes, (int)Math.Max(0, fs.Length - offset))];
        int totalRead = 0;

        while (totalRead < buffer.Length)
        {
            ct.ThrowIfCancellationRequested();
            int read = fs.Read(buffer, totalRead, buffer.Length - totalRead);
            if (read <= 0)
                break;
            totalRead += read;
        }

        return totalRead > 0 ? Encoding.Latin1.GetString(buffer, 0, totalRead) : string.Empty;
    }

    private static string? MatchGroup(Regex regex, string input)
    {
        if (string.IsNullOrEmpty(input))
            return null;

        Match match = regex.Match(input);
        return match.Success && match.Groups.Count > 1 ? match.Groups[1].Value : null;
    }

    private static string? CleanPdfLiteral(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        string unescaped = raw
            .Replace(@"\(", "(")
            .Replace(@"\)", ")")
            .Replace(@"\\", @"\");

        var sb = new StringBuilder(unescaped.Length);
        foreach (char c in unescaped)
        {
            if (c >= ' ' && c != '\u007F')
                sb.Append(c);
        }

        string cleaned = sb.ToString().Trim();
        return cleaned.Length > 0 ? cleaned : null;
    }

    private static string? ResolveLanguageHint(string ext)
    {
        string trimmed = ext.TrimStart('.').ToLowerInvariant();
        return CodeLanguageHints.Contains(trimmed) ? trimmed : null;
    }

    private static string FormatSize(long bytes)
    {
        if (bytes < 1024)
            return $"{bytes} B";
        if (bytes < 1024 * 1024)
            return $"{bytes / 1024.0:F1} KB";
        if (bytes < 1024L * 1024 * 1024)
            return $"{bytes / (1024.0 * 1024.0):F1} MB";
        return $"{bytes / (1024.0 * 1024.0 * 1024.0):F2} GB";
    }

    [GeneratedRegex(@"%PDF-(\d+\.\d+)", RegexOptions.CultureInvariant)]
    private static partial Regex PdfVersionRegex();

    [GeneratedRegex(@"/Title\s*\(([^)\r\n]{1,200})\)", RegexOptions.CultureInvariant)]
    private static partial Regex PdfTitleRegex();

    [GeneratedRegex(@"/Author\s*\(([^)\r\n]{1,200})\)", RegexOptions.CultureInvariant)]
    private static partial Regex PdfAuthorRegex();

    [GeneratedRegex(@"/Count\s+(\d+)", RegexOptions.CultureInvariant)]
    private static partial Regex PdfPageCountRegex();

    private static FilePreviewData BuildMetadataSummary(SearchResultItem item) =>
        new(item.FileName, item.Directory, item.Meta + "\n" + item.FullPath, null, null);
}
