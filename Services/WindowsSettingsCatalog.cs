using Spotlight.Models;

namespace Spotlight.Services;

/// <summary>
/// Windows Ayarları (ms-settings:) ve Denetim Masası / yönetim araçları için
/// çift dilli (Türkçe + İngilizce) statik katalog.
/// </summary>
public static class WindowsSettingsCatalog
{
    private sealed record SettingsEntry(
        string Uri,
        string Title,
        string Subtitle,
        string Keywords);

    private static readonly SettingsEntry[] Entries =
    [
        // Windows Ayarları (ms-settings:)
        new("ms-settings:network-wifi", "Wi-Fi Ayarları",
            "Kablosuz ağ bağlantıları ve Wi-Fi ayarları",
            "wifi wi-fi wireless network internet kablosuz ag baglanti"),
        new("ms-settings:bluetooth", "Bluetooth ve Cihazlar",
            "Bluetooth eşleştirme ve bağlı cihazlar",
            "bluetooth devices pairing cihazlar kulaklik fare"),
        new("ms-settings:display", "Ekran Ayarları",
            "Çözünürlük, ölçeklendirme, parlaklık ve çoklu ekran",
            "display screen resolution brightness monitor ekran cozunurluk parlaklik olcek"),
        new("ms-settings:sound", "Ses Ayarları",
            "Ses düzeyi, çıkış/giriş cihazları ve mikrofon",
            "sound audio volume speaker microphone ses hoparlor mikrofon"),
        new("ms-settings:powersleep", "Güç ve Uyku",
            "Ekran kapanma süresi, uyku modu ve güç planı",
            "power sleep battery guc uyku pil enerji"),
        new("ms-settings:appsfeatures", "Uygulamalar ve Özellikler",
            "Yüklü uygulamaları görüntüle, değiştir veya kaldır",
            "apps features installed programs uninstall uygulamalar program ekle kaldir"),
        new("ms-settings:windowsupdate", "Windows Update",
            "Sistem güncellemelerini denetle ve yükle",
            "windows update guncelleme guncellestirme yama"),
        new("ms-settings:privacy", "Gizlilik ve Güvenlik",
            "Konum, kamera, mikrofon ve uygulama izinleri",
            "privacy security permissions gizlilik guvenlik izinler kamera konum"),
        new("ms-settings:dateandtime", "Tarih ve Saat",
            "Saat dilimi, otomatik saat eşitleme ve tarih biçimi",
            "date time timezone clock tarih saat dilim"),
        new("ms-settings:regionlanguage", "Bölge ve Dil",
            "Görüntüleme dili, klavye düzeni ve bölgesel biçim",
            "region language keyboard locale bolge dil klavye"),
        new("ms-settings:storagesense", "Depolama",
            "Disk alanı kullanımı ve Akıllı Depolama temizliği",
            "storage disk space cleanup depolama alan temizlik"),
        new("ms-settings:personalization", "Kişiselleştirme",
            "Arka plan, tema, renkler ve kilit ekranı",
            "personalization theme wallpaper background colors kisisellestirme tema arka plan duvar kagidi"),
        new("ms-settings:accounts", "Hesaplar",
            "Kullanıcı hesabı, oturum açma seçenekleri ve e-posta",
            "accounts user profile sign-in password pin hesaplar kullanici sifre"),
        new("ms-settings:notifications", "Bildirimler ve Eylemler",
            "Uygulama bildirimleri ve odak yardımı ayarları",
            "notifications alerts focus bildirimler uyarilar"),
        new("ms-settings:easeofaccess-display", "Erişilebilirlik — Ekran",
            "Metin boyutu, yüksek karşıtlık ve görsel erişilebilirlik",
            "ease of access accessibility text size contrast erisilebilirlik metin boyutu karsitlik"),
        new("ms-settings:defaultapps", "Varsayılan Uygulamalar",
            "Tarayıcı, e-posta ve dosya türü varsayılanları",
            "default apps browser file association varsayilan uygulamalar tarayici"),
        new("ms-settings:startupapps", "Başlangıç Uygulamaları",
            "Windows açılışında otomatik başlayan uygulamalar",
            "startup apps boot autostart baslangic uygulamalari acilis"),
        new("ms-settings:about", "Sistem Hakkında",
            "Cihaz özellikleri, Windows sürümü ve bilgisayar adı",
            "about system specs version device name hakkinda sistem ozellikler surum"),
        new("ms-settings:printers", "Yazıcılar ve Tarayıcılar",
            "Yazıcı ekle, varsayılan yazıcı ve tarayıcı ayarları",
            "printers scanners print yazicilar tarayicilar"),
        new("ms-settings:mousetouchpad", "Fare ve Dokunmatik Yüzey",
            "İmleç hızı, kaydırma yönü ve touchpad hareketleri",
            "mouse touchpad cursor pointer fare imlec dokunmatik yuzey"),
        new("ms-settings:keyboard", "Klavye Ayarları",
            "Yazma, tekrar hızı ve klavye kısayolları",
            "keyboard typing layout klavye yazma duzen"),
        new("ms-settings:gaming-gamemode", "Oyun Modu",
            "Oyun performansı optimizasyonu ve Oyun Modu",
            "gaming game mode fps oyun modu performans"),
        new("ms-settings:windowsdefender", "Windows Güvenliği",
            "Virüs ve tehdit koruması, güvenlik duvarı",
            "windows defender security antivirus firewall guvenlik antivirus duvar"),
        new("ms-settings:recovery", "Kurtarma",
            "Bilgisayarı sıfırlama, gelişmiş başlangıç ve kurtarma",
            "recovery reset troubleshoot kurtarma sifirla"),
        new("ms-settings:network-ethernet", "Ethernet Ayarları",
            "Kablolu ağ bağlantısı, IP ve DNS ayarları",
            "ethernet wired network ip dns lan kablolu ag"),
        new("ms-settings:network-vpn", "VPN Ayarları",
            "VPN bağlantısı ekle ve yönet",
            "vpn virtual private network sanal ozel ag"),

        // Denetim Masası ve Yönetim Araçları
        new("control", "Denetim Masası",
            "Klasik Windows Denetim Masası (control)",
            "control panel denetim masasi"),
        new("appwiz.cpl", "Programlar ve Özellikler",
            "Klasik program ekle veya kaldır penceresi (appwiz.cpl)",
            "appwiz.cpl programs features uninstall program ekle kaldir"),
        new("ncpa.cpl", "Ağ Bağlantıları",
            "Ağ bağdaştırıcıları ve IP ayarları (ncpa.cpl)",
            "ncpa.cpl network adapters connections ag baglantilari bagdastirici"),
        new("taskmgr", "Görev Yöneticisi",
            "Çalışan işlemler, performans ve başlangıç (taskmgr)",
            "taskmgr task manager processes performance gorev yoneticisi islemler"),
        new("devmgmt.msc", "Aygıt Yöneticisi",
            "Donanım aygıtları ve sürücü yönetimi (devmgmt.msc)",
            "devmgmt.msc device manager drivers hardware aygit yoneticisi surucu donanim"),
        new("services.msc", "Hizmetler",
            "Windows arka plan hizmetlerini yönet (services.msc)",
            "services.msc windows services hizmetler servisler"),
        new("diskmgmt.msc", "Disk Yönetimi",
            "Disk bölümleri, sürücü harfleri ve birimler (diskmgmt.msc)",
            "diskmgmt.msc disk management partitions volumes disk yonetimi bolum"),
        new("regedit", "Kayıt Defteri Düzenleyicisi",
            "Windows Registry düzenleyicisi (regedit)",
            "regedit registry editor kayit defteri"),
        new("msinfo32", "Sistem Bilgisi",
            "Ayrıntılı donanım ve yazılım sistem özeti (msinfo32)",
            "msinfo32 system information hardware summary sistem bilgisi"),
        new("cleanmgr", "Disk Temizleme",
            "Geçici dosyaları ve sistem önbelleğini temizle (cleanmgr)",
            "cleanmgr disk cleanup temp files disk temizleme gecici dosyalar")
    ];

    public static List<SearchResultItem> Search(string query, int limit = 6)
    {
        if (string.IsNullOrWhiteSpace(query) || limit <= 0)
            return [];

        string folded = TextFold.Fold(query.Trim());
        if (folded.Length < 2)
            return [];

        string[] terms = folded.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (terms.Length == 0)
            return [];

        var matches = new List<(int Score, SettingsEntry Entry)>();

        foreach (SettingsEntry entry in Entries)
        {
            int score = ScoreEntry(entry, folded, terms);
            if (score <= 0)
                continue;

            matches.Add((score, entry));
        }

        if (matches.Count == 0)
            return [];

        matches.Sort(static (a, b) =>
        {
            int cmp = b.Score.CompareTo(a.Score);
            if (cmp != 0) return cmp;
            cmp = a.Entry.Title.Length.CompareTo(b.Entry.Title.Length);
            if (cmp != 0) return cmp;
            return string.Compare(a.Entry.Title, b.Entry.Title, StringComparison.OrdinalIgnoreCase);
        });

        int count = Math.Min(limit, matches.Count);
        var results = new List<SearchResultItem>(count);
        for (int i = 0; i < count; i++)
        {
            (int score, SettingsEntry entry) = matches[i];
            results.Add(new SearchResultItem
            {
                FullPath = entry.Uri,
                FileName = entry.Title,
                Size = -1,
                SettingsUri = entry.Uri,
                ActionGlyph = "\uE713",
                Category = "Windows Ayarları",
                CustomSubtitle = entry.Subtitle,
                CustomMeta = "Ayar",
                Rank = 4_500_000 + score
            });
        }

        return results;
    }

    private static int ScoreEntry(SettingsEntry entry, string foldedQuery, string[] terms)
    {
        int totalScore = 0;

        // Tüm arama terimleri başlık, anahtar kelimeler veya URI/komut içinde geçmeli.
        foreach (string term in terms)
        {
            int termScore = 0;

            if (TextFold.StartsWith(entry.Title, term))
                termScore = Math.Max(termScore, 100);
            else if (TextFold.ContainsWordStart(entry.Title, term))
                termScore = Math.Max(termScore, 80);
            else if (TextFold.Contains(entry.Title, term))
                termScore = Math.Max(termScore, 55);

            if (TextFold.StartsWith(entry.Uri, term))
                termScore = Math.Max(termScore, 95);
            else if (TextFold.Contains(entry.Uri, term))
                termScore = Math.Max(termScore, 60);

            if (TextFold.ContainsWordStart(entry.Keywords, term))
                termScore = Math.Max(termScore, 75);
            else if (TextFold.Contains(entry.Keywords, term))
                termScore = Math.Max(termScore, 45);

            if (termScore == 0)
                return 0;

            totalScore += termScore;
        }

        // Tam sorgu eşleşmesi veya başlık öneki bonusu
        if (TextFold.StartsWith(entry.Title, foldedQuery))
            totalScore += 60;
        else if (TextFold.StartsWith(entry.Uri, foldedQuery))
            totalScore += 50;

        return totalScore;
    }
}
