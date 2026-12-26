using System.Text.Json;
using TopicShelf.Fakes;
using TopicShelf.Storage;

namespace TopicShelf.Demo;

/// <summary>
/// Программа с учебным Telegram вместо настоящего: все экраны можно пройти без аккаунта.
/// Запуск: <c>TopicShelf.Demo.exe &lt;папка&gt; [--signed] [--speed байт_в_секунду] [--quit]</c>.
///
/// В папке появятся <c>data</c> (данные программы), <c>files</c> (главная папка) и <c>server.json</c>
/// (что «лежит в Telegram»). Подходит любой номер, любой код, кроме 00000, и облачный пароль «1234».
/// Файл <c>offline</c> в этой папке отключает связь. <c>--place x,y,ширина,высота</c> ставит окно в нужное место.
/// Файл <c>drop.txt</c> со списком путей действует так, будто эти файлы перетащили в окно. <c>--root</c> задаёт главную папку.
/// <c>--real</c> подключает настоящий Telegram, но данные и папки остаются отдельными от установленной программы.
/// </summary>
public static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        var home = Directory.CreateDirectory(Path.GetFullPath(args.FirstOrDefault(arg => !arg.StartsWith('-')) ?? "demo")).FullName;
        var server = new FakeServer(TimeProvider.System)
        {
            CloudPassword = "1234",
            BytesPerSecond = long.Parse(After(args, "--speed") ?? "6000000"),
        };
        Fill(server);
        server.Papers.AddRange(FakePapers.All);
        var memory = Path.Combine(home, "server.json");
        Restore(server, memory);
        if (args.Contains("--signed")) server.SignedIn = true;

        FakeTdlib? library = null;
        System.Windows.Window? shown = null;
        var keeper = new Timer(_ =>
        {
            Save(server, memory);
            var dropped = Path.Combine(home, "drop.txt");
            if (File.Exists(dropped))
            {
                var files = File.ReadAllLines(dropped);
                File.Delete(dropped);
                shown?.Dispatcher.BeginInvoke(() => ((Ui.AppModel)shown.DataContext).Shell?.Accept(files));
            }
            var online = !File.Exists(Path.Combine(home, "offline"));
            if (online == server.Online || library is null) return;
            server.Online = online;
            library.SetOnline(online);
        }, null, 300, 300);

        TopicShelf.Program.Start(new Launch
        {
            Paths = new AppPaths(Path.Combine(home, "data")),
            Root = After(args, "--root") ?? Path.Combine(home, "files"),
            Telegram = () => args.Contains("--real") ? new TopicShelf.Telegram.TdLibrary() : library = new FakeTdlib(server),
            HideSecrets = false,
            InTray = args.Contains("--tray"),
            Prepare = window =>
            {
                shown = window;
                if (After(args, "--place")?.Split(',').Select(double.Parse).ToArray() is not [var x, var y, var width, var height]) return;
                (window.WindowStartupLocation, window.ShowActivated) = (System.Windows.WindowStartupLocation.Manual, false);
                (window.Left, window.Top, window.Width, window.Height) = (x, y, width, height);
            },
        }, args.Contains(TopicShelf.Program.QuitFlag));
        keeper.Dispose();
        Save(server, memory);
    }

    /// <summary>Группы, в которых «пользователь уже состоит».</summary>
    private static void Fill(FakeServer server)
    {
        var forest = server.AddGroup("Лесные звери", "Лисы", "Волки", "Медведи", "Барсуки", "Правила");
        (forest.Status, forest.Members, forest.Address) = ("chatMemberStatusMember", 1284, "lesnye_zveri");
        forest.Topics[^1].Closed = true;
        var neighbours = server.AddGroup("Соседи по дому");
        (neighbours.Status, neighbours.Members, neighbours.Forum) = ("chatMemberStatusMember", 214, false);
        var family = server.AddGroup("Семья");
        (family.Members, family.Forum) = (5, false);
        server.AddGroup("Рецепты", "Супы", "Выпечка", "Салаты").Members = 12;
    }

    private static string? After(string[] args, string name) => Array.IndexOf(args, name) is var at and >= 0 && at + 1 < args.Length ? args[at + 1] : null;

    private static void Save(FakeServer server, string path)
    {
        lock (server.Gate)
        {
            var text = JsonSerializer.Serialize(new Snapshot(server.SignedIn, [.. server.Groups], new(server.Parts)));
            if (File.Exists(path) && File.ReadAllText(path) == text) return;
            File.WriteAllText(path, text);
        }
    }

    private static void Restore(FakeServer server, string path)
    {
        if (!File.Exists(path) || JsonSerializer.Deserialize<Snapshot>(File.ReadAllText(path)) is not { } saved) return;
        server.SignedIn = saved.SignedIn;
        server.Groups.Clear();
        server.Groups.AddRange(saved.Groups);
        foreach (var (file, done) in saved.Parts) server.Parts[file] = done;
    }

    private sealed record Snapshot(bool SignedIn, List<FakeGroup> Groups, Dictionary<string, long> Parts);
}
