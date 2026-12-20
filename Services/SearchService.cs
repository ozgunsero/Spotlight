using System.IO;
using Spotlight.Models;
using Spotlight.Services.Apps;
using Spotlight.Services.Calc;
using Spotlight.Services.Indexing;

namespace Spotlight.Services;

/// <summary>Aramanin o an calisip calisamayacagi.</summary>
public enum SearchStatus
{
    /// <summary>Dosya indeksi hazir; arama calisiyor.</summary>
    Ok,

    /// <summary>Indeks henuz hazir degil (kuruluyor, yetki yok veya kapali).</summary>
    IndexNotReady
}

/// <summary>
/// Arama cephesi.
///
/// Iki kaynagi birlestirir:
///   1. Kurulu uygulamalar  (AppCatalog — Store/UWP dahil, listenin en ustunde)
///   2. Dosyalar            (LocalIndexService — NTFS MFT indeksi)
///
/// Uygulama sonuclari dosya indeksinden bagimsizdir: indeks daha kuruluyorken bile
/// "Not Defteri" gibi sonuclar gelmeye devam eder.
/// </summary>
public sealed class SearchService
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>Tum davranis ayarlari canli ayar nesnesinden okunur.</summary>
    private static AppSettings S => AppSettings.Current;

    /// <summary>Indeksten cekilecek ham sonuc sayisi (yeniden siralama havuzu).</summary>
    public int FetchLimit => S.FetchLimit;

    /// <summary>Kullaniciya gosterilecek nihai sonuc sayisi.</summary>
    public int DisplayLimit => S.DisplayLimit;

    /// <summary>Kapatilirsa indeksin kendi sirasi korunur.</summary>
    public bool EnableSmartRanking => S.SmartRanking;

    public SearchStatus CheckStatus() =>
        LocalIndexService.Instance.IsReady ? SearchStatus.Ok : SearchStatus.IndexNotReady;

    // =====================================================================
    //  Arama
    // =====================================================================

    public async Task<IReadOnlyList<SearchResultItem>> SearchAsync(string query, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(query))
            return Array.Empty<SearchResultItem>();

        string trimmed = query.Trim();

        // 1. Yol gezgini (C:\... veya D:/...)
        if (IsPathNavigationQuery(trimmed))
        {
            List<SearchResultItem> nav = await Task
                .Run(() => BrowsePath(trimmed, ct), ct)
                .ConfigureAwait(false);
            ApplyCategoryHeaders(nav);
            return nav;
        }

        // 2. Pano gecmisi oneki ("cb" veya "cb ...")
        if (S.EnableClipboardHistory &&
            (trimmed.Equals("cb", StringComparison.OrdinalIgnoreCase) ||
             trimmed.StartsWith("cb ", StringComparison.OrdinalIgnoreCase)))
        {
            string filter = trimmed.Length > 2 ? trimmed[2..].Trim() : string.Empty;
            List<SearchResultItem> cbItems = ClipboardHistoryService.Instance.Search(filter, DisplayLimit);
            AssignCategory(cbItems, "Pano Geçmişi");
            ApplyCategoryHeaders(cbItems);
            return cbItems;
        }

        // 3. Acik pencereler oneki ("w" veya "w ...")
        if (S.EnableWindowSwitcher &&
            (trimmed.Equals("w", StringComparison.OrdinalIgnoreCase) ||
             trimmed.StartsWith("w ", StringComparison.OrdinalIgnoreCase)))
        {
            string filter = trimmed.Length > 1 ? trimmed[1..].Trim() : string.Empty;
            List<SearchResultItem> winItems = WindowSwitcherService.Search(filter, DisplayLimit);
            AssignCategory(winItems, "Açık Pencereler");
            ApplyCategoryHeaders(winItems);
            return winItems;
        }

        // 4. Metin parcaciklari oneki ("sn" veya "sn ...")
        if (S.EnableSnippets &&
            (trimmed.Equals("sn", StringComparison.OrdinalIgnoreCase) ||
             trimmed.StartsWith("sn ", StringComparison.OrdinalIgnoreCase)))
        {
            string filter = trimmed.Length > 2 ? trimmed[2..].Trim() : string.Empty;
            List<SearchResultItem> snItems = SnippetService.Instance.Search(filter, prefixMode: true, DisplayLimit);
            AssignCategory(snItems, "Metin Parçacıkları");
            ApplyCategoryHeaders(snItems);
            return snItems;
        }

        // 5. Icerik aramasi ("content:", "icerik:", "içerik:")
        if (trimmed.StartsWith("content:", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("icerik:", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("içerik:", StringComparison.OrdinalIgnoreCase))
        {
            List<SearchResultItem> contentItems = await ContentSearchService
                .SearchAsync(trimmed, ct, DisplayLimit)
                .ConfigureAwait(false);
            AssignCategory(contentItems, "İçerik Eşleşmeleri");
            ApplyCategoryHeaders(contentItems);
            return contentItems;
        }

        // Hesap makinesi, birim/taban/renk ve doviz/kripto donusturucu: sonuc en uste gelir.
        SearchResultItem? calculation = S.EnableCalculator ? BuildCalculationResult(query) : null;
        if (calculation is null && S.EnableCalculator && UnitAndBaseConverter.TryConvert(query, out SearchResultItem? converted))
            calculation = converted;
        if (calculation is null && S.EnableCurrencyConverter && CurrencyConverterService.TryConvert(query, out SearchResultItem? currency))
            calculation = currency;
        if (calculation is not null)
            calculation.Category ??= "Hesap & Dönüşüm";

        // Hizli eylemler: web aramasi, sistem komutlari, URL.
        List<SearchResultItem> quickActions = S.EnableWebAndSystemCommands
            ? QuickActionsService.Match(query)
            : new List<SearchResultItem>();
        AssignCategory(quickActions, "Hızlı Eylemler");

        // Windows Ayarlari, acik pencereler ve metin parcaciklari.
        List<SearchResultItem> windowsSettings = S.EnableWindowsSettingsSearch
            ? WindowsSettingsCatalog.Search(query, 4)
            : new List<SearchResultItem>();
        AssignCategory(windowsSettings, "Windows Ayarları");

        List<SearchResultItem> windows = S.EnableWindowSwitcher
            ? WindowSwitcherService.Search(query, 3)
            : new List<SearchResultItem>();
        AssignCategory(windows, "Açık Pencereler");

        List<SearchResultItem> snippets = S.EnableSnippets
            ? SnippetService.Instance.Search(query, prefixMode: false, 3)
            : new List<SearchResultItem>();
        AssignCategory(snippets, "Metin Parçacıkları");

        // Uygulamalar dosya indeksinden bagimsiz aranir.
        List<SearchResultItem> apps = S.SearchApps ? BuildAppResults(query) : new List<SearchResultItem>();
        AssignCategory(apps, "Uygulamalar");

        ParsedQuery parsed = QueryParser.Parse(query);
        var files = new List<SearchResultItem>();
        IReadOnlyList<string> exclusions = LocalIndexService.ParseExclusions(S.ExcludedPaths);

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();

            List<FileRecord> raw = await Task
                .Run(() => SearchFilesAndFolders(query, parsed, exclusions, ct), ct)
                .ConfigureAwait(false);

            if (raw.Count > 0)
                files = await Task.Run(() => RankAndDescribe(raw, query, parsed, ct), ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }

        // Sira: hesaplama > hizli eylemler > Windows Ayarlari > pencereler > snippets > uygulamalar > dosyalar.
        var merged = new List<SearchResultItem>(DisplayLimit);

        if (calculation is not null && merged.Count < DisplayLimit)
            merged.Add(calculation);

        AddUpToLimit(merged, quickActions, DisplayLimit);
        AddUpToLimit(merged, windowsSettings, DisplayLimit);
        AddUpToLimit(merged, windows, DisplayLimit);
        AddUpToLimit(merged, snippets, DisplayLimit);
        AddUpToLimit(merged, apps, DisplayLimit);
        AddUpToLimit(merged, files, DisplayLimit);

        ApplyCategoryHeaders(merged);
        return merged;
    }

    /// <summary>Sorgu bosken sabitlenen ve en sik kullanilan ogeleri dondurur.</summary>
    public List<SearchResultItem> GetEmptyQuerySuggestions(int limit = 8)
    {
        if (limit <= 0)
            return new List<SearchResultItem>();

        IReadOnlyList<(string Key, string DisplayName, bool IsApp, bool IsFolder, bool IsPinned, int Score)> suggestions =
            UsageTracker.Instance.GetTopSuggestions(limit);

        var results = new List<SearchResultItem>(suggestions.Count);
        foreach ((string key, string displayName, bool isApp, bool isFolder, bool isPinned, int score) in suggestions)
        {
            long size = -1;
            DateTime? modified = null;

            if (!isApp && S.ShowMeta)
            {
                try
                {
                    if (isFolder)
                    {
                        var dir = new DirectoryInfo(key);
                        if (dir.Exists) modified = dir.LastWriteTime;
                    }
                    else
                    {
                        var file = new FileInfo(key);
                        if (file.Exists)
                        {
                            size = file.Length;
                            modified = file.LastWriteTime;
                        }
                    }
                }
                catch
                {
                    // Erisim reddedildi / yol cok uzun: meta olmadan gosteririz.
                }
            }

            results.Add(new SearchResultItem
            {
                FullPath = key,
                FileName = displayName,
                IsFolder = isFolder,
                AppParsingName = isApp ? key : null,
                IsPinned = isPinned,
                Size = size,
                Modified = modified,
                Rank = score
            });
        }

        return results;
    }

    /// <summary>Sorgu bir matematik ifadesiyse sonuc satirini uretir.</summary>
    private static SearchResultItem? BuildCalculationResult(string query)
    {
        if (!CalculatorService.TryCalculate(query, out CalculationResult calc)) return null;

        return new SearchResultItem
        {
            FullPath = calc.CopyText,
            FileName = calc.Display,
            CalculationCopyText = calc.CopyText,
            CalculationExpression = query.Trim(),
            Size = -1,
            Rank = int.MaxValue
        };
    }

    /// <summary>Sorgu terimlerini ayirir, uzanti filtrelerini atlar ve metin katlama uygular.</summary>
    private static string[] ExtractFoldedTerms(string query) =>
        query
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(part => !part.StartsWith("ext:", StringComparison.OrdinalIgnoreCase)
                        && !(part.StartsWith("*.", StringComparison.Ordinal) && part.Length > 2))
            .Select(TextFold.Fold)
            .ToArray();

    /// <summary>Uygulama katalogunda ara ve sonuc ogelerine cevir.</summary>
    private static List<SearchResultItem> BuildAppResults(string query)
    {
        string[] terms = ExtractFoldedTerms(query);

        if (terms.Length == 0) return new List<SearchResultItem>();

        var results = new List<SearchResultItem>();

        foreach ((AppEntry entry, int score) in AppCatalog.Instance.Search(terms, S.AppResultLimit, S.EnableFuzzySearch))
        {
            results.Add(new SearchResultItem
            {
                FullPath = entry.Target,
                FileName = entry.DisplayName,
                AppParsingName = entry.ShellParsingName,
                Size = -1,
                Rank = score + UsageTracker.Instance.GetBonus(entry.ShellParsingName)
            });
        }

        return results.OrderByDescending(r => r.Rank).ToList();
    }

    // =====================================================================
    //  Siralama + zenginlestirme
    // =====================================================================

    private static void AddUpToLimit(List<SearchResultItem> target, List<SearchResultItem> source, int limit)
    {
        if (source.Count > 0 && target.Count < limit)
            target.AddRange(source.Take(limit - target.Count));
    }

    private static void AssignCategory(List<SearchResultItem> items, string category)
    {
        foreach (SearchResultItem item in items)
            item.Category ??= category;
    }

    private static void ApplyCategoryHeaders(List<SearchResultItem> items)
    {
        if (!S.GroupResultsByCategory)
        {
            foreach (SearchResultItem item in items)
                item.ShowCategoryHeader = false;
            return;
        }

        string? prevCategory = null;
        foreach (SearchResultItem item in items)
        {
            bool show = !string.IsNullOrEmpty(item.Category) &&
                        !string.Equals(item.Category, prevCategory, StringComparison.Ordinal);
            item.ShowCategoryHeader = show;
            prevCategory = item.Category;
        }
    }

    private static bool IsPathNavigationQuery(string trimmed) =>
        trimmed.Length >= 3 &&
        char.IsLetter(trimmed[0]) &&
        trimmed[1] == ':' &&
        (trimmed[2] == '\\' || trimmed[2] == '/');

    private List<SearchResultItem> BrowsePath(string trimmed, CancellationToken ct)
    {
        string normalized = trimmed.Replace('/', '\\');
        string dirPart;
        string nameFilter;

        if (normalized[^1] == '\\' || Directory.Exists(normalized))
        {
            dirPart = normalized;
            nameFilter = string.Empty;
        }
        else
        {
            int lastSep = normalized.LastIndexOf('\\');
            if (lastSep < 2)
                return new List<SearchResultItem>();

            dirPart = normalized[..(lastSep + 1)];
            nameFilter = normalized[(lastSep + 1)..].Trim();
        }

        if (!Directory.Exists(dirPart))
            return new List<SearchResultItem>();

        string foldedFilter = nameFilter.Length > 0 ? TextFold.Fold(nameFilter) : string.Empty;
        bool readMeta = S.ShowMeta;
        var entries = new List<(SearchResultItem Item, bool IsFolder, bool StartsWith)>();

        try
        {
            var dirInfo = new DirectoryInfo(dirPart);
            foreach (FileSystemInfo fsi in dirInfo.EnumerateFileSystemInfos())
            {
                ct.ThrowIfCancellationRequested();

                string name = fsi.Name;
                bool startsWith = true;
                if (foldedFilter.Length > 0)
                {
                    startsWith = TextFold.StartsWith(name, foldedFilter);
                    if (!startsWith && !TextFold.Contains(name, foldedFilter))
                        continue;
                }

                bool isFolder = (fsi.Attributes & FileAttributes.Directory) != 0;
                long size = -1;
                DateTime? modified = null;

                if (readMeta)
                {
                    try
                    {
                        modified = fsi.LastWriteTime;
                        if (!isFolder && fsi is FileInfo fi)
                            size = fi.Length;
                    }
                    catch
                    {
                        // Erisim reddedildi / yol cok uzun: meta olmadan gosteririz.
                    }
                }

                entries.Add((new SearchResultItem
                {
                    FullPath = fsi.FullName,
                    FileName = name,
                    IsFolder = isFolder,
                    Size = size,
                    Modified = modified,
                    Category = "Klasör Gezgini"
                }, isFolder, startsWith));
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return new List<SearchResultItem>();
        }

        return entries
            .OrderByDescending(e => e.IsFolder)
            .ThenByDescending(e => e.StartsWith)
            .ThenBy(e => e.Item.FileName, StringComparer.OrdinalIgnoreCase)
            .Take(DisplayLimit)
            .Select(e => e.Item)
            .ToList();
    }

    /// <summary>Sonuclarda klasorlere ayrilan en fazla yer.</summary>
    private int MaxFolderResults => Math.Max(3, DisplayLimit / 4);

    /// <summary>
    /// Dosya aramasina ek olarak yalnizca klasorleri arar ve sonuclari birlestirir.
    /// Klasorler dosyalarla ayni havuzda yarisinca (.exe/.lnk bonuslari, ayni adli
    /// cok sayida dosya) ilk sonuclara giremiyordu; ayri sorgu bunu garanti eder.
    /// </summary>
    private List<FileRecord> SearchFilesAndFolders(
        string query, ParsedQuery parsed, IReadOnlyList<string> exclusions, CancellationToken ct)
    {
        List<FileRecord> raw = LocalIndexService.Instance.Search(
            query, FetchLimit, ct, EnableSmartRanking, exclusions, S.EnableFuzzySearch);

        // "file:" / "folder:" ya da uzanti filtresi varsa kullanicinin istegi aynen uygulanir.
        if (parsed.OnlyFiles || parsed.OnlyFolders || parsed.Extensions.Length > 0 || parsed.IncludeTerms.Length == 0)
            return raw;

        ct.ThrowIfCancellationRequested();

        List<FileRecord> folders = LocalIndexService.Instance.Search(
            query + " folder:", MaxFolderResults * 4, ct, EnableSmartRanking, exclusions, enableFuzzy: false);

        if (folders.Count == 0)
            return raw;

        var seen = new HashSet<string>(raw.Count + folders.Count, StringComparer.OrdinalIgnoreCase);
        foreach (FileRecord record in raw)
            seen.Add(record.FullPath);

        foreach (FileRecord folder in folders)
        {
            if (seen.Add(folder.FullPath))
                raw.Add(folder);
        }

        return raw;
    }

    /// <summary>
    /// Adinda tum arama terimleri gecen klasorleri ayri bir grup olarak one alir
    /// (en fazla <see cref="MaxFolderResults"/>), ardindan dosyalar gelir; kalan
    /// (yalnizca yolda ya da bulanik eslesen) klasorler sona eklenir. Her grup kendi
    /// icinde puan sirasini korur.
    /// </summary>
    private IEnumerable<FileRecord> GroupFoldersFirst(IEnumerable<FileRecord> ordered, string[] foldedTerms)
    {
        List<FileRecord> all = ordered.ToList();
        List<FileRecord> topFolders = all
            .Where(r => r.IsFolder && foldedTerms.All(term => TextFold.Contains(r.FileName, term)))
            .Take(MaxFolderResults)
            .ToList();
        if (topFolders.Count == 0)
            return all;

        var topSet = new HashSet<string>(topFolders.Select(r => r.FullPath), StringComparer.OrdinalIgnoreCase);

        return topFolders
            .Concat(all.Where(r => !r.IsFolder))
            .Concat(all.Where(r => r.IsFolder && !topSet.Contains(r.FullPath)));
    }

    private List<SearchResultItem> RankAndDescribe(List<FileRecord> raw, string query, ParsedQuery parsed, CancellationToken ct)
    {
        IEnumerable<FileRecord> ordered = raw;

        if (EnableSmartRanking)
        {
            string[] foldedTerms = ExtractFoldedTerms(query);
            string fullFolded = string.Join(' ', foldedTerms);

            ordered = raw
                .Select(r => (Item: r, Score: Score(r, foldedTerms, fullFolded) + UsageTracker.Instance.GetBonus(r.FullPath)))
                .OrderByDescending(x => x.Score)
                .ThenBy(x => x.Item.FullPath.Length)
                .ThenBy(x => x.Item.FileName, StringComparer.OrdinalIgnoreCase)
                .Select(x => x.Item);
        }

        ordered = GroupFoldersFirst(ordered, parsed.IncludeTerms);

        bool hasMetaFilters = parsed.HasMetadataFilters;
        bool readMeta = S.ShowMeta || hasMetaFilters;

        // Boyut/tarih filtresi varsa tum adaylardan okuyup suzeriz; yoksa yalnizca ilk DisplayLimit alinir.
        List<FileRecord> candidates = (hasMetaFilters ? ordered : ordered.Take(DisplayLimit)).ToList();

        if (!readMeta)
        {
            var fastResults = new List<SearchResultItem>(candidates.Count);
            foreach (FileRecord r in candidates)
            {
                ct.ThrowIfCancellationRequested();
                fastResults.Add(new SearchResultItem
                {
                    FullPath = r.FullPath,
                    FileName = r.FileName,
                    IsFolder = r.IsFolder,
                    Size = -1,
                    Modified = null,
                    Category = r.IsFolder ? "Klasörler" : "Dosyalar"
                });
            }

            return fastResults;
        }

        var results = new SearchResultItem[candidates.Count];

        // Boyut/tarih yalnizca secilen adaylar icin diskten okunur.
        Parallel.For(0, candidates.Count, new ParallelOptions
        {
            MaxDegreeOfParallelism = 4,
            CancellationToken = ct
        }, i =>
        {
            FileRecord r = candidates[i];
            long size = -1;
            DateTime? modified = null;

            try
            {
                if (r.IsFolder)
                {
                    var dir = new DirectoryInfo(r.FullPath);
                    if (dir.Exists) modified = dir.LastWriteTime;
                }
                else
                {
                    var file = new FileInfo(r.FullPath);
                    if (file.Exists)
                    {
                        size = file.Length;
                        modified = file.LastWriteTime;
                    }
                }
            }
            catch
            {
                // Erisim reddedildi / yol cok uzun: meta olmadan gosteririz.
            }

            results[i] = new SearchResultItem
            {
                FullPath = r.FullPath,
                FileName = r.FileName,
                IsFolder = r.IsFolder,
                Size = size,
                Modified = modified,
                Category = r.IsFolder ? "Klasörler" : "Dosyalar"
            };
        });

        if (!hasMetaFilters)
            return new List<SearchResultItem>(results);

        return results
            .Where(item => parsed.MatchesMetadata(item.Size, item.Modified))
            .Take(DisplayLimit)
            .ToList();
    }

    /// <summary>
    /// Launcher hissi veren basit puanlama: tam eslesme > onek eslesme > kelime basi > icerir;
    /// uygulamalar ve kisayollar one cikar, derin/gecici yollar geri duser.
    /// </summary>
    private static int Score(FileRecord item, string[] foldedTerms, string fullFolded)
    {
        ReadOnlySpan<char> name = item.FileName;
        ReadOnlySpan<char> nameNoExt = Path.GetFileNameWithoutExtension(name);
        int score = 0;

        if (foldedTerms.Length > 0)
        {
            if (nameNoExt.Length == fullFolded.Length && TextFold.StartsWith(nameNoExt, fullFolded))
            {
                score += 1000;
            }
            else if (TextFold.StartsWith(name, fullFolded))
            {
                score += 600;
            }
            else
            {
                foreach (string term in foldedTerms)
                {
                    if (nameNoExt.Length == term.Length && TextFold.StartsWith(nameNoExt, term))
                        score += 500;
                    else if (TextFold.StartsWith(name, term))
                        score += 350;
                    else if (TextFold.ContainsWordStart(name, term))
                        score += 250;
                    else if (TextFold.Contains(name, term))
                        score += 150;
                }
            }

            if (score == 0)
            {
                bool anyPathMatch = false;
                foreach (string term in foldedTerms)
                {
                    if (TextFold.Contains(item.FullPath, term))
                    {
                        score += 80;
                        anyPathMatch = true;
                    }
                }

                if (!anyPathMatch && S.EnableFuzzySearch && foldedTerms.Length == 1)
                {
                    int fuzzy = TextFold.FuzzyScore(name, foldedTerms[0]);
                    if (fuzzy > 0)
                        score += 40 + Math.Min(fuzzy, 60);
                }
            }
        }

        string ext = Path.GetExtension(item.FileName).ToLowerInvariant();
        score += ext switch
        {
            ".lnk" => 220,
            ".exe" => 200,
            ".appref-ms" => 180,
            ".bat" or ".cmd" or ".ps1" => 60,
            _ => 0
        };

        if (item.IsFolder) score += 40;

        string dir = Path.GetDirectoryName(item.FullPath) ?? string.Empty;
        if (dir.Contains(@"\Start Menu\", StringComparison.OrdinalIgnoreCase)) score += 250;
        if (dir.Contains(@"\Desktop", StringComparison.OrdinalIgnoreCase)) score += 120;
        if (dir.Contains(@"\Downloads", StringComparison.OrdinalIgnoreCase)) score += 60;

        if (dir.Contains(@"\Windows\WinSxS", StringComparison.OrdinalIgnoreCase) ||
            dir.Contains(@"\Windows\servicing", StringComparison.OrdinalIgnoreCase) ||
            dir.Contains(@"\AppData\Local\Temp", StringComparison.OrdinalIgnoreCase) ||
            dir.Contains(@"\$Recycle.Bin", StringComparison.OrdinalIgnoreCase) ||
            dir.Contains(@"\node_modules", StringComparison.OrdinalIgnoreCase) ||
            dir.Contains(@"\.git\", StringComparison.OrdinalIgnoreCase))
            score -= 400;

        // Yol ne kadar derinse o kadar geri.
        score -= dir.Count(c => c == '\\') * 4;

        return score;
    }
}
