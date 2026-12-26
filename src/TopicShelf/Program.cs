using System.Security.Cryptography;
using System.Text;
using TopicShelf.Storage;
using TopicShelf.Ui;

namespace TopicShelf;

public static class Program
{
    /// <summary>Просит работающую программу закрыться и ждёт её. Так поступают установщик и удаление.</summary>
    public const string QuitFlag = "--quit";

    /// <summary>Открывает главную папку. Так работает ярлык на рабочем столе: он верен, даже если папку потом сменили.</summary>
    public const string FolderFlag = "--folder";

    [STAThread]
    public static void Main(string[] args)
    {
        if (args.Contains(FolderFlag) && new OptionsStore(AppPaths.Default.Options).Current.Root is var root && Directory.Exists(root)) Links.Folder(root);
        else Start(new Launch { InTray = args.Contains(Autostart.TrayFlag) }, args.Contains(QuitFlag));
    }

    /// <summary>Запускает программу или, если она уже работает с теми же данными, показывает её окно.</summary>
    public static void Start(Launch launch, bool quit)
    {
        var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(launch.Paths.Home.ToUpperInvariant())))[..16];
        using var single = new Mutex(initiallyOwned: false, $@"Local\TopicShelf-{id}");
        using var show = new EventWaitHandle(false, EventResetMode.AutoReset, $@"Local\TopicShelf-show-{id}");
        using var leave = new EventWaitHandle(false, EventResetMode.AutoReset, $@"Local\TopicShelf-quit-{id}");
        var first = Take(single, TimeSpan.Zero);
        if (quit)
        {
            if (!first)
            {
                leave.Set();
                first = Take(single, TimeSpan.FromSeconds(30));
            }
            if (first) single.ReleaseMutex();
            return;
        }
        if (!first)
        {
            show.Set();
            return;
        }
        // Просьбы, оставшиеся от прошлого запуска, к этому не относятся.
        leave.Reset();
        show.Reset();
        var app = new App(launch);
        var listener = new Thread(() =>
        {
            while (true)
            {
                if (WaitHandle.WaitAny([show, leave]) == 0) app.Reveal();
                else app.Leave();
            }
        }) { IsBackground = true, Name = "requests" };
        listener.Start();
        app.Run();
        single.ReleaseMutex();
    }

    private static bool Take(Mutex mutex, TimeSpan patience)
    {
        try
        {
            return mutex.WaitOne(patience);
        }
        catch (AbandonedMutexException)
        {
            // Прошлый запуск оборвался, но место теперь свободно.
            return true;
        }
    }
}
