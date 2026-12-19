using System.IO;

namespace Spotlight.Services;

/// <summary>
/// Uygulamanin yazdigi dosyalarin konumu. Klasorler ilk calistirmada olusturulur.
///
///   Ayarlar : %APPDATA%\Spotlight\settings.json     (kullaniciya ozel, kucuk, yedeklenebilir)
///   Onbellek: %LOCALAPPDATA%\Spotlight\cache\       (yeniden uretilebilir, buyuk)
///
/// Neden uygulama klasoru DEGIL:
///   - Uygulama yonetici olarak calisir ve installer ile Program Files'a kurulur;
///     oraya kullanici verisi yazmak engellenir veya UAC sanallastirmasina takilir.
///   - Ayarlar kullaniciya ozeldir; makineyi paylasan iki kullanici ayni dosyayi
///     ezerdi. Her kullanici kendi %APPDATA% kopyasini alir.
///   - Onbellek yedeklenmemeli / dolasima (roaming) girmemelidir; LocalAppData
///     tam olarak bunun icindir.
///
/// Installer bu klasorleri olusturmak zorunda degildir; uygulama ilk acilista
/// kendisi olusturur. Kaldirma sirasinda temizlemek isterseniz iki klasor de
/// silinebilir (ayarlar kaybolur, onbellek yeniden uretilir).
/// </summary>
public static class AppPaths
{
    private const string FolderName = "Spotlight";

    /// <summary>Ayarlarin (settings.json) tutuldugu klasor.</summary>
    public static string SettingsDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), FolderName);

    /// <summary>Yeniden uretilebilir onbellek dosyalarinin klasoru.</summary>
    public static string CacheDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), FolderName, "cache");

    public static string SettingsFile => Path.Combine(SettingsDirectory, "settings.json");

    /// <summary>Uygulama katalogu onbellegi (AppsFolder enumerasyonu pahalidir).</summary>
    public static string AppCatalogCacheFile => Path.Combine(CacheDirectory, "apps.json");

    public static string IndexCacheFile => Path.Combine(CacheDirectory, "index.bin");
    public static string UsageFile => Path.Combine(CacheDirectory, "usage.json");

    /// <summary>Klasorleri olusturur; basarisiz olursa uygulama yine calisir.</summary>
    public static void EnsureCreated()
    {
        TryCreate(SettingsDirectory);
        TryCreate(CacheDirectory);
    }

    private static void TryCreate(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
        }
        catch
        {
            // Yazilamayan konum: ayarlar oturum icinde gecerli kalir, diske yazilmaz.
        }
    }
}
