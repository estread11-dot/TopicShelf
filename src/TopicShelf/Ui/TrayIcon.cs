using System.Runtime.InteropServices;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;

namespace TopicShelf.Ui;

/// <summary>Значок возле часов. Обращается к Windows напрямую, чтобы не тащить с собой ещё одну библиотеку окон.</summary>
public sealed unsafe partial class TrayIcon : IDisposable
{
    private const int CallbackMessage = 0x8001;
    private const uint Add = 0, Modify = 1, Delete = 2, SetVersion = 4;
    private const uint HasMessage = 1, HasIcon = 2, HasTip = 4, HasBalloon = 0x10, ShowTip = 0x80;

    private readonly HwndSource window;
    private readonly nint picture, largePicture;
    private readonly int explorerRestarted = RegisterWindowMessageW("TaskbarCreated");
    private readonly ContextMenu menu;
    private readonly MenuItem pause;
    private readonly Action open;
    private Action? onBalloon;
    private string tip = AppInfo.Name;

    public TrayIcon(Action open, Action openFolder, Action togglePause, Action exit)
    {
        this.open = open;
        window = new HwndSource(new HwndSourceParameters("TopicShelf tray") { Width = 0, Height = 0, WindowStyle = 0 });
        window.AddHook(OnMessage);
        ExtractIconExW(Environment.ProcessPath!, 0, out largePicture, out picture, 1);
        pause = Item("Пауза", "\uE769", togglePause);
        menu = new ContextMenu
        {
            Placement = PlacementMode.Mouse,
            Items = { Item("Открыть", "\uE737", open), Item("Главная папка", "\uE838", openFolder), pause, Item("Выход", "\uE711", exit) },
        };
        Appear();
    }

    /// <summary>Подсказка у значка и надпись в меню.</summary>
    public void Describe(string text, bool isPaused)
    {
        pause.Header = isPaused ? "Продолжить загрузку" : "Приостановить загрузку";
        Look.SetGlyph(pause, isPaused ? "\uE768" : "\uE769");
        if (tip == text) return;
        tip = text;
        var data = Data(HasTip | ShowTip);
        Copy(text, data.Tip, 128);
        Shell_NotifyIconW(Modify, &data);
    }

    public void Notify(string title, string text, Action? onClick = null)
    {
        const uint userIcon = 4, largeIcon = 0x20;
        onBalloon = onClick;
        var data = Data(HasBalloon);
        Copy(title, data.BalloonTitle, 64);
        Copy(text, data.Balloon, 256);
        data.BalloonFlags = userIcon | largeIcon;
        data.BalloonIcon = largePicture;
        Shell_NotifyIconW(Modify, &data);
    }

    public void Dispose()
    {
        var data = Data(0);
        Shell_NotifyIconW(Delete, &data);
        window.Dispose();
        if (picture != 0) DestroyIcon(picture);
        if (largePicture != 0) DestroyIcon(largePicture);
    }

    private void Appear()
    {
        var data = Data(HasMessage | HasIcon | HasTip | ShowTip);
        data.Callback = CallbackMessage;
        data.Icon = picture;
        Copy(tip, data.Tip, 128);
        Shell_NotifyIconW(Add, &data);
        data.Version = 4;
        Shell_NotifyIconW(SetVersion, &data);
    }

    private nint OnMessage(nint handle, int message, nint first, nint second, ref bool handled)
    {
        const int select = 0x400, keySelect = 0x401, contextMenu = 0x7B, balloonClick = 0x405;
        // Проводник перезапустился, и значок пропал вместе с ним.
        if (message == explorerRestarted) Appear();
        if (message != CallbackMessage) return 0;
        handled = true;
        switch ((int)second & 0xFFFF)
        {
            case select or keySelect:
                open();
                break;
            case contextMenu:
                ShowMenu();
                break;
            case balloonClick:
                (onBalloon ?? open)();
                break;
        }
        return 0;
    }

    private void ShowMenu()
    {
        // Без этого меню не закроется, если нажать мимо.
        SetForegroundWindow(window.Handle);
        menu.IsOpen = true;
    }

    private NotifyData Data(uint flags) => new() { Size = sizeof(NotifyData), Window = window.Handle, Id = 1, Flags = flags };

    private static void Copy(string text, char* place, int room)
    {
        var length = Math.Min(text.Length, room - 1);
        text.AsSpan(0, length).CopyTo(new Span<char>(place, room));
        place[length] = '\0';
    }

    private static MenuItem Item(string text, string glyph, Action act)
    {
        var item = new MenuItem { Header = text };
        Look.SetGlyph(item, glyph);
        item.Click += (_, _) => act();
        return item;
    }

    /// <summary>NOTIFYICONDATAW.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct NotifyData
    {
        public int Size;
        public nint Window;
        public uint Id, Flags, Callback;
        public nint Icon;
        public fixed char Tip[128];
        public uint State, StateMask;
        public fixed char Balloon[256];
        public uint Version;
        public fixed char BalloonTitle[64];
        public uint BalloonFlags;
        public Guid Guid;
        public nint BalloonIcon;
    }

    [LibraryImport("shell32")]
    private static partial int Shell_NotifyIconW(uint action, NotifyData* data);

    [LibraryImport("shell32", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint ExtractIconExW(string file, int index, out nint large, out nint small, uint count);

    [LibraryImport("user32")]
    private static partial int DestroyIcon(nint icon);

    [LibraryImport("user32", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int RegisterWindowMessageW(string name);

    [LibraryImport("user32")]
    private static partial int SetForegroundWindow(nint window);
}
