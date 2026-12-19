using System.Windows;

namespace Spotlight.Services;

public enum AppLanguage
{
    Tr,
    En
}

/// <summary>
/// Uygulama dili kaynak sozluklerini (Strings.tr.xaml / Strings.en.xaml)
/// calisma aninda guvenli sekilde degistirir ve metin anahtarlarini cozer.
/// </summary>
public static class LocalizationManager
{
    private const string DictionaryMarker = "Strings.";

    public static AppLanguage CurrentLanguage { get; private set; } = AppLanguage.Tr;

    public static event EventHandler<AppLanguage>? LanguageChanged;

    /// <summary>
    /// Secilen dile ait ResourceDictionary'yi Application.Current.Resources.MergedDictionaries
    /// icinde guvenli bicimde uygular.
    /// </summary>
    public static void Apply(AppLanguage lang)
    {
        CurrentLanguage = lang;

        Application? app = Application.Current;
        if (app is null)
            return;

        string fileName = lang switch
        {
            AppLanguage.En => "Strings.en.xaml",
            _ => "Strings.tr.xaml"
        };

        try
        {
            var uri = new Uri($"pack://application:,,,/Spotlight;component/Resources/{fileName}", UriKind.Absolute);
            var nextDictionary = new ResourceDictionary { Source = uri };

            var merged = app.Resources.MergedDictionaries;
            for (int i = merged.Count - 1; i >= 0; i--)
            {
                string? source = merged[i].Source?.OriginalString;
                if (source is not null && source.Contains(DictionaryMarker, StringComparison.OrdinalIgnoreCase))
                    merged.RemoveAt(i);
            }

            merged.Add(nextDictionary);
            LanguageChanged?.Invoke(null, lang);
        }
        catch
        {
            // Tasarim zamani veya baslatma oncesi ortamlarda kaynak yuklemesi basarisiz olursa sessizce gec.
        }
    }

    /// <summary>
    /// Verilen anahtar icin aktif dil metnini dondurur; bulunamazsa fallback degerini verir.
    /// </summary>
    public static string Get(string key, string fallback)
    {
        if (string.IsNullOrEmpty(key))
            return fallback;

        return Application.Current?.TryFindResource(key) as string ?? fallback;
    }
}
