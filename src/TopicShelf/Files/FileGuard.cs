using System.Buffers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace TopicShelf.Files;

/// <summary>
/// Держит файл, пока он отправляется. Читать его можно всем, а изменить, переименовать или стереть
/// никто не сможет, поэтому в Telegram уйдёт ровно то, что лежит на диске.
/// </summary>
public sealed class FileGuard : IDisposable
{
    private readonly SafeFileHandle handle;

    private FileGuard(string path, SafeFileHandle handle, FileStamp stamp)
    {
        Path = path;
        this.handle = handle;
        Stamp = stamp;
    }

    public string Path { get; }
    public FileStamp Stamp { get; }

    /// <summary>Null, если файл ещё копируется, занят другой программой или уже исчез.</summary>
    public static FileGuard? TryOpen(string path)
    {
        var handle = Native.Open(path, Native.GenericRead, Native.ShareRead);
        if (handle.IsInvalid) return null;
        return new FileGuard(path, handle, Native.Stamp(handle));
    }

    /// <summary>Отпечаток содержимого (SHA-256). У одинаковых файлов он одинаковый, как бы они ни назывались.</summary>
    public async Task<string> Hash(Action<long>? progress = null, CancellationToken stop = default)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(1 << 20);
        try
        {
            long done = 0;
            while (true)
            {
                stop.ThrowIfCancellationRequested();
                var read = await Task.Run(() => RandomAccess.Read(handle, buffer, done), stop).ConfigureAwait(false);
                if (read == 0) break;
                hash.AppendData(buffer, 0, read);
                done += read;
                progress?.Invoke(done);
            }
            return Convert.ToHexStringLower(hash.GetHashAndReset());
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public void Dispose() => handle.Dispose();
}

public enum EraseResult
{
    Done,

    /// <summary>Файла по этому пути уже нет.</summary>
    AlreadyGone,

    /// <summary>По этому пути теперь лежит другой файл. Его трогать нельзя.</summary>
    Different,

    /// <summary>Файл занят другой программой или Windows не даёт его стереть.</summary>
    Refused,
}

/// <summary>Стирает загруженный файл, но только если это тот самый файл и он не изменился.</summary>
public static class Eraser
{
    public static EraseResult Erase(string path, FileStamp expected, bool toBin)
    {
        var result = EraseOnce(path, expected, toBin);
        if (result != EraseResult.Refused || !DropReadOnly(path)) return result;
        return EraseOnce(path, expected, toBin);
    }

    private static EraseResult EraseOnce(string path, FileStamp expected, bool toBin)
    {
        // Пока файл открыт здесь, никто не успеет подменить его между проверкой и удалением.
        using (var handle = Native.Open(path, Native.Delete | Native.ReadAttributes, Native.ShareRead, Native.OpenReparsePoint))
        {
            if (handle.IsInvalid)
            {
                return Marshal.GetLastPInvokeError() switch
                {
                    Native.ErrorFileNotFound or Native.ErrorPathNotFound => EraseResult.AlreadyGone,
                    _ => EraseResult.Refused,
                };
            }
            if (Native.Stamp(handle) != expected) return EraseResult.Different;
            if (!toBin) return Native.MarkDeleted(handle) ? EraseResult.Done : EraseResult.Refused;
        }
        return Native.MoveToBin(path) ? EraseResult.Done : EraseResult.Refused;
    }

    /// <summary>Снимает пометку «только чтение»: из-за неё удалить файл может не получиться.</summary>
    private static bool DropReadOnly(string path)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReadOnly) == 0) return false;
            File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
