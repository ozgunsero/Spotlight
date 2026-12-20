# Spotlight

![Version](https://img.shields.io/badge/version-v1.2.1-0A84FF)

Windows 10/11 (x64) için geliştirilmiş, WPF (.NET 10) tabanlı hızlı **dosya (NTFS, exFAT, FAT32...), uygulama ve hesap makinesi başlatıcısı** (`v1.2.1`).

---

## Ekran Görüntüleri

| Görünüm & Canlı Önizleme (Gece) | Görünüm & Canlı Önizleme (Aydınlık) |
| --- | --- |
| ![Görünüm Gece](docs/screenshots/settings-appearance-dark.png) | ![Görünüm Aydınlık](docs/screenshots/settings-appearance-light.png) |

| Arama & v1.1 Özellikleri | Yönetici & NTFS İndeks |
| --- | --- |
| ![Arama Ayarları](docs/screenshots/settings-search.png) | ![Yönetici ve İndeks](docs/screenshots/settings-index.png) |

### Hakkında, Güncellemeler & Lisans

![Hakkında ve Güncellemeler](docs/screenshots/settings-about.png)

---

## Özellikler

- **NTFS MFT + Canlı USN Journal İndeksleme**: Sabit NTFS birimlerinin Master File Table (MFT) kayıtlarını doğrudan belleğe alır (`struct-of-arrays` düzeni ile düşük bellek ve GC yükü). Arka planda 5 saniyede bir USN Journal değişikliklerini okuyarak indeksi güncel tutar.
- **exFAT, FAT32 ve Diğer Dosya Sistemleri (v1.2)**: NTFS dışındaki tüm sabit ve çıkarılabilir birimler (exFAT, FAT32, ReFS, UDF...) klasör taramasıyla tam indekslenir; değişiklikler `FileSystemWatcher` ile izlenip birim arka planda yeniden taranır. Yönetici yetkisi gerektirmez. Ayarlar'daki sürücü listesinde her sürücünün dosya sistemi gösterilir.
- **Yönetici Olmadan Yedek Mod (`FallbackFileIndex`)**: Ham NTFS disk okuması için gereken yönetici yetkisi yoksa otomatik olarak kullanıcı klasörlerini (en fazla 150.000 kayıt) tarayan salt-okunur yedek indekse geçer.
- **Yükseltilmemiş Başlatma (`UnelevatedLauncher`)**: Spotlight yönetici haklarıyla çalışsa bile başlatılan dosya, klasör ve uygulamaları Explorer masaüstü kabuğu (`IShellWindows` / `IShellDispatch2.ShellExecute`) üzerinden normal kullanıcı haklarına düşürerek açar.
- **Kurulu + Store/UWP Uygulama Arama (`AppCatalog`)**: Başlat menüsü kısayolları ile Microsoft Store / UWP uygulamalarını (`shell:AppsFolder\...`) dosya indeksinden bağımsız olarak önbellekten ve canlı katalogdan arar; indeks kurulurken bile uygulama sonuçları anında listelenir.
- **Windows Ayarları Kataloğu**: Windows Ayarları sayfalarını (`ms-settings:...`) doğrudan arama çubuğundan bularak tek tuşla açar.
- **Yerleşik Hesap Makinesi & Canlı Döviz/Kripto Çevirici**: Arama çubuğuna yazılan ifadeleri anında hesaplar (`Enter` ile panoya kopyalar) ve canlı döviz/kripto para birimlerini (ör. `100 usd to try`, `0.5 btc try`) güncel kurlarla çevirir.
  - Desteklenen işlemler ve fonksiyonlar: `+`, `-`, `*`, `/`, `^`, `mod`, bağlama duyarlı `%` (ör. `200 + 10%`), `sqrt`, `log2`, `log10`, `ln`, `log`, `pow`, `abs` ve trigonometrik fonksiyonlar.
  - Fonksiyon dışında `,` ve `.` ondalık ayırıcı olarak kabul edilir (ör. `1200*1,18`).
- **Hızlı Komut Ön Ekleri (`cb `, `w `, `sn `) ve Yol Tamamlama (`C:\` + `Tab`)**:
  - `cb ` ile pano geçmişini (clipboard history) arayıp yapıştırın.
  - `w ` ile açık pencereler arasında hızla geçiş yapın.
  - `sn ` ile kayıtlı metin parçacıklarını (snippets) arayıp kullanın.
  - `C:\` gibi bir dosya yolu yazıp `Tab` tuşuna basarak klasör yollarını otomatik tamamlayın.
- **Gelişmiş Arama Operatörleri**: `content:` ile dosya içi metin arama, `size:` ile boyut filtreleme, `dm:` ile değiştirme tarihi filtreleme ve `-term` ile istenmeyen terimleri sonuçlardan hariç tutma.
- **Kategori Gruplama ve Zengin Quick Look Önizleme**: Arama sonuçlarını kategorilere göre gruplar; Quick Look önizlemesinde `.zip` arşiv içeriği, `.pdf` belgeleri ve kod dosyaları için sözdizimi vurgulama (syntax highlighting) sunar.
- **5 WCAG Uyumlu Tema ve Arka Plan Efekti**: **Gece**, **Aydınlık**, **Orkide**, **Okyanus** ve **Kehribar** hazır temaları; ayarlanabilir saydamlık (%0–90) ile **Acrylic** (bulanık) veya **Düz** pencere görünümü.
- **TR/EN Dil Seçimi, Ayar Dışa/İçe Aktarma ve Otomatik Güncelleme**: Arayüz dilini Türkçe/İngilizce arasında değiştirme, ayarları JSON olarak dışa/içe aktarma ve GitHub Releases üzerinden otomatik güncelleme denetimi.
- **Çoklu Monitör ve Per-Monitor v2 DPI Uyumu**: `app.manifest` üzerinden `permonitorv2` DPI farkındalığı; arama penceresi etkin imleç/odak monitöründe doğru ölçek ve konumla açılır.
- **Sistem Tepsisi, Başlangıç Görevi ve İsteğe Bağlı Windows Hizmeti**: Tek örnek (single-instance) mimarisi ile arka planda sistem tepsisinde çalışır. Windows ile otomatik başlatma Görev Zamanlayıcı (`SpotlightLauncherOtomatikBaslat`) üzerinden yönetilir; ayrıca kurulum paketinde isteğe bağlı `Spotlight.IndexService` ve `service/` altındaki kurulum/kaldırma betikleri (`install-service.ps1`, `uninstall-service.ps1`) yer alır.

---

## Klavye Kısayolları

| Kısayol | İşlev |
| --- | --- |
| `Alt + Space` | Başlatıcı penceresini açar / gizler *(Ayarlar üzerinden değiştirilebilir)* |
| `Enter` | Seçili dosyayı/uygulamayı açar veya hesaplama/çeviri sonucunu panoya kopyalar |
| `Ctrl + Enter` / `Shift + Enter` | Seçili dosya veya klasörü Windows Explorer'da seçili olarak gösterir |
| `Tab` / `Shift + Tab` | Yol modunda (`C:\...`) klasör yolunu tamamlar; diğer durumlarda sonuç listesinde gezinir |
| `↑` / `↓` | Sonuç listesinde bir satır yukarı / aşağı hareket eder |
| `PageUp` / `PageDown` | Sonuç listesinde 8 satır yukarı / aşağı atlar |
| `Esc` | Arama penceresini gizler |

---

## Arama ve Filtre Örnekleri

| Sorgu Örneği | Açıklama |
| --- | --- |
| `ext:pdf` | Yalnızca `.pdf` uzantılı dosyaları listeler |
| `*.pdf` | `ext:pdf` ile aynı şekilde uzantıya göre filtreler |
| `rapor 2026 ext:docx` | Çoklu terim: adında hem `rapor` hem `2026` geçen `.docx` dosyalarını bulur |
| `rapor -taslak` | Negatif terim (`-term`): adında `rapor` geçen ancak `taslak` içermeyen sonuçları getirir |
| `content:fatura ext:txt` | Dosya içeriğinde `fatura` geçen `.txt` dosyalarını arar |
| `size:>10mb` | Boyutu 10 MB'tan büyük dosyaları filtreler |
| `dm:today` / `dm:>2026-01-01` | Değiştirme tarihine göre dosyaları filtreler |
| `cb parola` | Pano geçmişinde `parola` geçen öğeleri listeler |
| `w code` | Başlığında `code` geçen açık pencereleri listeler |
| `sn imza` | Kayıtlı snippet şablonları arasında `imza` arar |
| `C:\Users\` + `Tab` | Dosya yolunu otomatik tamamlayarak klasör içeriğinde gezinir |
| `100 usd to try` | Canlı döviz/kripto kuru ile birim dönüşümü yapar |
| `gunluk` | Türkçe karakter katlama (`TextFold`): `Günlük` gibi kayıtları Türkçe karakter yazmadan bulur |
| `yapiskan not` | Çoklu terim + katlama ile `Yapışkan Notlar` gibi uygulama ve dosyaları eşleştirir |
| `= 2024` | Başındaki `=` işaretiyle sorguyu zorunlu olarak hesap makinesi ifadesi olarak değerlendirir |
| `1200*1,18` | Virgüllü ondalık sayılarla hızlı hesaplama yapar |
| `sqrt(144) + log2(8) + log10(100)` | Matematiksel fonksiyonları birlikte hesaplar |
| `200 + 10%` | Yüzde hesabını bağlama göre uygular (`220`) |

---

## Derleme, Test ve Kurulum Paketi

### Gereksinimler

- Windows 10 / 11 (x64)
- .NET 10 SDK (`global.json` içinde `10.0.100` hedeflenmiştir)
- Kurulum paketi (`.exe`) üretmek için **SetupBuilder** (`SetupBuilder.Core` / `SetupBuilder.exe`)

### Derleme

```powershell
dotnet build Spotlight.sln -c Release
```

### Testleri Çalıştırma

```powershell
dotnet test Spotlight.sln -c Release
```

### Yayınlama (Publish)

```powershell
dotnet publish -p:PublishProfile=win-x64
```

### Kurulum Paketi Oluşturma

Komut satırı betiği ile (`Spotlight.exe` ve isteğe bağlı `service/` Windows Hizmeti dosyalarını paketler; çıktı `artifacts\Spotlight-Setup-1.2.1.exe` olur):

```powershell
.\installer\build-installer.ps1
```

İsteğe bağlı Authenticode imzalama (`signtool.exe`) için sertifika parmak izi ve zaman damgası sunucusu verilebilir:

```powershell
.\installer\build-installer.ps1 -CertThumbprint "<SHA1_THUMBPRINT>" -TimestampUrl "http://timestamp.digicert.com"
```

Veya grafik arayüz üzerinden `installer\Spotlight.sbproj` dosyasını doğrudan `SetupBuilder.exe` içinde açarak derleyebilirsiniz.

---

## Lisans

Bu proje [MIT Lisansı](LICENSE) altında lisanslanmıştır.
