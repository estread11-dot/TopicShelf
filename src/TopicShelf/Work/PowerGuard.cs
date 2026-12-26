using System.Runtime.InteropServices;

namespace TopicShelf.Work;

/// <summary>Не даёт компьютеру заснуть, пока идёт загрузка. Экран при этом гаснет как обычно.</summary>
public sealed unsafe partial class PowerGuard : IDisposable
{
    private const int SystemRequired = 1;

    private nint request = -1;
    private bool holding;

    public void Hold(bool hold)
    {
        if (hold == holding) return;
        if (request == -1)
        {
            fixed (char* reason = "По полочкам загружает файлы в Telegram")
            {
                var context = new Reason { Version = 0, Flags = 1, Text = reason };
                request = PowerCreateRequest(&context);
            }
            if (request == -1) return;
        }
        holding = hold ? PowerSetRequest(request, SystemRequired) : !PowerClearRequest(request, SystemRequired);
    }

    public void Dispose()
    {
        if (request == -1) return;
        Hold(false);
        CloseHandle(request);
        request = -1;
    }

    /// <summary>REASON_CONTEXT: простая строка вместо ссылки на ресурс.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct Reason
    {
        public uint Version;
        public uint Flags;
        public char* Text;
        private readonly nint reserved1, reserved2;
    }

    [LibraryImport("kernel32")]
    private static partial nint PowerCreateRequest(Reason* context);

    [LibraryImport("kernel32")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PowerSetRequest(nint request, int kind);

    [LibraryImport("kernel32")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PowerClearRequest(nint request, int kind);

    [LibraryImport("kernel32")]
    private static partial int CloseHandle(nint handle);
}
