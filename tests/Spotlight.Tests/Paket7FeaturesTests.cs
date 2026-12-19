using System.IO;
using Spotlight.Models;
using Spotlight.Services;
using Spotlight.Services.Indexing;
using Xunit;

namespace Spotlight.Tests;

public sealed class Paket7FeaturesTests
{
    private static int SimpleScorer(ReadOnlySpan<char> name, string[] terms)
    {
        int score = 0;
        foreach (string term in terms)
        {
            if (TextFold.StartsWith(name, term)) score += 300;
            else if (TextFold.Contains(name, term)) score += 150;
        }
        return score;
    }

    [Fact]
    public void TextFold_FuzzyScore_MatchesAbbreviationsAndRejectsNonMatchesOrShortTerms()
    {
        int vscScore = TextFold.FuzzyScore("Visual Studio Code", "vsc");
        int chromeScore = TextFold.FuzzyScore("Google Chrome", "chrm");

        Assert.True(vscScore > 0);
        Assert.True(chromeScore > 0);
        Assert.Equal(0, TextFold.FuzzyScore("Visual Studio Code", "xyz"));
        Assert.Equal(0, TextFold.FuzzyScore("Visual Studio Code", "v"));
        Assert.Equal(0, TextFold.FuzzyScore("Visual Studio Code", ""));
    }

    [Fact]
    public void VolumeIndex_BinaryCacheRoundTrip_PreservesMetadataPathsAndSearch()
    {
        var original = new VolumeIndex('d', capacity: 16)
        {
            RootFrn = 5
        };
        original.Add(10, 5, "Proje", isDirectory: true);
        original.Add(11, 10, "rapor.pdf", isDirectory: false);
        original.Add(12, 10, "notlar.txt", isDirectory: false);

        using var ms = new MemoryStream();
        using (var writer = new BinaryWriter(ms, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            original.WriteTo(writer);
        }

        ms.Position = 0;
        VolumeIndex reloaded;
        using (var reader = new BinaryReader(ms, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            reloaded = VolumeIndex.ReadFrom(reader);
        }

        Assert.Equal('D', reloaded.Drive);
        Assert.Equal(5UL, reloaded.RootFrn);
        Assert.Equal(original.Count, reloaded.Count);
        Assert.Equal(@"D:\Proje\rapor.pdf", reloaded.ResolvePath(1));
        Assert.Equal(@"D:\Proje\notlar.txt", reloaded.ResolvePath(2));

        List<(FileRecord Record, int Score)> hits =
            reloaded.SearchTop(["rapor"], null, 10, SimpleScorer, CancellationToken.None);

        Assert.Single(hits);
        Assert.Equal(@"D:\Proje\rapor.pdf", hits[0].Record.FullPath);
    }

    [Fact]
    public void VolumeIndex_MultiTermPathSearch_FindsMatchAcrossDirectoryAndFileName()
    {
        var index = new VolumeIndex('C', capacity: 16);
        index.Add(10, 5, "Proje", isDirectory: true);
        index.Add(11, 10, "rapor.pdf", isDirectory: false);
        index.Add(12, 5, "Diger", isDirectory: true);
        index.Add(13, 12, "rapor.pdf", isDirectory: false);

        List<(FileRecord Record, int Score)> topHits =
            index.SearchTop(["proje", "rapor"], null, 10, SimpleScorer, CancellationToken.None);

        Assert.Single(topHits);
        Assert.Equal(@"C:\Proje\rapor.pdf", topHits[0].Record.FullPath);

        List<FileRecord> orderedHits =
            index.SearchInOrder(["proje", "rapor"], null, 10, CancellationToken.None);

        Assert.Single(orderedHits);
        Assert.Equal(@"C:\Proje\rapor.pdf", orderedHits[0].FullPath);
    }

    [Fact]
    public void VolumeIndex_Exclusions_FilterOutExcludedPathsInSearchTopAndSearchInOrder()
    {
        var index = new VolumeIndex('C', capacity: 16);
        index.Add(10, 5, "App", isDirectory: true);
        index.Add(11, 10, "node_modules", isDirectory: true);
        index.Add(12, 11, "index.js", isDirectory: false);
        index.Add(13, 10, "index.js", isDirectory: false);

        string[] exclusions = ["node_modules"];

        List<(FileRecord Record, int Score)> topHits =
            index.SearchTop(["index"], null, 10, SimpleScorer, CancellationToken.None, excludedPaths: exclusions);

        Assert.Single(topHits);
        Assert.Equal(@"C:\App\index.js", topHits[0].Record.FullPath);

        List<FileRecord> orderedHits =
            index.SearchInOrder(["index"], null, 10, CancellationToken.None, excludedPaths: exclusions);

        Assert.Single(orderedHits);
        Assert.Equal(@"C:\App\index.js", orderedHits[0].FullPath);
    }

    [Fact]
    public void VolumeIndex_FuzzySearch_MatchesWhenEnabledAndSkipsWhenDisabled()
    {
        var index = new VolumeIndex('C', capacity: 16);
        index.Add(10, 5, "Apps", isDirectory: true);
        index.Add(11, 10, "Visual Studio Code.lnk", isDirectory: false);

        List<(FileRecord Record, int Score)> fuzzyOn =
            index.SearchTop(["vsc"], null, 10, SimpleScorer, CancellationToken.None, enableFuzzy: true);

        Assert.Single(fuzzyOn);
        Assert.Equal(@"C:\Apps\Visual Studio Code.lnk", fuzzyOn[0].Record.FullPath);

        List<(FileRecord Record, int Score)> fuzzyOff =
            index.SearchTop(["vsc"], null, 10, SimpleScorer, CancellationToken.None, enableFuzzy: false);

        Assert.Empty(fuzzyOff);
    }

    [Fact]
    public void QuickActionsService_Match_RecognizesUrlsWebSearchAndSystemCommands()
    {
        List<SearchResultItem> urlResults = QuickActionsService.Match("https://example.com");
        Assert.Single(urlResults);
        Assert.True(urlResults[0].IsWebAction);
        Assert.Equal("https://example.com", urlResults[0].WebUrl);

        List<SearchResultItem> webResults = QuickActionsService.Match("g dotnet 10");
        Assert.Single(webResults);
        Assert.True(webResults[0].IsWebAction);
        Assert.Contains("google.com/search", webResults[0].WebUrl!, StringComparison.OrdinalIgnoreCase);

        List<SearchResultItem> lockResults = QuickActionsService.Match("kilitle");
        Assert.Single(lockResults);
        Assert.True(lockResults[0].IsSystemCommand);
        Assert.Equal("lock", lockResults[0].SystemCommandId);

        List<SearchResultItem> sleepResults = QuickActionsService.Match("sleep");
        Assert.Single(sleepResults);
        Assert.True(sleepResults[0].IsSystemCommand);
        Assert.Equal("sleep", sleepResults[0].SystemCommandId);
    }

    [Fact]
    public void LocalIndexService_ParseExclusions_SplitsAndTrimsCommaAndSemicolonLists()
    {
        IReadOnlyList<string> parsed = LocalIndexService.ParseExclusions("node_modules, .git ; Temp");
        Assert.Equal(["node_modules", ".git", "Temp"], parsed);

        Assert.Empty(LocalIndexService.ParseExclusions(null));
        Assert.Empty(LocalIndexService.ParseExclusions("   "));
    }

    [Fact]
    public void AppSettings_Paket7DefaultsAndResetToDefaults_WorkWithoutPersisting()
    {
        var defaults = new AppSettings();
        Assert.Equal("", defaults.ExcludedPaths);
        Assert.True(defaults.EnableFuzzySearch);
        Assert.True(defaults.EnableWebAndSystemCommands);
        Assert.True(defaults.EnableIndexDiskCache);

        var modified = new AppSettings
        {
            ExcludedPaths = "node_modules,.git",
            EnableFuzzySearch = false,
            EnableWebAndSystemCommands = false,
            EnableIndexDiskCache = false
        };

        modified.ResetToDefaults();

        Assert.Equal("", modified.ExcludedPaths);
        Assert.True(modified.EnableFuzzySearch);
        Assert.True(modified.EnableWebAndSystemCommands);
        Assert.True(modified.EnableIndexDiskCache);
    }
}
