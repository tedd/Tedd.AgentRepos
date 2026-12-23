using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace AgentRepos.Core.Monitoring;

internal static unsafe partial class UsnNative
{
    public const uint FSCTL_QUERY_USN_JOURNAL = 0x000900F4;
    public const uint FSCTL_READ_UNPRIVILEGED_USN_JOURNAL = 0x000903AB; // Windows 10 1607 or later

    public const uint FILE_LIST_DIRECTORY = 0x1, FILE_READ_ATTRIBUTES = 0x80, SYNCHRONIZE = 0x00100000;
    public const uint FILE_SHARE_READ_WRITE_DELETE = 7, OPEN_EXISTING = 3;
    public const uint FILE_FLAG_BACKUP_SEMANTICS = 0x02000000, FILE_FLAG_OVERLAPPED = 0x40000000;
    public const uint FILE_ATTRIBUTE_DIRECTORY = 0x10;
    public const uint VOLUME_NAME_DOS = 0, VOLUME_NAME_NONE = 0x4;

    public const int ERROR_INVALID_FUNCTION = 1, ERROR_FILE_NOT_FOUND = 2, ERROR_PATH_NOT_FOUND = 3, ERROR_ACCESS_DENIED = 5, ERROR_INVALID_DRIVE = 15,
        ERROR_NOT_READY = 21, ERROR_NOT_SUPPORTED = 50, ERROR_IO_PENDING = 997, ERROR_JOURNAL_DELETE_IN_PROGRESS = 1178,
        ERROR_JOURNAL_NOT_ACTIVE = 1179;

    [Flags]
    public enum Reason : uint
    {
        DataOverwrite = 0x1, DataExtend = 0x2, DataTruncation = 0x4, FileCreate = 0x100, FileDelete = 0x200,
        RenameOldName = 0x1000, RenameNewName = 0x2000, ReparsePointChange = 0x100000
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct USN_JOURNAL_DATA_V2 // 80 bytes; ReFS fills 64, NTFS 80
    {
        public ulong UsnJournalID; public long FirstUsn; public long NextUsn; public long LowestValidUsn; public long MaxUsn;
        public ulong MaximumSize; public ulong AllocationDelta; public ushort MinSupportedMajorVersion; public ushort MaxSupportedMajorVersion;
        public uint Flags; public ulong RangeTrackChunkSize; public long RangeTrackFileSizeThreshold;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct READ_USN_JOURNAL_DATA_V1 // 48 bytes with tail padding
    {
        public long StartUsn; public uint ReasonMask; public uint ReturnOnlyOnClose; public ulong Timeout; public ulong BytesToWaitFor;
        public ulong UsnJournalID; public ushort MinMajorVersion; public ushort MaxMajorVersion;
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    public struct FILE_ID_DESCRIPTOR
    {
        [FieldOffset(0)] public uint dwSize;
        [FieldOffset(4)] public int Type; // 0 = 64 bit id, 2 = 128 bit id
        [FieldOffset(8)] public ulong Lo;
        [FieldOffset(16)] public ulong Hi;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct FILE_ID_INFO { public ulong VolumeSerialNumber; public ulong Lo; public ulong Hi; }
    const int FileIdInfoClass = 18, FileIdExtdDirectoryInfoClass = 19;

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial SafeFileHandle CreateFile(string name, uint access, uint share, nint securityAttributes, uint disposition, uint flags, nint template);

    [LibraryImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool DeviceIoControl(SafeFileHandle h, uint code, void* inBuf, int inLen, void* outBuf, int outLen, int* returned, NativeOverlapped* ov);

    [LibraryImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool CancelIoEx(SafeFileHandle h, NativeOverlapped* ov);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    public static partial SafeFileHandle OpenFileById(SafeFileHandle volumeHint, in FILE_ID_DESCRIPTOR id, uint access, uint share, nint securityAttributes, uint flags);

    [LibraryImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", SetLastError = true)]
    public static partial uint GetFinalPathNameByHandle(SafeFileHandle h, char* buf, uint len, uint flags);

    [LibraryImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetFileInformationByHandleEx(SafeFileHandle h, int infoClass, void* buf, int len);

    /// <summary>Opens a folder with no data access; good enough for the id, the final path and as a hint for OpenFileById.</summary>
    public static SafeFileHandle OpenForQuery(string path) =>
        CreateFile(path, FILE_READ_ATTRIBUTES, FILE_SHARE_READ_WRITE_DELETE, 0, OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS, 0);

    /// <summary>The path with junctions, symlinks, SUBST and 8.3 names resolved. VOLUME_NAME_NONE gives "\dir\sub", VOLUME_NAME_DOS gives "\\?\D:\dir\sub".</summary>
    public static string? FinalPath(SafeFileHandle h, uint form)
    {
        const int cap = 1024;
        char* b = stackalloc char[cap];
        uint n = GetFinalPathNameByHandle(h, b, cap, form);
        if (n == 0) return null;
        if (n < cap) return new string(b, 0, (int)n);
        var big = new char[n + 1];
        fixed (char* p = big) { n = GetFinalPathNameByHandle(h, p, (uint)big.Length, form); return n == 0 || n >= big.Length ? null : new string(p, 0, (int)n); }
    }

    public static bool TryGetId(SafeFileHandle h, out ulong volumeSerial, out UInt128 id)
    {
        FILE_ID_INFO info;
        if (!GetFileInformationByHandleEx(h, FileIdInfoClass, &info, sizeof(FILE_ID_INFO))) { volumeSerial = 0; id = 0; return false; }
        volumeSerial = info.VolumeSerialNumber; id = new UInt128(info.Hi, info.Lo); return true;
    }

    public delegate void FolderEntry(ReadOnlySpan<char> name, UInt128 id, long size, long written, bool isFolder);

    /// <summary>
    /// Names, ids, sizes and times of the entries of a folder. Opens the folder for a moment and none of its files, because an open
    /// handle on a file makes "rename over it" fail in the program that writes it. False when the folder cannot be read.
    /// Size and time of a file that somebody holds open can be old here.
    /// </summary>
    public static bool ListFolder(string path, FolderEntry entry)
    {
        using var h = CreateFile(path, FILE_LIST_DIRECTORY | SYNCHRONIZE, FILE_SHARE_READ_WRITE_DELETE, 0, OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS, 0);
        if (h.IsInvalid) return false;
        const int words = 2048;
        long* buffer = stackalloc long[words]; // FILE_ID_EXTD_DIR_INFO needs 8 byte alignment
        while (GetFileInformationByHandleEx(h, FileIdExtdDirectoryInfoClass, buffer, words * sizeof(long)))
        {
            for (byte* p = (byte*)buffer; ;)
            {
                entry(new((char*)(p + 88), *(int*)(p + 60) / 2), new(*(ulong*)(p + 80), *(ulong*)(p + 72)), *(long*)(p + 40), *(long*)(p + 24), (*(uint*)(p + 56) & FILE_ATTRIBUTE_DIRECTORY) != 0);
                uint next = *(uint*)p;
                if (next == 0) break;
                p += next;
            }
        }
        return Marshal.GetLastPInvokeError() == 18; // ERROR_NO_MORE_FILES
    }
}
