using System.Diagnostics;
using System.Security.Principal;

namespace Spotlight.Services;

/// <summary>
/// Yonetici hakki durumu ve yeniden baslatma.
///
/// Uygulama app.manifest icinde requireAdministrator ile isaretlidir; normal
/// kosullarda zaten yukseltilmis baslar. Bu sinif, yine de yukseltilmemis
/// calisan (ornegin hata ayiklayicidan baslatilan) durumlar icin guvenlik agidir.
/// </summary>
public static class ElevationService
{
    public static bool IsElevated
    {
        get
        {
            try
            {
                using WindowsIdentity identity = WindowsIdentity.GetCurrent();
                return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>
    /// Uygulamayi yonetici olarak yeniden baslatir (UAC onayi istenir).
    /// Kullanici onaylarsa true doner; cagiran taraf mevcut ornegi kapatmalidir.
    /// </summary>
    public static bool RestartElevated()
    {
        string? exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe)) return false;

        try
        {
            Process.Start(new ProcessStartInfo(exe)
            {
                UseShellExecute = true,
                Verb = "runas"
            });

            return true;
        }
        catch
        {
            // Kullanici UAC'yi reddetti veya baslatilamadi.
            return false;
        }
    }
}
