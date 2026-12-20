using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Spotlight.Services.Indexing;

/// <summary>
/// NTFS birimlerini ham okumak icin gereken Win32 cagrilari.
///
/// Yontem: birimi \\.\C: seklinde acip MFT (Master File Table) kayitlarini
/// FSCTL_ENUM_USN_DATA ile bastan sona okumak. Bu, klasor klasor dolasmaya gore
/// yuzlerce kat hizlidir cunku dosya sistemi meta verisi tek blok halinde okunur.
///
/// DIKKAT: Ham birim tanitici acmak YONETICI hakki gerektirir.
/// </summary>
internal static class NtfsInterop
{
    // ---- Dosya / birim acma ----
    internal const uint GENERIC_READ = 0x80000000;
    internal const uint FILE_SHARE_READ = 0x00000001;
    internal const uint FILE_SHARE_WRITE = 0x00000002;
    internal const uint OPEN_EXISTING = 3;
    internal const uint FILE_FLAG_BACKUP_SEMANTICS = 0x02000000;

    // ---- FSCTL kodlari ----
    internal const uint FSCTL_ENUM_USN_DATA = 0x000900B3;
    internal const uint FSCTL_READ_USN_JOURNAL = 0x000900BB;
    internal const uint FSCTL_QUERY_USN_JOURNAL = 0x000900F4;
    internal const uint FSCTL_CREATE_USN_JOURNAL = 0x000900E7;

    // ---- Hata kodlari ----
    internal const int ERROR_INVALID_FUNCTION = 1;
    internal const int ERROR_FILE_NOT_FOUND = 2;
    internal const int ERROR_PATH_NOT_FOUND = 3;
    internal const int ERROR_ACCESS_DENIED = 5;
    internal const int ERROR_NOT_READY = 21;
    internal const int ERROR_HANDLE_EOF = 38;
    internal const int ERROR_DEV_NOT_EXIST = 55;
    internal const int ERROR_INVALID_PARAMETER = 87;
    internal const int ERROR_JOURNAL_DELETE_IN_PROGRESS = 1178;
    internal const int ERROR_JOURNAL_NOT_ACTIVE = 1179;
    internal const int ERROR_JOURNAL_ENTRY_DELETED = 1181;

    // ---- Dosya oznitelikleri ----
    internal const uint FILE_ATTRIBUTE_DIRECTORY = 0x00000010;

    // ---- USN degisiklik nedenleri (journal) ----
    internal const uint USN_REASON_FILE_CREATE = 0x00000100;
    internal const uint USN_REASON_FILE_DELETE = 0x00000200;
    internal const uint USN_REASON_RENAME_OLD_NAME = 0x00001000;
    internal const uint USN_REASON_RENAME_NEW_NAME = 0x00002000;
    internal const uint USN_REASON_CLOSE = 0x80000000;

    [StructLayout(LayoutKind.Sequential)]
    internal struct MFT_ENUM_DATA_V0
    {
        public ulong StartFileReferenceNumber;
        public long LowUsn;
        public long HighUsn;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct READ_USN_JOURNAL_DATA_V0
    {
        public long StartUsn;
        public uint ReasonMask;
        public uint ReturnOnlyOnClose;
        public ulong Timeout;
        public ulong BytesToWaitFor;
        public ulong UsnJournalID;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct USN_JOURNAL_DATA_V0
    {
        public ulong UsnJournalID;
        public long FirstUsn;
        public long NextUsn;
        public long LowestValidUsn;
        public long MaxUsn;
        public ulong MaximumSize;
        public ulong AllocationDelta;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct CREATE_USN_JOURNAL_DATA
    {
        public ulong MaximumSize;
        public ulong AllocationDelta;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct BY_HANDLE_FILE_INFORMATION
    {
        // FILETIME iki adet 32 bitlik alandir (4 bayt hizali). long kullanmak
        // 8 bayt hizalama ekleyip sonraki tum alanlari kaydirir (kok FRN yanlis okunur).
        public uint FileAttributes;
        public uint CreationTimeLow, CreationTimeHigh;
        public uint LastAccessTimeLow, LastAccessTimeHigh;
        public uint LastWriteTimeLow, LastWriteTimeHigh;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    internal static extern SafeFileHandle CreateFile(
        string lpFileName, uint dwDesiredAccess, uint dwShareMode, IntPtr lpSecurityAttributes,
        uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool DeviceIoControl(
        SafeFileHandle hDevice, uint dwIoControlCode,
        IntPtr lpInBuffer, int nInBufferSize,
        IntPtr lpOutBuffer, int nOutBufferSize,
        out int lpBytesReturned, IntPtr lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GetFileInformationByHandle(
        SafeFileHandle hFile, out BY_HANDLE_FILE_INFORMATION lpFileInformation);

    /// <summary>Ham birim tanitici acar (\\.\C:). Yonetici hakki gerekir.</summary>
    internal static SafeFileHandle OpenVolume(char driveLetter)
    {
        return CreateFile(
            $@"\\.\{driveLetter}:",
            GENERIC_READ,
            FILE_SHARE_READ | FILE_SHARE_WRITE,
            IntPtr.Zero,
            OPEN_EXISTING,
            0,
            IntPtr.Zero);
    }

    /// <summary>Kok klasorun dosya basvuru numarasini (FRN) verir.</summary>
    internal static ulong GetRootFileReferenceNumber(char driveLetter)
    {
        using SafeFileHandle handle = CreateFile(
            $@"{driveLetter}:\",
            GENERIC_READ,
            FILE_SHARE_READ | FILE_SHARE_WRITE,
            IntPtr.Zero,
            OPEN_EXISTING,
            FILE_FLAG_BACKUP_SEMANTICS,
            IntPtr.Zero);

        if (handle.IsInvalid) return 0;

        return GetFileInformationByHandle(handle, out BY_HANDLE_FILE_INFORMATION info)
            ? ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow
            : 0;
    }
}

/// <summary>USN_RECORD_V2 icindeki alan konumlari (bayt cinsinden).</summary>
internal static class UsnRecordLayout
{
    internal const int RecordLength = 0;
    internal const int MajorVersion = 4;
    internal const int FileReferenceNumber = 8;
    internal const int ParentFileReferenceNumber = 16;
    internal const int Usn = 24;
    internal const int Reason = 40;
    internal const int FileAttributes = 52;
    internal const int FileNameLength = 56;
    internal const int FileNameOffset = 58;

    /// <summary>V2 kaydinin sabit basligi; isim bu ofsetten sonra gelir.</summary>
    internal const int HeaderSize = 60;
}
