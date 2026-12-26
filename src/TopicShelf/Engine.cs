using TopicShelf.Files;
using TopicShelf.Media;
using TopicShelf.Papers;
using TopicShelf.Storage;
using TopicShelf.Telegram;
using TopicShelf.Work;

namespace TopicShelf;

/// <summary>Вся программа без окна: вход, папки, очередь и отправка.</summary>
public sealed class Engine
{
    private static readonly TimeSpan CloseTime = TimeSpan.FromSeconds(8);

    private readonly CancellationTokenSource stopping = new();
    private readonly RootWatcher watcher = new();
    private readonly PowerGuard power = new();
    private readonly TimeProvider time;
    private readonly Bell scanSoon;
    private readonly Bell tidySoon;
    private Task work = Task.CompletedTask;

    public Engine(AppPaths paths, ITdTransport transport, IMediaReader media, ICipher cipher, TimeProvider time)
    {
        this.time = time;
        scanSoon = new Bell(time);
        tidySoon = new Bell(time);
        ErrorLog.Open(paths.Errors);
        Options = new OptionsStore(paths.Options);
        Secrets = new SecretStore(paths.Secrets, cipher);
        Ledger = new Ledger(paths.Ledger, time);
        Thumbs = new Thumbs(paths.Thumbs);
        // Паузы и очередь живут по ровным часам, а записи о загруженном — по настоящим.
        var steady = new SteadyTime(time);
        Board = new Board(steady);
        var td = new TdClient(transport);
        var system = Environment.OSVersion.Version.Build >= 22000 ? "Windows 11" : "Windows 10";
        Account = new Account(td, Secrets, paths.Account, new DeviceInfo(system, "", AppInfo.Version), time);
        Groups = new Groups(td);
        Papers = new Wallpapers(Options, new PaperStore(paths.Papers), new Backgrounds(td, Account));
        Librarian = new Librarian(Options, Groups, Ledger, steady);
        Conveyor = new Conveyor(Options, Account, Librarian, Board, Ledger, new Postman(td, Account, Groups), media, Thumbs, paths, steady);

        watcher.Changed += () =>
        {
            scanSoon.Ring();
            tidySoon.Ring();
        };
        Groups.Changed += chatId =>
        {
            if (Options.Current.Groups.All(group => group.ChatId != chatId)) return;
            Librarian.MarkStale(chatId);
            tidySoon.Ring();
        };
        Librarian.RightsChanged += chatId =>
        {
            Conveyor.Retry(item => item.State == FileState.Blocked && item.Shelf?.ChatId == chatId);
        };
        Account.State.Changed += _ => tidySoon.Ring();
        Account.Online.Changed += _ => tidySoon.Ring();
    }

    public OptionsStore Options { get; }
    public SecretStore Secrets { get; }
    public Account Account { get; }
    public Groups Groups { get; }
    public Wallpapers Papers { get; }
    public Librarian Librarian { get; }
    public Board Board { get; }
    public Ledger Ledger { get; }
    public Thumbs Thumbs { get; }
    public Conveyor Conveyor { get; }

    public void Start()
    {
        Account.Start();
        work = Task.WhenAll(
            Task.Run(() => Conveyor.Run(stopping.Token)),
            Task.Run(() => WatchFolders(stopping.Token)),
            Task.Run(() => TidyFolders(stopping.Token)),
            Task.Run(() => FetchPapers(stopping.Token)),
            Task.Run(() => KeepAwake(stopping.Token)));
    }

    /// <summary>Останавливает отправку и закрывает Telegram. Недогруженное продолжится при следующем запуске.</summary>
    public async Task Stop()
    {
        await stopping.CancelAsync().ConfigureAwait(false);
        await Task.WhenAny(work, Task.Delay(CloseTime, time)).ConfigureAwait(false);
        await Account.Close(CloseTime).ConfigureAwait(false);
        watcher.Dispose();
        power.Dispose();
        Ledger.Dispose();
    }

    /// <summary>Для тестов: программа исчезла, ничего не успев доделать.</summary>
    internal async Task Vanish()
    {
        await stopping.CancelAsync().ConfigureAwait(false);
        await Task.WhenAny(work, Task.Delay(CloseTime, time)).ConfigureAwait(false);
        watcher.Dispose();
        Ledger.Dispose();
    }

    /// <summary>Посмотреть папки прямо сейчас, не дожидаясь очередного обхода.</summary>
    public void Look()
    {
        scanSoon.Ring();
        tidySoon.Ring();
        Conveyor.Wake();
    }

    private async Task WatchFolders(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                var root = Options.Current.Root;
                watcher.Follow(root);
                if (Directory.Exists(root))
                {
                    var unerased = Unerased(root);
                    Board.Apply(Librarian.Scan(), unerased);
                }
            }
            catch (Exception e)
            {
                ErrorLog.Write("Обход папок", e);
            }
            // Пока есть свежие файлы, смотрим часто: вдруг они уже докопировались.
            var fresh = Board.Items.Values.Any(item => item.State == FileState.Settling || item is { State: FileState.NoShelf, Issue: FolderIssue.Pending });
            await Wait(scanSoon, fresh ? TimeSpan.FromSeconds(1) : TimeSpan.FromSeconds(20), stop).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Файлы, которые уже в группе, но ещё лежат на диске. Если файл исчез сам или по этому пути теперь
    /// другой, дел с ним больше нет.
    /// </summary>
    private Dictionary<string, Delivery> Unerased(string root)
    {
        var result = new Dictionary<string, Delivery>(StringComparer.OrdinalIgnoreCase);
        foreach (var delivery in Ledger.NotErased)
        {
            var file = new FileInfo(delivery.Path);
            var ours = delivery.Path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
            if (ours && file.Exists && file.Length == delivery.Stamp.Size && file.LastWriteTimeUtc == delivery.Stamp.Changed) result[delivery.Path] = delivery;
            else if (!Board.Items.TryGetValue(delivery.Path, out var item) || !item.InHands) Ledger.Finish(delivery.Id);
        }
        return result;
    }

    private async Task TidyFolders(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            var waiting = false;
            if (Account.State.Value is SignIn.Ready && Account.Online.Value && Directory.Exists(Options.Current.Root))
            {
                try
                {
                    await Librarian.Tidy().ConfigureAwait(false);
                    waiting = Options.Current.Groups.Any(group => Librarian.StateOf(group.ChatId).Issues.Values.Contains(FolderIssue.Pending));
                    scanSoon.Ring();
                }
                catch (Exception e)
                {
                    if (e is not TdError error || !Refusal.IsConnection(error)) ErrorLog.Write("Папки и категории", e);
                }
            }
            await Wait(tidySoon, waiting ? TimeSpan.FromSeconds(2) : TimeSpan.FromSeconds(30), stop).ConfigureAwait(false);
        }
    }

    /// <summary>После входа узнаёт у Telegram, какие есть обои. До входа и без связи видно то, что уже на диске.</summary>
    private async Task FetchPapers(CancellationToken stop)
    {
        for (var pause = TimeSpan.FromMinutes(1); ; pause *= 4)
        {
            try
            {
                await Account.State.When(state => state is SignIn.Ready, stop).ConfigureAwait(false);
                await Papers.Refresh(stop).ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception e)
            {
                if (e is not TdError error || !Refusal.IsConnection(error)) ErrorLog.Write("Обои", e);
            }
            await Task.Delay(pause, time, stop).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private async Task KeepAwake(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            power.Hold(Options.Current.KeepAwake && Conveyor.View.Phase == Phase.Working);
            await Task.Delay(TimeSpan.FromSeconds(5), time, stop).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private async Task Wait(Bell bell, TimeSpan patience, CancellationToken stop)
    {
        // События приходят пачками. Даём пачке закончиться, чтобы не обходить папки на каждое.
        if (await bell.Wait(patience, stop).ConfigureAwait(false))
            await Task.Delay(TimeSpan.FromMilliseconds(400), time, stop).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }
}

public static class AppInfo
{
    public const string Name = "По полочкам";
    public const string Repository = "https://github.com/estread11-dot/TopicShelf";

    public static string Version { get; } = typeof(AppInfo).Assembly.GetName().Version!.ToString(3);
}
