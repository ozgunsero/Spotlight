using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Spotlight.Services.Indexing;

/// <summary>Bir birimin indekslenmesi sirasinda olusan hata turu.</summary>
public enum IndexError
{
    None,
    AccessDenied,   // yonetici hakki yok
    NotNtfs,        // FSCTL desteklenmiyor
    Failed
}

public enum JournalSyncResult { Ok, JournalOutOfSync, VolumeUnavailable, Error }

public sealed record VolumeIndexResult(VolumeIndex? Index, long NextUsn, ulong JournalId, IndexError Error);

/// <summary>
/// Tek bir NTFS birimini MFT uzerinden indeksler ve USN journal ile guncel tutar.
///
/// Kurma: FSCTL_ENUM_USN_DATA ile MFT kayitlari bastan sona okunur. Her kayit
/// (dosya numarasi, ust klasor numarasi, ad, oznitelik) verir; tam yollar
/// saklanmaz, gerektiginde ust zinciri yurunerek uretilir.
///
/// Guncelleme: FSCTL_READ_USN_JOURNAL ile son okunan USN'den sonraki degisiklikler
/// alinir; olusturma/silme/ad degistirme kayitlari indekse islenir.
/// </summary>
public static class VolumeIndexer
{
    private const int EnumBufferSize = 1 << 20;   // 1 MB
    private const int JournalBufferSize = 1 << 18; // 256 KB

    /// <summary>Birimi bastan sona indeksler.</summary>
    public static VolumeIndexResult Build(char drive, CancellationToken ct, Action<int>? onProgress = null)
    {
        using SafeFileHandle volume = NtfsInterop.OpenVolume(drive);
        if (volume.IsInvalid)
        {
            int error = Marshal.GetLastWin32Error();
            return new VolumeIndexResult(null, 0, 0,
                error == NtfsInterop.ERROR_ACCESS_DENIED ? IndexError.AccessDenied : IndexError.Failed);
        }

        // Journal yoksa olustur; yoksa READ_USN_JOURNAL sonradan calismaz.
        EnsureJournal(volume);

        if (!QueryJournal(volume, out NtfsInterop.USN_JOURNAL_DATA_V0 journal))
            return new VolumeIndexResult(null, 0, 0, IndexError.NotNtfs);

        var index = new VolumeIndex(drive, capacity: 1 << 18)
        {
            RootFrn = NtfsInterop.GetRootFileReferenceNumber(drive)
        };

        var enumData = new NtfsInterop.MFT_ENUM_DATA_V0
        {
            StartFileReferenceNumber = 0,
            LowUsn = 0,
            HighUsn = journal.NextUsn
        };

        IntPtr input = Marshal.AllocHGlobal(Marshal.SizeOf<NtfsInterop.MFT_ENUM_DATA_V0>());
        IntPtr output = Marshal.AllocHGlobal(EnumBufferSize);

        try
        {
            var buffer = new byte[EnumBufferSize];

            while (true)
            {
                ct.ThrowIfCancellationRequested();

                Marshal.StructureToPtr(enumData, input, false);

                bool ok = NtfsInterop.DeviceIoControl(
                    volume, NtfsInterop.FSCTL_ENUM_USN_DATA,
                    input, Marshal.SizeOf<NtfsInterop.MFT_ENUM_DATA_V0>(),
                    output, EnumBufferSize,
                    out int returned, IntPtr.Zero);

                if (!ok)
                {
                    int error = Marshal.GetLastWin32Error();
                    if (error is NtfsInterop.ERROR_HANDLE_EOF) break;

                    return new VolumeIndexResult(null, 0, 0,
                        error == NtfsInterop.ERROR_ACCESS_DENIED ? IndexError.AccessDenied : IndexError.Failed);
                }

                if (returned <= sizeof(ulong)) break;

                Marshal.Copy(output, buffer, 0, returned);

                // Ilk 8 bayt: bir sonraki turun baslangic dosya numarasi.
                enumData.StartFileReferenceNumber = BitConverter.ToUInt64(buffer, 0);

                ReadRecords(buffer.AsSpan(sizeof(ulong), returned - sizeof(ulong)), index);
                onProgress?.Invoke(index.Count);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(input);
            Marshal.FreeHGlobal(output);
        }

        index.Compact();
        return new VolumeIndexResult(index, journal.NextUsn, journal.UsnJournalID, IndexError.None);
    }

    private static bool IsNtfsMetafile(ulong frn, ulong parentFrn) =>
        (frn & 0x0000FFFFFFFFFFFFUL) < 24 || (parentFrn & 0x0000FFFFFFFFFFFFUL) == 11;

    private static void ReadRecords(ReadOnlySpan<byte> data, VolumeIndex index)
    {
        int offset = 0;

        while (offset + UsnRecordLayout.HeaderSize <= data.Length)
        {
            int length = BitConverter.ToInt32(data[(offset + UsnRecordLayout.RecordLength)..]);
            if (length < UsnRecordLayout.HeaderSize || offset + length > data.Length) break;

            ReadOnlySpan<byte> record = data.Slice(offset, length);
            ushort majorVersion = BitConverter.ToUInt16(record[UsnRecordLayout.MajorVersion..]);
            if (majorVersion != 2)
            {
                offset += length;
                continue;
            }

            ulong frn = BitConverter.ToUInt64(record[UsnRecordLayout.FileReferenceNumber..]);
            ulong parent = BitConverter.ToUInt64(record[UsnRecordLayout.ParentFileReferenceNumber..]);

            if (!IsNtfsMetafile(frn, parent))
            {
                uint attributes = BitConverter.ToUInt32(record[UsnRecordLayout.FileAttributes..]);
                int nameLength = BitConverter.ToUInt16(record[UsnRecordLayout.FileNameLength..]);
                int nameOffset = BitConverter.ToUInt16(record[UsnRecordLayout.FileNameOffset..]);

                if (nameOffset >= UsnRecordLayout.HeaderSize && nameLength > 0 && (nameLength & 1) == 0 && nameOffset + nameLength <= length)
                {
                    ReadOnlySpan<char> name = MemoryMarshal.Cast<byte, char>(record.Slice(nameOffset, nameLength));
                    index.Add(frn, parent, name, (attributes & NtfsInterop.FILE_ATTRIBUTE_DIRECTORY) != 0);
                }
            }

            offset += length;
        }
    }

    // =====================================================================
    //  USN journal
    // =====================================================================

    private static void EnsureJournal(SafeFileHandle volume)
    {
        if (QueryJournal(volume, out _)) return;

        var create = new NtfsInterop.CREATE_USN_JOURNAL_DATA
        {
            MaximumSize = 32 * 1024 * 1024,
            AllocationDelta = 4 * 1024 * 1024
        };

        IntPtr input = Marshal.AllocHGlobal(Marshal.SizeOf<NtfsInterop.CREATE_USN_JOURNAL_DATA>());
        try
        {
            Marshal.StructureToPtr(create, input, false);
            NtfsInterop.DeviceIoControl(volume, NtfsInterop.FSCTL_CREATE_USN_JOURNAL,
                input, Marshal.SizeOf<NtfsInterop.CREATE_USN_JOURNAL_DATA>(),
                IntPtr.Zero, 0, out _, IntPtr.Zero);
        }
        finally
        {
            Marshal.FreeHGlobal(input);
        }
    }

    private static bool QueryJournal(SafeFileHandle volume, out NtfsInterop.USN_JOURNAL_DATA_V0 journal)
    {
        int size = Marshal.SizeOf<NtfsInterop.USN_JOURNAL_DATA_V0>();
        IntPtr output = Marshal.AllocHGlobal(size);

        try
        {
            bool ok = NtfsInterop.DeviceIoControl(volume, NtfsInterop.FSCTL_QUERY_USN_JOURNAL,
                IntPtr.Zero, 0, output, size, out _, IntPtr.Zero);

            journal = ok
                ? Marshal.PtrToStructure<NtfsInterop.USN_JOURNAL_DATA_V0>(output)
                : default;

            return ok;
        }
        finally
        {
            Marshal.FreeHGlobal(output);
        }
    }

    /// <summary>
    /// Son okunan USN'den beri olusan degisiklikleri indekse isler.
    /// Journal kesilmisse veya gecersizse JournalOutOfSync doner; cagiran taraf
    /// tam yeniden kurma yapmalidir.
    /// </summary>
    public static JournalSyncResult ApplyJournal(char drive, VolumeIndex index, ulong journalId,
        ref long nextUsn, CancellationToken ct)
    {
        using SafeFileHandle volume = NtfsInterop.OpenVolume(drive);
        if (volume.IsInvalid)
        {
            int error = Marshal.GetLastWin32Error();
            return error == NtfsInterop.ERROR_ACCESS_DENIED
                ? JournalSyncResult.Error
                : JournalSyncResult.VolumeUnavailable;
        }

        var request = new NtfsInterop.READ_USN_JOURNAL_DATA_V0
        {
            StartUsn = nextUsn,
            ReasonMask = NtfsInterop.USN_REASON_FILE_CREATE |
                         NtfsInterop.USN_REASON_FILE_DELETE |
                         NtfsInterop.USN_REASON_RENAME_OLD_NAME |
                         NtfsInterop.USN_REASON_RENAME_NEW_NAME,
            ReturnOnlyOnClose = 0,
            Timeout = 0,
            BytesToWaitFor = 0,
            UsnJournalID = journalId
        };

        int requestSize = Marshal.SizeOf<NtfsInterop.READ_USN_JOURNAL_DATA_V0>();
        IntPtr input = Marshal.AllocHGlobal(requestSize);
        IntPtr output = Marshal.AllocHGlobal(JournalBufferSize);
        var buffer = new byte[JournalBufferSize];

        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();

                request.StartUsn = nextUsn;
                Marshal.StructureToPtr(request, input, false);

                bool ok = NtfsInterop.DeviceIoControl(volume, NtfsInterop.FSCTL_READ_USN_JOURNAL,
                    input, requestSize, output, JournalBufferSize, out int returned, IntPtr.Zero);

                if (!ok)
                {
                    int error = Marshal.GetLastWin32Error();
                    return error switch
                    {
                        NtfsInterop.ERROR_HANDLE_EOF => JournalSyncResult.Ok,
                        NtfsInterop.ERROR_JOURNAL_ENTRY_DELETED
                            or NtfsInterop.ERROR_JOURNAL_NOT_ACTIVE
                            or NtfsInterop.ERROR_JOURNAL_DELETE_IN_PROGRESS
                            or NtfsInterop.ERROR_INVALID_PARAMETER => JournalSyncResult.JournalOutOfSync,
                        NtfsInterop.ERROR_NOT_READY
                            or NtfsInterop.ERROR_DEV_NOT_EXIST
                            or NtfsInterop.ERROR_FILE_NOT_FOUND
                            or NtfsInterop.ERROR_PATH_NOT_FOUND => JournalSyncResult.VolumeUnavailable,
                        _ => JournalSyncResult.Error
                    };
                }

                if (returned <= sizeof(long)) return JournalSyncResult.Ok;

                Marshal.Copy(output, buffer, 0, returned);
                nextUsn = BitConverter.ToInt64(buffer, 0);

                int applied = ApplyRecords(buffer.AsSpan(sizeof(long), returned - sizeof(long)), index);
                if (applied == 0) return JournalSyncResult.Ok;
            }
        }
        finally
        {
            Marshal.FreeHGlobal(input);
            Marshal.FreeHGlobal(output);
        }
    }

    private static int ApplyRecords(ReadOnlySpan<byte> data, VolumeIndex index)
    {
        int offset = 0;
        int count = 0;

        while (offset + UsnRecordLayout.HeaderSize <= data.Length)
        {
            int length = BitConverter.ToInt32(data[(offset + UsnRecordLayout.RecordLength)..]);
            if (length < UsnRecordLayout.HeaderSize || offset + length > data.Length) break;

            ReadOnlySpan<byte> record = data.Slice(offset, length);
            ushort majorVersion = BitConverter.ToUInt16(record[UsnRecordLayout.MajorVersion..]);
            if (majorVersion != 2)
            {
                offset += length;
                count++;
                continue;
            }

            ulong frn = BitConverter.ToUInt64(record[UsnRecordLayout.FileReferenceNumber..]);
            ulong parent = BitConverter.ToUInt64(record[UsnRecordLayout.ParentFileReferenceNumber..]);
            uint reason = BitConverter.ToUInt32(record[UsnRecordLayout.Reason..]);
            uint attributes = BitConverter.ToUInt32(record[UsnRecordLayout.FileAttributes..]);
            int nameLength = BitConverter.ToUInt16(record[UsnRecordLayout.FileNameLength..]);
            int nameOffset = BitConverter.ToUInt16(record[UsnRecordLayout.FileNameOffset..]);

            if (nameOffset >= UsnRecordLayout.HeaderSize && nameLength > 0 && (nameLength & 1) == 0 && nameOffset + nameLength <= length)
            {
                if ((reason & NtfsInterop.USN_REASON_FILE_DELETE) != 0)
                {
                    index.Remove(frn);
                }
                else if ((reason & (NtfsInterop.USN_REASON_FILE_CREATE | NtfsInterop.USN_REASON_RENAME_NEW_NAME)) != 0)
                {
                    if (!IsNtfsMetafile(frn, parent))
                    {
                        ReadOnlySpan<char> name = MemoryMarshal.Cast<byte, char>(record.Slice(nameOffset, nameLength));
                        bool isDirectory = (attributes & NtfsInterop.FILE_ATTRIBUTE_DIRECTORY) != 0;
                        index.AddOrUpdate(frn, parent, name, isDirectory);
                    }
                }
                else if ((reason & NtfsInterop.USN_REASON_RENAME_OLD_NAME) != 0)
                {
                    index.Remove(frn);
                }
            }

            offset += length;
            count++;
        }

        return count;
    }
}
