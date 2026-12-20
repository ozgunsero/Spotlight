using System.IO;

namespace Spotlight.Services.Indexing;

/// <summary>
/// Indekslenebilecek birimleri bulur. Windows'un okuyabildigi her dosya sistemi
/// (NTFS, ReFS, exFAT, FAT32, FAT, UDF...) desteklenir: NTFS birimleri MFT/USN
/// ile, digerleri klasor taramasi ile indekslenir.
/// </summary>
public static class DriveDetection
{
    /// <summary>Hazir durumdaki sabit ve cikarilabilir birimlerin surucu harfleri.</summary>
    public static List<char> DetectIndexableDrives()
    {
        var drives = new List<char>();

        foreach (DriveInfo drive in DriveInfo.GetDrives())
        {
            try
            {
                if (drive.DriveType is not (DriveType.Fixed or DriveType.Removable) || !drive.IsReady) continue;
                if (string.IsNullOrEmpty(drive.DriveFormat)) continue;

                drives.Add(char.ToUpperInvariant(drive.Name[0]));
            }
            catch
            {
                // Hazir olmayan birim: atla.
            }
        }

        return drives;
    }

    /// <summary>Birimin dosya sistemi adi ("NTFS", "exFAT", "FAT32"...); okunamazsa null.</summary>
    public static string? GetFormat(char drive)
    {
        try
        {
            var info = new DriveInfo(char.ToUpperInvariant(drive) + ":\\");
            return info.IsReady ? info.DriveFormat : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Birim MFT/USN ile okunabilir mi (NTFS)?</summary>
    public static bool IsNtfs(char drive) =>
        string.Equals(GetFormat(drive), "NTFS", StringComparison.OrdinalIgnoreCase);
}
