using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace TopicShelf.Files;

/// <summary>Приметы файла: по ним видно, что это тот же самый файл и что его не изменили.</summary>
public readonly record struct FileStamp(string Id, long Size, DateTime Changed);

/// <summary>Обращения к Windows, которых нет в .NET.</summary>
internal static unsafe partial class Native
{
    public const uint GenericRead = 0x80000000;
    public const uint Delete = 0x00010000;
    public const uint ReadAttributes = 0x0080;
    public const uint ShareRead = 1;
    public const uint ShareWrite = 2;
    public const uint ShareDelete = 4;
    public const uint OpenExisting = 3;
    public const uint BackupSemantics = 0x02000000;
    public const uint OpenReparsePoint = 0x00200000;

    public const int ErrorFileNotFound = 2;
    public const int ErrorPathNotFound = 3;
    public const int ErrorAccessDenied = 5;
    public const int ErrorSharingViolation = 32;
    public const int ErrorLockViolation = 33;

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct FileInformation
    {
        public uint Attributes;
        public long Created, Accessed, Written;
        public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    public static SafeFileHandle Open(string path, uint access, uint share, uint flags = 0) =>
        CreateFileW(LongPath(path), access, share, 0, OpenExisting, flags, 0);

    public static FileStamp Stamp(SafeFileHandle handle)
    {
        if (!GetFileInformationByHandle(handle, out var info)) throw new Win32Exception();
        return new FileStamp(
            $"{info.Volume:x8}:{(ulong)info.IndexHigh << 32 | info.IndexLow:x16}",
            (long)info.SizeHigh << 32 | info.SizeLow,
            DateTime.FromFileTimeUtc(info.Written));
    }

    /// <summary>Номер папки на диске. Он не меняется, когда папку переименовывают. Null, если узнать его нельзя.</summary>
    public static string? FolderId(string path)
    {
        using var handle = Open(path, ReadAttributes, ShareRead | ShareWrite | ShareDelete, BackupSemantics);
        return handle.IsInvalid ? null : Stamp(handle).Id;
    }

    /// <summary>
    /// Помечает открытый файл на удаление. Имя исчезает сразу, даже если файл кто-то ещё читает.
    /// </summary>
    public static bool MarkDeleted(SafeFileHandle handle)
    {
        const int dispositionEx = 21, disposition = 4;
        const uint delete = 1, posix = 2, ignoreReadOnly = 0x10;
        var modern = delete | posix | ignoreReadOnly;
        if (SetFileInformationByHandle(handle, dispositionEx, &modern, sizeof(uint))) return true;
        // Флешки и сетевые диски новый способ не понимают.
        byte plain = 1;
        return SetFileInformationByHandle(handle, disposition, &plain, sizeof(byte));
    }

    /// <summary>Перемещает файл в Корзину без вопросов и окон.</summary>
    public static bool MoveToBin(string path)
    {
        const uint delete = 3;
        const ushort silent = 0x4, noConfirmation = 0x10, allowUndo = 0x40, noErrorUi = 0x400;
        // Список путей заканчивается двойным нулём.
        fixed (char* from = path + "\0\0")
        {
            var operation = new ShellOperation
            {
                Function = delete,
                From = from,
                Flags = silent | noConfirmation | allowUndo | noErrorUi,
            };
            return SHFileOperationW(&operation) == 0 && operation.Aborted == 0 && !File.Exists(path);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ShellOperation
    {
        public nint Window;
        public uint Function;
        public char* From;
        public char* To;
        public ushort Flags;
        public int Aborted;
        public nint NameMappings;
        public char* ProgressTitle;
    }

    private static string LongPath(string path) =>
        path.Length < 248 || path.StartsWith(@"\\", StringComparison.Ordinal) ? path : @"\\?\" + Path.GetFullPath(path);

    [LibraryImport("kernel32", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFileW(string path, uint access, uint share, nint security, uint disposition, uint flags, nint template);

    [LibraryImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetFileInformationByHandle(SafeFileHandle file, out FileInformation info);

    [LibraryImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetFileInformationByHandle(SafeFileHandle file, int kind, void* info, uint size);

    [LibraryImport("shell32")]
    private static partial int SHFileOperationW(ShellOperation* operation);
}
