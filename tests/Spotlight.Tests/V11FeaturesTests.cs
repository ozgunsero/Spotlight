using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using Spotlight.Models;
using Spotlight.Services;
using Spotlight.Services.Calc;
using Spotlight.Services.Indexing;
using Xunit;

namespace Spotlight.Tests;

public sealed class V11FeaturesTests : IDisposable
{
    private readonly string _tempDir;

    public V11FeaturesTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "SpotlightTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
            // Best-effort cleanup of temp test directory.
        }
    }

    // -----------------------------------------------------------------
    // 1. QueryParser
    // -----------------------------------------------------------------

    [Fact]
    public void QueryParser_ParsesSizeDateTypeExcludeAndExtensionFilters()
    {
        ParsedQuery greater = QueryParser.Parse("size:>10mb dm:today folder: -taslak ext:cs");

        Assert.Equal(new SizeFilter(SizeComparison.Greater, 10L * 1024 * 1024), greater.Size);
        Assert.Equal(DateFilterKind.Today, greater.DateFilter);
        Assert.True(greater.OnlyFolders);
        Assert.False(greater.OnlyFiles);
        Assert.Equal(["taslak"], greater.ExcludeTerms);
        Assert.Equal([".cs"], greater.Extensions);
        Assert.True(greater.HasMetadataFilters);

        ParsedQuery lessOrEq = QueryParser.Parse("size:<=512kb file:");

        Assert.Equal(new SizeFilter(SizeComparison.LessOrEqual, 512L * 1024), lessOrEq.Size);
        Assert.False(lessOrEq.OnlyFolders);
        Assert.True(lessOrEq.OnlyFiles);
    }

    [Fact]
    public void QueryParser_MatchesMetadata_EvaluatesSizeAndDateAccurately()
    {
        DateTime referenceNow = new(2026, 6, 15, 14, 0, 0, DateTimeKind.Local);
        DateTime todayMorning = new(2026, 6, 15, 9, 30, 0, DateTimeKind.Local);
        DateTime yesterday = new(2026, 6, 14, 23, 59, 0, DateTimeKind.Local);

        ParsedQuery minFilter = QueryParser.Parse("size:>10mb dm:today");
        Assert.True(minFilter.MatchesMetadata(10L * 1024 * 1024 + 1, todayMorning, referenceNow));
        Assert.False(minFilter.MatchesMetadata(10L * 1024 * 1024, todayMorning, referenceNow));
        Assert.False(minFilter.MatchesMetadata(10L * 1024 * 1024 + 1, yesterday, referenceNow));
        Assert.False(minFilter.MatchesMetadata(10L * 1024 * 1024 + 1, null, referenceNow));

        ParsedQuery maxFilter = QueryParser.Parse("size:<=512kb");
        Assert.True(maxFilter.MatchesMetadata(512L * 1024, null, referenceNow));
        Assert.False(maxFilter.MatchesMetadata(512L * 1024 + 1, null, referenceNow));
    }

    // -----------------------------------------------------------------
    // 2. VolumeIndex
    // -----------------------------------------------------------------

    [Fact]
    public void VolumeIndex_SearchTop_FiltersOnlyFoldersOnlyFilesAndExcludeTerms()
    {
        var index = new VolumeIndex('C', capacity: 32) { RootFrn = 1 };
        index.Add(2, 1, "Projeler", isDirectory: true);
        index.Add(3, 1, "Taslaklar", isDirectory: true);
        index.Add(4, 2, "proje_rapor.txt", isDirectory: false);
        index.Add(5, 3, "taslak_rapor.txt", isDirectory: false);

        static int ConstantScorer(ReadOnlySpan<char> name, string[] terms) => 100;

        List<(FileRecord Record, int Score)> folderHits = index.SearchTop(
            lowerTerms: ["proje"],
            extension: null,
            topLimit: 10,
            scorer: ConstantScorer,
            ct: CancellationToken.None,
            onlyFolders: true);

        Assert.Single(folderHits);
        Assert.True(folderHits[0].Record.IsFolder);
        Assert.Equal("Projeler", folderHits[0].Record.FileName);

        List<(FileRecord Record, int Score)> fileHits = index.SearchTop(
            lowerTerms: ["proje"],
            extension: null,
            topLimit: 10,
            scorer: ConstantScorer,
            ct: CancellationToken.None,
            onlyFiles: true);

        Assert.Single(fileHits);
        Assert.False(fileHits[0].Record.IsFolder);
        Assert.Equal("proje_rapor.txt", fileHits[0].Record.FileName);

        List<(FileRecord Record, int Score)> excludedHits = index.SearchTop(
            lowerTerms: ["rapor"],
            extension: null,
            topLimit: 10,
            scorer: ConstantScorer,
            ct: CancellationToken.None,
            excludeTerms: ["taslak"]);

        Assert.Single(excludedHits);
        Assert.Equal("proje_rapor.txt", excludedHits[0].Record.FileName);
    }

    // -----------------------------------------------------------------
    // 3. CurrencyConverterService
    // -----------------------------------------------------------------

    [Theory]
    [InlineData("100 usd to try", 3550.0, "TRY", false)]
    [InlineData("1 btc to usd", 95000.0, "USD", false)]
    [InlineData("2500 try eur", 64.79, "EUR", true)]
    public void CurrencyConverterService_TryConvertWithRates_ConvertsAndFormatsSubtitle(
        string query,
        double expectedValue,
        string expectedCurrency,
        bool isFallback)
    {
        var rates = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
        {
            ["USD"] = 1.0,
            ["TRY"] = 35.5,
            ["EUR"] = 0.92,
            ["BTC"] = 1.0 / 95000.0
        };

        bool ok = CurrencyConverterService.TryConvertWithRates(query, rates, isFallback, out SearchResultItem? item);

        Assert.True(ok);
        Assert.NotNull(item);
        Assert.True(item!.IsCalculation);
        Assert.Equal("Döviz & Kripto", item.Category);
        Assert.Equal("Döviz", item.CustomMeta);
        Assert.EndsWith(" " + expectedCurrency, item.FileName, StringComparison.Ordinal);

        CultureInfo tr = CultureInfo.GetCultureInfo("tr-TR");
        Assert.True(double.TryParse(item.CalculationCopyText, NumberStyles.Float, tr, out double actual));
        Assert.Equal(expectedValue, actual, precision: 2);

        if (isFallback)
            Assert.Contains("(çevrimdışı kur)", item.CalculationExpression, StringComparison.Ordinal);
        else
            Assert.DoesNotContain("(çevrimdışı kur)", item.CalculationExpression ?? string.Empty, StringComparison.Ordinal);
    }

    // -----------------------------------------------------------------
    // 4. SnippetService
    // -----------------------------------------------------------------

    [Fact]
    public void SnippetService_ExpandsPlaceholdersAndPersistsEditorEdits()
    {
        DateTime fixedNow = new(2026, 6, 15, 14, 30, 0);
        string expanded = SnippetService.Expand("D:{date} T:{time} DT:{datetime}", fixedNow);
        Assert.Equal("D:15.06.2026 T:14:30 DT:15.06.2026 14:30", expanded);

        string storagePath = Path.Combine(_tempDir, "snippets.json");
        var service = new SnippetService(storagePath);

        IReadOnlyList<SnippetEntry> starters = service.ExportEntries();
        Assert.Contains(starters, s => s.Keyword == "tarih");
        Assert.Contains(starters, s => s.Keyword == "saat");
        Assert.Contains(starters, s => s.Keyword == "imza");

        string editorText = service.FormatToEditorText() + "selam=Selamlama|Merhaba {date}\n";
        service.ReplaceFromEditorText(editorText);

        List<SearchResultItem> hits = service.Search("selam", prefixMode: false);
        Assert.Single(hits);
        Assert.True(hits[0].IsSnippet);
        Assert.Equal("Selamlama (selam)", hits[0].FileName);
        Assert.Contains("Merhaba ", hits[0].SnippetText, StringComparison.Ordinal);

        var reloaded = new SnippetService(storagePath);
        Assert.Contains(reloaded.ExportEntries(), s => s.Keyword == "selam" && s.Title == "Selamlama");
    }

    // -----------------------------------------------------------------
    // 5. WindowsSettingsCatalog
    // -----------------------------------------------------------------

    [Theory]
    [InlineData("wi-fi", "ms-settings:network-wifi")]
    [InlineData("ekran", "ms-settings:display")]
    [InlineData("bluetooth", "ms-settings:bluetooth")]
    [InlineData("update", "ms-settings:windowsupdate")]
    public void WindowsSettingsCatalog_Search_MatchesTurkishAndEnglishQueries(
        string query,
        string expectedUri)
    {
        List<SearchResultItem> results = WindowsSettingsCatalog.Search(query);

        Assert.NotEmpty(results);
        Assert.Contains(results, r => r.IsSettingsItem && r.SettingsUri == expectedUri);
    }

    // -----------------------------------------------------------------
    // 6. ClipboardHistoryService
    // -----------------------------------------------------------------

    [Fact]
    public void ClipboardHistoryService_DeduplicatesPreservesPinnedAndExcludesPasswordManagers()
    {
        Assert.True(ClipboardHistoryService.IsExcludedProcess("KeePass"));
        Assert.False(ClipboardHistoryService.IsExcludedProcess("notepad"));

        string storagePath = Path.Combine(_tempDir, "clipboard.json");
        var service = new ClipboardHistoryService(storagePath, maxItems: 5);

        service.AddText("keepass-secret", "KeePass");
        Assert.Empty(service.GetAll());

        service.AddText("alpha", "notepad");
        service.AddText("beta", "notepad");
        service.AddText("gamma", "notepad");

        List<ClipboardEntry> initial = service.GetAll();
        Assert.Equal(["gamma", "beta", "alpha"], initial.Select(e => e.Text));

        // Deduplication moves existing item to the top.
        service.AddText("alpha", "notepad");
        List<ClipboardEntry> deduped = service.GetAll();
        Assert.Equal(3, deduped.Count);
        Assert.Equal("alpha", deduped[0].Text);

        // Pin "alpha" and overflow the 5-item ring buffer.
        service.TogglePin(deduped[0].Id);
        service.AddText("item-1", "notepad");
        service.AddText("item-2", "notepad");
        service.AddText("item-3", "notepad");
        service.AddText("item-4", "notepad");
        service.AddText("item-5", "notepad");

        List<ClipboardEntry> afterOverflow = service.GetAll();
        Assert.Equal(5, afterOverflow.Count);
        Assert.Contains(afterOverflow, e => e.Text == "alpha" && e.IsPinned);
    }

    // -----------------------------------------------------------------
    // 7. AppSettings JSON bundle export/import round-trip
    // -----------------------------------------------------------------

    [Fact]
    public void AppSettings_ExportAndImportBundleJson_RoundTripsWithoutTouchingAppData()
    {
        var source = new AppSettings
        {
            Theme = AppTheme.Okyanus,
            WindowWidth = 860,
            ShowPreviewPane = true,
            CustomWebShortcuts = "ddg=https://duckduckgo.com/?q={q}"
        };

        var snippets = new[] { new SnippetEntry("sig", "İmza", "Saygılar") };
        var pinned = new[] { @"C:\Test\dosya.txt" };

        string json = source.ExportBundleJson(snippets, pinned);
        Assert.False(string.IsNullOrWhiteSpace(json));

        SettingsBackupBundle? imported = AppSettings.ImportBundleJson(json);
        Assert.NotNull(imported);
        Assert.Equal(AppTheme.Okyanus, imported.Settings.Theme);
        Assert.Equal(860, imported.Settings.WindowWidth);
        Assert.True(imported.Settings.ShowPreviewPane);
        Assert.Equal("ddg=https://duckduckgo.com/?q={q}", imported.Settings.CustomWebShortcuts);
        Assert.Single(imported.Snippets);
        Assert.Equal("sig", imported.Snippets[0].Keyword);
        Assert.Single(imported.PinnedKeys);
    }

    // -----------------------------------------------------------------
    // 8. UpdateService.ParseReleaseJson
    // -----------------------------------------------------------------

    [Fact]
    public void UpdateService_ParseReleaseJson_DetectsNewerAndSameVersions()
    {
        const string newerJson = """
            {
              "tag_name": "v1.2.0",
              "body": "Performans iyileştirmeleri",
              "html_url": "https://github.com/example/spotlight/releases/tag/v1.2.0",
              "assets": [
                {
                  "name": "Spotlight-Setup.exe",
                  "browser_download_url": "https://github.com/example/spotlight/releases/download/v1.2.0/Spotlight-Setup.exe"
                }
              ]
            }
            """;

        UpdateCheckResult newer = UpdateService.ParseReleaseJson(newerJson, "1.1.0");
        Assert.True(newer.IsUpdateAvailable);
        Assert.Equal("1.1.0", newer.CurrentVersion);
        Assert.Equal("1.2.0", newer.LatestVersion);
        Assert.Equal("https://github.com/example/spotlight/releases/download/v1.2.0/Spotlight-Setup.exe", newer.InstallerDownloadUrl);
        Assert.Null(newer.ErrorMessage);

        const string sameJson = """
            {
              "tag_name": "v1.1.0",
              "body": "Mevcut sürüm",
              "assets": []
            }
            """;

        UpdateCheckResult same = UpdateService.ParseReleaseJson(sameJson, "1.1.0");
        Assert.False(same.IsUpdateAvailable);
        Assert.Equal("1.1.0", same.LatestVersion);
        Assert.Null(same.ErrorMessage);
    }

    // -----------------------------------------------------------------
    // 9. FilePreviewService.LoadAsync (.zip & .pdf)
    // -----------------------------------------------------------------

    [Fact]
    public async Task FilePreviewService_LoadAsync_PreviewsZipArchiveAndPdfMetadata()
    {
        string zipPath = Path.Combine(_tempDir, "bundle.zip");
        using (ZipArchive archive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            ZipArchiveEntry entry = archive.CreateEntry("docs/readme.txt");
            using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
            writer.Write("Spotlight v1.1.0");
        }

        var zipItem = new SearchResultItem
        {
            FullPath = zipPath,
            FileName = "bundle.zip",
            Size = new FileInfo(zipPath).Length
        };

        FilePreviewData? zipPreview = await FilePreviewService.LoadAsync(zipItem, CancellationToken.None);
        Assert.NotNull(zipPreview);
        Assert.Equal("zip", zipPreview!.LanguageHint);
        Assert.Contains("docs/readme.txt", zipPreview.TextContent, StringComparison.Ordinal);

        string pdfPath = Path.Combine(_tempDir, "sample.pdf");
        const string pdfHeader =
            "%PDF-1.7\n" +
            "1 0 obj\n<< /Type /Pages /Count 3 >>\nendobj\n" +
            "2 0 obj\n<< /Title (Test Raporu) /Author (Spotlight) >>\nendobj\n";
        File.WriteAllText(pdfPath, pdfHeader, Encoding.Latin1);

        var pdfItem = new SearchResultItem
        {
            FullPath = pdfPath,
            FileName = "sample.pdf",
            Size = new FileInfo(pdfPath).Length
        };

        FilePreviewData? pdfPreview = await FilePreviewService.LoadAsync(pdfItem, CancellationToken.None);
        Assert.NotNull(pdfPreview);
        Assert.Equal("pdf", pdfPreview!.LanguageHint);
        Assert.Contains("PDF 1.7", pdfPreview.TextContent, StringComparison.Ordinal);
        Assert.Contains("Sayfa sayısı: 3", pdfPreview.TextContent, StringComparison.Ordinal);
        Assert.Contains("Başlık: Test Raporu", pdfPreview.TextContent, StringComparison.Ordinal);
        Assert.Contains("Yazar: Spotlight", pdfPreview.TextContent, StringComparison.Ordinal);
    }
}
