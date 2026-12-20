using Spotlight.Services;
using Spotlight.Services.Indexing;
using Xunit;

namespace Spotlight.Tests;

public sealed class TextFoldAndIndexTests
{
    [Fact]
    public void Fold_NormalizesAsciiAndTurkishCharacters()
    {
        Assert.Equal("", TextFold.Fold(""));
        Assert.Equal("iiissgguuoocc", TextFold.Fold("ıİIşŞğĞüÜöÖçÇ"));
        Assert.Equal("gunluk raporlar", TextFold.Fold("Günlük Raporlar"));
        Assert.Equal("yapiskan notlar", TextFold.Fold("Yapışkan Notlar"));
        Assert.Equal("istanbul cicek", TextFold.Fold("İSTANBUL ÇİÇEK"));
    }

    [Fact]
    public void Contains_MatchesFoldedSubstringsIncludingTurkish()
    {
        Assert.True(TextFold.Contains("Günlük", ""));
        Assert.True(TextFold.Contains("Günlük", "gunluk"));
        Assert.True(TextFold.Contains("İstanbul Şehir Rehberi", "sehir"));
        Assert.True(TextFold.Contains("AĞAÇÖREN", "agacoren"));
        Assert.True(TextFold.Contains("Işık", "isik"));
        Assert.False(TextFold.Contains("Not", "defter"));
        Assert.False(TextFold.Contains("ab", "abc"));
    }

    [Fact]
    public void StartsWith_MatchesFoldedPrefixesIncludingTurkish()
    {
        Assert.True(TextFold.StartsWith("İstanbul", "istan"));
        Assert.True(TextFold.StartsWith("Şubat_2026", "subat"));
        Assert.True(TextFold.StartsWith("Çalışma", "calis"));
        Assert.False(TextFold.StartsWith("Günlük", "luk"));
        Assert.False(TextFold.StartsWith("ab", "abc"));
    }

    [Fact]
    public void ContainsWordStart_MatchesAtStartAndAfterWordSeparators()
    {
        Assert.True(TextFold.ContainsWordStart("Not Defteri", "not"));
        Assert.True(TextFold.ContainsWordStart("Not Defteri", "defteri"));
        Assert.True(TextFold.ContainsWordStart("2026_Şubat-Rapor.pdf", "subat"));
        Assert.True(TextFold.ContainsWordStart("Proje(Özet)[Çalışma]", "ozet"));
        Assert.True(TextFold.ContainsWordStart("Proje(Özet)[Çalışma]", "calisma"));
        Assert.False(TextFold.ContainsWordStart("NotDefteri", "defteri"));
    }

    [Fact]
    public void VolumeIndex_AddAndResolvePath_BuildsNestedPath()
    {
        var index = new VolumeIndex('c', capacity: 16);
        Assert.Equal('C', index.Drive);

        // RootFrn defaults to 0, where NTFS root FRN (low 48 bits == 5) is treated as root.
        index.Add(100, 5, "Users", isDirectory: true);
        index.Add(101, 100, "ozgun", isDirectory: true);
        index.Add(102, 101, "rapor.pdf", isDirectory: false);

        Assert.Equal(3, index.Count);
        Assert.True(index.IsDirectory(0));
        Assert.False(index.IsDirectory(2));
        Assert.Equal(@"C:\Users\ozgun\rapor.pdf", index.ResolvePath(2));
    }

    [Fact]
    public void VolumeIndex_ResolvePath_ReturnsNullForOrphanCycleAndTombstoned()
    {
        var index = new VolumeIndex('D', capacity: 16);

        // 0: orphan (missing parent)
        index.Add(10, 9999, "orphan.txt", isDirectory: false);

        // 1, 2: cycle (20 <-> 21)
        index.Add(20, 21, "dirA", isDirectory: true);
        index.Add(21, 20, "dirB", isDirectory: true);

        // 3: valid then tombstoned
        index.Add(30, 5, "silinecek.txt", isDirectory: false);

        // 4, 5: parent valid then tombstoned -> child becomes orphan
        index.Add(40, 5, "Klasor", isDirectory: true);
        index.Add(41, 40, "icindeki.txt", isDirectory: false);

        Assert.Null(index.ResolvePath(0));
        Assert.Null(index.ResolvePath(1));
        Assert.Null(index.ResolvePath(2));
        Assert.Equal(@"D:\silinecek.txt", index.ResolvePath(3));
        Assert.Equal(@"D:\Klasor\icindeki.txt", index.ResolvePath(5));

        index.Remove(30);
        index.Remove(40);

        Assert.Null(index.ResolvePath(3));
        Assert.False(index.IsDirectory(3));
        Assert.Null(index.ResolvePath(4));
        Assert.Null(index.ResolvePath(5));
        Assert.Null(index.ResolvePath(-1));
        Assert.Null(index.ResolvePath(99));
    }

    [Fact]
    public void VolumeIndex_AddOrUpdate_Remove_And_Compact_MaintainConsistentState()
    {
        var index = new VolumeIndex('C', capacity: 8);
        index.Add(10, 5, "Docs", isDirectory: true);
        index.Add(11, 10, "eski.txt", isDirectory: false);
        index.Add(12, 10, "kalici.txt", isDirectory: false);

        index.AddOrUpdate(11, 10, "yeni.txt", isDirectory: false);
        Assert.Equal(3, index.Count);

        var oldHits = index.SearchInOrder(["eski"], null, 10, CancellationToken.None);
        Assert.Empty(oldHits);

        var newHits = index.SearchInOrder(["yeni"], null, 10, CancellationToken.None);
        Assert.Single(newHits);
        Assert.Equal(@"C:\Docs\yeni.txt", newHits[0].FullPath);

        index.Remove(12);
        Assert.Equal(2, index.Count);

        index.Compact();
        Assert.Equal(2, index.Count);

        var afterCompact = index.SearchInOrder(["yeni"], "txt", 10, CancellationToken.None);
        Assert.Single(afterCompact);
        Assert.Equal(@"C:\Docs\yeni.txt", afterCompact[0].FullPath);
        Assert.Empty(index.SearchInOrder(["kalici"], null, 10, CancellationToken.None));
    }

    [Fact]
    public void VolumeIndex_SearchTop_ExactMatchBeatsSubstring_AndCancelledTokenThrows()
    {
        var index = new VolumeIndex('C', capacity: 16);
        index.Add(10, 5, "Work", isDirectory: true);
        index.Add(11, 10, "my_rapor_backup.pdf", isDirectory: false);
        index.Add(12, 10, "rapor", isDirectory: false);
        index.Add(13, 10, "rapor_2026.pdf", isDirectory: false);

        static int Scorer(ReadOnlySpan<char> name, string[] terms)
        {
            string target = terms[0];
            if (TextFold.Fold(name.ToString()) == target) return 1000;
            if (TextFold.StartsWith(name, target)) return 500;
            return 100;
        }

        List<(FileRecord Record, int Score)> ranked =
            index.SearchTop(["rapor"], null, 10, Scorer, CancellationToken.None);

        Assert.Equal(3, ranked.Count);
        Assert.Equal("rapor", ranked[0].Record.FileName);
        Assert.Equal(1000, ranked[0].Score);
        Assert.Equal("rapor_2026.pdf", ranked[1].Record.FileName);
        Assert.Equal(500, ranked[1].Score);
        Assert.Equal("my_rapor_backup.pdf", ranked[2].Record.FileName);
        Assert.Equal(100, ranked[2].Score);

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.Throws<OperationCanceledException>(() =>
            index.SearchTop(["rapor"], null, 10, Scorer, cts.Token));
    }

    [Fact]
    public void VolumeIndex_SearchInOrder_FiltersByTermsExtensionAndLimitInIndexOrder()
    {
        var index = new VolumeIndex('C', capacity: 16);
        index.Add(10, 5, "Files", isDirectory: true);
        index.Add(11, 10, "Günlük_Rapor.pdf", isDirectory: false);
        index.Add(12, 10, "rapor.txt", isDirectory: false);
        index.Add(13, 10, "ikinci_rapor.pdf", isDirectory: false);
        index.Add(14, 9999, "orphan_rapor.pdf", isDirectory: false); // unresolved path skipped

        var pdfHits = index.SearchInOrder(["rapor"], "pdf", 10, CancellationToken.None);
        Assert.Equal(2, pdfHits.Count);
        Assert.Equal(@"C:\Files\Günlük_Rapor.pdf", pdfHits[0].FullPath);
        Assert.Equal(@"C:\Files\ikinci_rapor.pdf", pdfHits[1].FullPath);

        var turkishHits = index.SearchInOrder(["gunluk", "rapor"], null, 10, CancellationToken.None);
        Assert.Single(turkishHits);
        Assert.Equal("Günlük_Rapor.pdf", turkishHits[0].FileName);

        var limitedHits = index.SearchInOrder(["rapor"], null, 1, CancellationToken.None);
        Assert.Single(limitedHits);
        Assert.Equal("Günlük_Rapor.pdf", limitedHits[0].FileName);
    }
}

public class NtfsRootFrnTests
{
    [Fact]
    public void RootFrn_OfNtfsSystemDrive_HasRecordNumberFive()
    {
        char drive = char.ToUpperInvariant(Environment.GetFolderPath(Environment.SpecialFolder.Windows)[0]);
        if (!Spotlight.Services.Indexing.DriveDetection.IsNtfs(drive))
            return;

        ulong root = Spotlight.Services.Indexing.NtfsInterop.GetRootFileReferenceNumber(drive);

        // NTFS kok klasoru her zaman MFT kayit numarasi 5'tir.
        Assert.Equal(5UL, root & 0x0000FFFFFFFFFFFFUL);
    }
}
