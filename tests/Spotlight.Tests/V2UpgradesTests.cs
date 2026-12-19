using System.Globalization;
using System.Text.Json;
using Spotlight.Models;
using Spotlight.Services;
using Spotlight.Services.Calc;
using Spotlight.Services.Indexing;
using Xunit;

namespace Spotlight.Tests;

public sealed class V2UpgradesTests
{
    [Theory]
    [InlineData("100 km to mi", 62.1371192237, "mi")]
    [InlineData("32 f to c", 0.0, "°C")]
    [InlineData("256 mb to gb", 0.256, "GB")]
    [InlineData("1024 kib to mib", 1.0, "MiB")]
    [InlineData("2 h to min", 120.0, "min")]
    [InlineData("100 kmh to mph", 62.1371192237, "mph")]
    public void UnitAndBaseConverter_TryConvert_ConvertsUnitsAccurately(
        string query,
        double expectedValue,
        string expectedSymbol)
    {
        bool ok = UnitAndBaseConverter.TryConvert(query, out SearchResultItem? item);

        Assert.True(ok);
        Assert.NotNull(item);
        Assert.True(item!.IsCalculation);
        Assert.Equal("Birim", item.CustomMeta);
        Assert.EndsWith(" " + expectedSymbol, item.FileName, StringComparison.Ordinal);
        Assert.True(double.TryParse(
            item.CalculationCopyText,
            NumberStyles.Float,
            CultureInfo.CurrentCulture,
            out double actual));
        Assert.Equal(expectedValue, actual, precision: 6);
    }

    [Theory]
    [InlineData("0xFF", "255", "0xFF = 255")]
    [InlineData("0b1010", "10", "0b1010 = 10")]
    [InlineData("255 to hex", "0xFF", "0xFF")]
    [InlineData("10 to bin", "0b1010", "0b1010")]
    [InlineData("8 to oct", "0o10", "0o10")]
    public void UnitAndBaseConverter_TryConvert_ConvertsNumberBases(
        string query,
        string expectedCopyText,
        string expectedFileName)
    {
        bool ok = UnitAndBaseConverter.TryConvert(query, out SearchResultItem? item);

        Assert.True(ok);
        Assert.NotNull(item);
        Assert.True(item!.IsCalculation);
        Assert.Equal("Taban", item.CustomMeta);
        Assert.Equal(expectedCopyText, item.CalculationCopyText);
        Assert.Equal(expectedFileName, item.FileName);
    }

    [Fact]
    public void UnitAndBaseConverter_TryConvert_ParsesHexColorWithPreviewAndNoActionGlyph()
    {
        bool ok = UnitAndBaseConverter.TryConvert("#0A84FF", out SearchResultItem? item);

        Assert.True(ok);
        Assert.NotNull(item);
        Assert.Equal("#0A84FF", item!.PreviewColorHex);
        Assert.True(item.HasColorPreview);
        Assert.Equal("Renk", item.CustomMeta);
        Assert.Null(item.ActionGlyph);
        Assert.False(item.HasActionGlyph);
        Assert.True(item.IsCalculation);
        Assert.Equal("#0A84FF", item.CalculationCopyText);
        Assert.Contains("rgb(10, 132, 255)", item.CustomSubtitle, StringComparison.Ordinal);
    }

    [Fact]
    public void UnitAndBaseConverter_TryConvert_ResolvesNowAndUnixTimestamp()
    {
        Assert.True(UnitAndBaseConverter.TryConvert("now", out SearchResultItem? nowItem));
        Assert.NotNull(nowItem);
        Assert.Equal("Tarih", nowItem!.CustomMeta);
        Assert.True(nowItem.IsCalculation);
        Assert.Contains("Unix:", nowItem.CustomSubtitle, StringComparison.Ordinal);

        Assert.True(UnitAndBaseConverter.TryConvert("ts 1700000000", out SearchResultItem? tsItem));
        Assert.NotNull(tsItem);
        Assert.Equal("Tarih", tsItem!.CustomMeta);
        Assert.True(tsItem.IsCalculation);
        string expectedUtc = DateTimeOffset.FromUnixTimeSeconds(1700000000)
            .ToUniversalTime()
            .ToString("dd.MM.yyyy HH:mm:ss", CultureInfo.InvariantCulture);
        Assert.Contains($"UTC: {expectedUtc}", tsItem.CustomSubtitle, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("yt dotnet", "youtube.com/results", "dotnet")]
    [InlineData("gh spotlight", "github.com/search", "spotlight")]
    [InlineData("tr merhaba", "translate.google.com", "merhaba")]
    [InlineData("g test", "google.com/search", "test")]
    public void QuickActionsService_Match_ResolvesDefaultWebShortcuts(
        string query,
        string expectedHostPath,
        string expectedTerm)
    {
        List<SearchResultItem> results = QuickActionsService.Match(query);

        Assert.Single(results);
        SearchResultItem item = results[0];
        Assert.True(item.IsWebAction);
        Assert.NotNull(item.WebUrl);
        Assert.Contains(expectedHostPath, item.WebUrl, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(expectedTerm, item.WebUrl, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("Web", item.CustomMeta);
    }

    [Fact]
    public void IndexIpcProtocol_Dtos_RoundTripThroughJson()
    {
        var request = new IndexIpcRequest(
            Op: "search",
            Query: "rapor ext:pdf",
            Limit: 120,
            SmartRanking: false,
            ExcludedPaths: ["node_modules", ".git"],
            EnableFuzzy: true);

        string reqJson = JsonSerializer.Serialize(request, IndexIpcProtocol.JsonOptions);
        IndexIpcRequest? decodedReq = JsonSerializer.Deserialize<IndexIpcRequest>(reqJson, IndexIpcProtocol.JsonOptions);

        Assert.NotNull(decodedReq);
        Assert.Equal(request.Op, decodedReq!.Op);
        Assert.Equal(request.Query, decodedReq.Query);
        Assert.Equal(request.Limit, decodedReq.Limit);
        Assert.Equal(request.SmartRanking, decodedReq.SmartRanking);
        Assert.Equal(request.ExcludedPaths, decodedReq.ExcludedPaths);
        Assert.Equal(request.EnableFuzzy, decodedReq.EnableFuzzy);

        var response = new IndexIpcResponse(
            Ok: true,
            Ready: true,
            StatusText: "10.000 kayıt · 2 birim",
            TotalFiles: 10_000,
            ApproximateBytes: 4_194_304,
            Volumes:
            [
                new VolumeStatDto('C', 7_500, 3_145_728, false),
                new VolumeStatDto('D', 2_500, 1_048_576, true)
            ],
            Hits:
            [
                new FileRecord(@"C:\Belgeler\rapor.pdf", "rapor.pdf", false),
                new FileRecord(@"D:\Arsiv", "Arsiv", true)
            ]);

        string respJson = JsonSerializer.Serialize(response, IndexIpcProtocol.JsonOptions);
        IndexIpcResponse? decodedResp = JsonSerializer.Deserialize<IndexIpcResponse>(respJson, IndexIpcProtocol.JsonOptions);

        Assert.NotNull(decodedResp);
        Assert.True(decodedResp!.Ok);
        Assert.True(decodedResp.Ready);
        Assert.Equal(response.StatusText, decodedResp.StatusText);
        Assert.Equal(response.TotalFiles, decodedResp.TotalFiles);
        Assert.Equal(response.ApproximateBytes, decodedResp.ApproximateBytes);
        Assert.Equal(response.Volumes!, decodedResp.Volumes!);
        Assert.Equal(response.Hits!, decodedResp.Hits!);
    }

    [Fact]
    public void LocalIndexService_ExclusionsAndStatsApi_ReturnConsistentResults()
    {
        IReadOnlyList<string> parsed = LocalIndexService.ParseExclusions("node_modules; .git , bin, obj");
        Assert.Equal(["node_modules", ".git", "bin", "obj"], parsed);
        Assert.Empty(LocalIndexService.ParseExclusions(null));
        Assert.Empty(LocalIndexService.ParseExclusions("  ; , "));

        IReadOnlyList<VolumeStat> stats = LocalIndexService.Instance.GetVolumeStats();
        Assert.NotNull(stats);
        foreach (VolumeStat stat in stats)
        {
            Assert.True(char.IsLetter(stat.Drive));
            Assert.True(stat.FileCount >= 0);
            Assert.True(stat.ApproximateBytes >= 0);
        }

        if (!LocalIndexService.Instance.IsReady)
            Assert.False(LocalIndexService.Instance.IsUsingIndexService);
    }

    [Fact]
    public void ThemePreset_Get_Sistem_ReturnsExpectedPresetWithFrozenBrushes()
    {
        ThemePreset sistem = ThemePreset.Get(AppTheme.Sistem);

        Assert.Equal(AppTheme.Sistem, sistem.Id);
        Assert.Equal("Sistem", sistem.Name);
        Assert.False(string.IsNullOrWhiteSpace(sistem.Description));
        Assert.True(sistem.PreviewSurface.IsFrozen);
        Assert.True(sistem.PreviewAccent.IsFrozen);
        Assert.True(sistem.PreviewText.IsFrozen);
        Assert.True(sistem.PreviewSubText.IsFrozen);
        Assert.True(sistem.PreviewBorder.IsFrozen);
    }

    [Fact]
    public void AppSettings_V2DefaultsAndResetToDefaults_WorkInMemoryWithoutPersisting()
    {
        var defaults = new AppSettings();
        Assert.False(defaults.ShowPreviewPane);
        Assert.True(defaults.ShowFrequentWhenEmpty);
        Assert.True(defaults.PreferIndexService);
        Assert.Contains("g=https://", defaults.CustomWebShortcuts, StringComparison.Ordinal);
        Assert.Contains("yt=https://", defaults.CustomWebShortcuts, StringComparison.Ordinal);
        Assert.Contains("gh=https://", defaults.CustomWebShortcuts, StringComparison.Ordinal);
        Assert.Contains("tr=https://", defaults.CustomWebShortcuts, StringComparison.Ordinal);

        var modified = new AppSettings
        {
            ShowPreviewPane = true,
            ShowFrequentWhenEmpty = false,
            PreferIndexService = false,
            CustomWebShortcuts = "ddg=https://duckduckgo.com/?q={q}"
        };

        var raised = new HashSet<string?>();
        modified.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        modified.ResetToDefaults();

        Assert.False(modified.ShowPreviewPane);
        Assert.True(modified.ShowFrequentWhenEmpty);
        Assert.True(modified.PreferIndexService);
        Assert.Equal(defaults.CustomWebShortcuts, modified.CustomWebShortcuts);

        Assert.Contains(nameof(AppSettings.ShowPreviewPane), raised);
        Assert.Contains(nameof(AppSettings.ShowFrequentWhenEmpty), raised);
        Assert.Contains(nameof(AppSettings.PreferIndexService), raised);
        Assert.Contains(nameof(AppSettings.CustomWebShortcuts), raised);
    }
}
