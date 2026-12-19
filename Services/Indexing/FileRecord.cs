namespace Spotlight.Services.Indexing;

/// <summary>
/// Indeksten donen ham kayit: tam yol, dosya adi ve klasor bayragi.
/// Boyut/tarih gibi pahali alanlar yalnizca ekrana gelecek kayitlar icin
/// (bkz. SearchService.RankAndDescribe) diskten okunur.
/// </summary>
public readonly record struct FileRecord(string FullPath, string FileName, bool IsFolder);
