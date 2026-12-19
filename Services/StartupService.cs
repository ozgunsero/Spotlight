using System.Diagnostics;
using System.Globalization;
using System.Text;
using Microsoft.Win32;

namespace Spotlight.Services;

/// <summary>
/// "Windows ile birlikte baslat" ayari.
///
/// Uygulama yonetici hakkiyla calistigi icin klasik HKCU\...\Run kaydi ISE YARAMAZ:
/// oturum acilisinda UAC istemi gosterilemedigi icin yukseltilmis uygulama sessizce
/// baslamaz. Bunun yerine Gorev Zamanlayici'da "en yuksek ayricaliklarla calistir"
/// isaretli bir oturum acilisi gorevi olusturulur — UAC istemi cikmadan yonetici
/// olarak baslar.
///
/// Gorev olusturmak/silmek yonetici hakki gerektirir.
/// </summary>
public static class StartupService
{
    private const string TaskName = "SpotlightLauncherOtomatikBaslat";
    private const string LegacyRunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string LegacyRunValueName = "Spotlight";

    public static Task<bool> IsEnabledAsync() => Task.Run(IsEnabled);

    public static bool IsEnabled()
    {
        try
        {
            (int exitCode, string output) = RunSchtasks($"/query /tn \"{TaskName}\" /xml");
            if (exitCode != 0)
                return false;

            string? exe = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exe))
                return output.Contains(exe, StringComparison.OrdinalIgnoreCase);

            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Ayari uygular; basarisiz olursa neden ile birlikte false doner.</summary>
    public static bool Set(bool enabled, out string message)
    {
        RemoveLegacyRunKey();

        if (!ElevationService.IsElevated)
        {
            message = "Bu ayar için yönetici hakkı gerekir.";
            return false;
        }

        string? exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe))
        {
            message = "Uygulama yolu belirlenemedi.";
            return false;
        }

        try
        {
            if (enabled)
            {
                // /rl highest  -> en yuksek ayricaliklarla (UAC istemi cikmaz)
                // /sc onlogon  -> oturum acilisinda
                // /f           -> varsa uzerine yaz
                (int code, string output) = RunSchtasks(
                    $"/create /tn \"{TaskName}\" /tr \"\\\"{exe}\\\"\" /sc onlogon /rl highest /f");

                if (code != 0)
                {
                    message = "Görev oluşturulamadı: " + Summarize(output);
                    return false;
                }

                message = "Açık — oturum açıldığında yönetici olarak sessizce başlar.";
                return true;
            }

            (int deleteCode, string deleteOutput) = RunSchtasks($"/delete /tn \"{TaskName}\" /f");

            // Gorev zaten yoksa da basarili sayilir.
            if (deleteCode != 0 && IsEnabled())
            {
                message = "Görev silinemedi: " + Summarize(deleteOutput);
                return false;
            }

            message = "Kapalı — Spotlight'ı elle başlatmanız gerekir.";
            return true;
        }
        catch (Exception ex)
        {
            message = "Görev Zamanlayıcı çağrılamadı: " + ex.Message;
            return false;
        }
    }

    /// <summary>Eski surumlerin biraktigi Run kaydini temizler (artik kullanilmiyor).</summary>
    private static void RemoveLegacyRunKey()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(LegacyRunKeyPath, writable: true);
            key?.DeleteValue(LegacyRunValueName, throwOnMissingValue: false);
        }
        catch
        {
            // Onemsiz.
        }
    }

    private static (int ExitCode, string Output) RunSchtasks(string arguments)
    {
        Encoding consoleEncoding = TryGetConsoleEncoding();
        var info = new ProcessStartInfo("schtasks.exe", arguments)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = consoleEncoding,
            StandardErrorEncoding = consoleEncoding
        };

        using Process? process = Process.Start(info);
        if (process is null) return (-1, "schtasks başlatılamadı.");

        Task<string> stderrTask = process.StandardError.ReadToEndAsync();
        string stdout = process.StandardOutput.ReadToEnd();
        process.WaitForExit(10_000);
        string stderr = stderrTask.Wait(2_000) && stderrTask.IsCompletedSuccessfully
            ? stderrTask.Result
            : string.Empty;

        return (process.HasExited ? process.ExitCode : -1, stdout + stderr);
    }

    private static Encoding TryGetConsoleEncoding()
    {
        try
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            return Encoding.GetEncoding(CultureInfo.CurrentCulture.TextInfo.OEMCodePage);
        }
        catch
        {
            return Encoding.UTF8;
        }
    }

    private static string Summarize(string output)
    {
        string[] lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        string last = lines.LastOrDefault()?.Trim() ?? "bilinmeyen hata";
        return last.Length > 160 ? last[..160] : last;
    }
}
