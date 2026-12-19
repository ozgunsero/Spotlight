using System.IO;
using System.Windows.Media;

namespace Spotlight.Models;

/// <summary>Listede gosterilen tek bir arama sonucu (dosya, klasor veya uygulama).</summary>
public sealed class SearchResultItem
{
    public required string FullPath { get; init; }
    public required string FileName { get; init; }
    public bool IsFolder { get; init; }
    public long Size { get; init; }
    public DateTime? Modified { get; init; }

    /// <summary>
    /// Uygulama sonucu ise kabuk ayristirma adi; degilse null.
    /// Ornek: "shell:AppsFolder\Microsoft.WindowsNotepad_8wekyb3d8bbwe!App"
    /// </summary>
    public string? AppParsingName { get; init; }

    /// <summary>Sonuc bir uygulama mi (dosya/klasor degil)?</summary>
    public bool IsApp => AppParsingName is not null;

    /// <summary>
    /// Hesap makinesi sonucu ise panoya kopyalanacak metin (binlik ayirici olmadan);
    /// degilse null.
    /// </summary>
    public string? CalculationCopyText { get; init; }

    /// <summary>Sonuc bir hesaplama mi?</summary>
    public bool IsCalculation => CalculationCopyText is not null;

    /// <summary>Hesaplama satirinda alt satirda gosterilen ifade.</summary>
    public string? CalculationExpression { get; init; }

    /// <summary>Web eylemi ise acilacak URL; degilse null.</summary>
    public string? WebUrl { get; init; }

    /// <summary>Sonuc bir web eylemi mi?</summary>
    public bool IsWebAction => WebUrl is not null;

    /// <summary>Sistem komutu ise komut kimligi; degilse null.</summary>
    public string? SystemCommandId { get; init; }

    /// <summary>Sonuc bir sistem komutu mu?</summary>
    public bool IsSystemCommand => SystemCommandId is not null;

    /// <summary>Ozel Segoe MDL2 / Fluent ikon karakteri; degilse null.</summary>
    public string? ActionGlyph { get; init; }

    /// <summary>Satirda ozel eylem veya hesap makinesi glifi gosterilsin mi?</summary>
    public bool HasActionGlyph => !HasColorPreview && (ActionGlyph is not null || IsCalculation || IsWindow || IsClipboardItem || IsSnippet || IsSettingsItem);

    /// <summary>Gosterilecek glif karakteri (varsayilan hesap makinesi glifi).</summary>
    public string DisplayGlyph => ActionGlyph ?? "\uE8EF";

    /// <summary>Renk onizleme kutucugu icin hex renk kodu (ornegin "#FF5500"); degilse null.</summary>
    public string? PreviewColorHex { get; init; }

    /// <summary>Satirda renk onizlemesi gosterilsin mi?</summary>
    public bool HasColorPreview => PreviewColorHex is not null;

    /// <summary>Oge kullanici tarafindan sabitlenmis mi?</summary>
    public bool IsPinned { get; init; }

    /// <summary>Ozel alt baslik metni; verilmisse Directory yerine gosterilir.</summary>
    public string? CustomSubtitle { get; init; }

    /// <summary>Ozel sag meta metni; verilmisse Meta yerine gosterilir.</summary>
    public string? CustomMeta { get; init; }

    /// <summary>Sonucun ait oldugu kategori basligi (ornegin "Uygulamalar", "Dosyalar").</summary>
    public string? Category { get; set; }

    /// <summary>Bu ogeden once kategori basligi gosterilsin mi?</summary>
    public bool ShowCategoryHeader { get; set; }

    /// <summary>Acik pencere sonucu ise pencere tutamaci (HWND); degilse 0.</summary>
    public nint WindowHandle { get; init; }

    /// <summary>Sonuc acik bir pencere mi?</summary>
    public bool IsWindow => WindowHandle != 0;

    /// <summary>Pano gecmisi sonucu ise panoya kopyalanacak tam metin; degilse null.</summary>
    public string? ClipboardText { get; init; }

    /// <summary>Sonuc bir pano gecmisi ogesi mi?</summary>
    public bool IsClipboardItem => ClipboardText is not null;

    /// <summary>Metin parcacigi (snippet) sonucu ise genisletilmis metin; degilse null.</summary>
    public string? SnippetText { get; init; }

    /// <summary>Sonuc bir metin parcacigi (snippet) mi?</summary>
    public bool IsSnippet => SnippetText is not null;

    /// <summary>Windows Ayarlari sonucu ise ms-settings URI'si; degilse null.</summary>
    public string? SettingsUri { get; init; }

    /// <summary>Sonuc bir Windows Ayarlari ogesi mi?</summary>
    public bool IsSettingsItem => SettingsUri is not null;

    /// <summary>Ic siralama puani (buyuk = ustte).</summary>
    public int Rank { get; set; }

    /// <summary>Kabuk (shell) ikonu; arka planda yuklenip Freeze() edilir.</summary>
    public ImageSource? Icon { get; set; }

    /// <summary>Alt satirda gosterilen aciklama.</summary>
    public string Directory => CustomSubtitle
        ?? (IsCalculation
            ? $"{CalculationExpression}   ·   Enter: panoya kopyala"
            : IsApp
                ? AppSubtitle
                : Path.GetDirectoryName(FullPath) ?? FullPath);

    private string AppSubtitle
    {
        get
        {
            // Gercek dosya yolu olan kisayollarda klasoru goster, Store
            // uygulamalarinda sade bir etiket yeterli.
            string? directory = FullPath.Length > 2 && FullPath[1] == ':'
                ? Path.GetDirectoryName(FullPath)
                : null;

            return string.IsNullOrEmpty(directory) ? "Uygulama" : "Uygulama  ·  " + directory;
        }
    }

    public string Meta => CustomMeta
        ?? (IsCalculation
            ? "Hesap"
            : IsApp
                ? "Uygulama"
                : IsFolder
                    ? "Klasör"
                    : $"{FormatSize(Size)}{(Modified is { } m ? "  ·  " + m.ToString("dd.MM.yyyy HH:mm") : "")}");

    private static string FormatSize(long bytes)
    {
        if (bytes < 0) return "";
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double v = bytes;
        int i = 0;
        while (v >= 1024 && i < units.Length - 1) { v /= 1024; i++; }
        return i == 0 ? $"{bytes} B" : $"{v:0.#} {units[i]}";
    }
}
