using System.Windows.Media;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TopicShelf.Files;
using TopicShelf.Storage;
using TopicShelf.Telegram;
using TopicShelf.Work;

namespace TopicShelf.Ui;

/// <summary>Файл или папка в окошке отправки.</summary>
public sealed record SendRow(string Name, string About, string Glyph);

/// <summary>Окошко «Отправить файлы»: появляется, когда их перетащили в окно или выбрали скрепкой.</summary>
public sealed partial class SendFilesModel : DialogModel
{
    private const int Shown = 6;

    private readonly Engine engine;
    private readonly IReadOnlyList<string> paths;
    private readonly string folder;
    private readonly CancellationTokenSource stopping = new();

    [ObservableProperty, NotifyPropertyChangedFor(nameof(Fate))] private bool eraseOriginals;
    [ObservableProperty] private double percent;

    public SendFilesModel(Engine engine, IReadOnlyList<string> paths, string category, string folder)
    {
        (this.engine, this.paths, this.folder) = (engine, paths, folder);
        eraseOriginals = engine.Options.Current.EraseOriginals;
        (var count, Bytes) = Intake.Measure(paths);
        Title = $"Отправить {Words.Files(count)} в «{category}»";
        CanSend = count > 0;
        Rows = [.. paths.Take(Shown).Select(path => Directory.Exists(path)
            ? new SendRow(Path.GetFileName(path), "папка целиком", "\uE8B7")
            : new SendRow(Path.GetFileName(path), Words.Size(new FileInfo(path).Length), Glyphs.Of(path)))];
        More = paths.Count > Shown ? $"и ещё {paths.Count - Shown}" : "";
        if (!CanSend) Error = "Здесь нечего отправлять: папка пустая.";
        Closed += stopping.Cancel;
    }

    public string Title { get; }
    public long Bytes { get; }
    public bool CanSend { get; }
    public IReadOnlyList<SendRow> Rows { get; }
    public string More { get; }

    public string Fate => EraseOriginals
        ? "Исходные файлы сотрутся с компьютера, когда Telegram подтвердит, что они в группе."
        : "Исходные файлы останутся там, где лежат сейчас.";

    [RelayCommand]
    private async Task Send()
    {
        var move = EraseOriginals;
        engine.Options.Update(options => options with { EraseOriginals = move });
        var done = await Try(() => Task.Run(() => Intake.Place(paths, folder, move, step => Percent = Bytes == 0 ? 0 : 100.0 * step / Bytes, stopping.Token)));
        engine.Look();
        if (done) Close();
    }
}

/// <summary>Сведения о группе и всё, что с ней можно сделать.</summary>
public sealed partial class GroupInfoModel : DialogModel
{
    private readonly Engine engine;
    private readonly Action<DialogModel> ask;

    [ObservableProperty] private string about = "";
    [ObservableProperty] private string openness = "";
    [ObservableProperty] private bool isOpen;
    [ObservableProperty] private bool canShare;
    [ObservableProperty] private bool canEnableTopics;
    [ObservableProperty] private bool isFolderMissing;
    [ObservableProperty] private string warning = "";
    [ObservableProperty] private string folder = "";

    public GroupInfoModel(Engine engine, GroupItem group, Action<DialogModel> ask)
    {
        (this.engine, this.ask, Group) = (engine, ask, group);
        Refresh();
    }

    public GroupItem Group { get; }
    public string Title => Group.Title;
    public string Initial => Group.Initial;
    public Brush Circle => Group.Circle;
    public BitmapSource? Photo => Group.Photo;
    public bool CanOpenInTelegram => Links.CanOpen(Group.ChatId);

    public override void Refresh()
    {
        var state = engine.Librarian.StateOf(Group.ChatId);
        var link = engine.Options.Current.Groups.FirstOrDefault(item => item.ChatId == Group.ChatId);
        var info = state.Info;
        Folder = link is null ? "" : Path.Combine(engine.Options.Current.Root, link.Folder);
        IsFolderMissing = state.FolderMissing;
        IsOpen = info?.IsOpen == true;
        Openness = info is null ? "" : info.IsOpen ? info.Address is { } address ? $"t.me/{address}" : "Открытая" : "Закрытая";
        CanShare = info is { Mine: true, IsBasic: false };
        CanEnableTopics = info is { HasTopics: false, Mine: true, IsChannel: false };
        About = info is null ? ShellModel.AboutGroup(state) : string.Join(", ", new[]
        {
            info.IsChannel ? "канал" : info.Mine ? "ваша группа" : "чужая группа",
            info.IsChannel ? Words.Count(info.Members, "подписчик", "подписчика", "подписчиков") : info.Members == 1 ? "только вы" : Words.Members(info.Members),
        });
        Warning = state switch
        {
            { Gone: true } or { Info.Permit: Permit.None } => "Группа недоступна: её удалили, вы из неё вышли или вам запретили отправлять туда файлы.",
            { FolderMissing: true } => "Папку этой группы удалили с компьютера.",
            { Info: { } limited } when limited.Permit != Permit.All => $"Владелец не разрешает отправлять {Forbidden(limited.Permit)}.",
            { Info.SlowMode: true } => "Владелец ограничил, как часто можно писать в группу. Программа выдерживает паузы сама.",
            _ => "",
        };
    }

    private static string Forbidden(Permit permit) => string.Join(", ", new[]
    {
        permit.HasFlag(Permit.Documents) ? null : "файлы",
        permit.HasFlag(Permit.Videos) ? null : "видео",
        permit.HasFlag(Permit.Photos) ? null : "фото",
        permit.HasFlag(Permit.Audio) ? null : "музыку",
    }.OfType<string>());

    [RelayCommand]
    private void OpenFolder() => Links.Folder(Folder);

    [RelayCommand]
    private void OpenInTelegram() => Links.Group(Group.ChatId, 0);

    [RelayCommand]
    private Task RestoreFolder() => Try(async () =>
    {
        await engine.Librarian.RestoreGroupFolder(Group.ChatId);
        engine.Look();
        Refresh();
    });

    [RelayCommand]
    private Task Reload() => Try(async () =>
    {
        engine.Librarian.MarkStale(Group.ChatId);
        await engine.Librarian.Tidy();
        Refresh();
    });

    [RelayCommand]
    private void Share()
    {
        if (!IsOpen)
        {
            ask(new OpenGroupModel(engine.Groups, Group.ChatId, Title, engine.Ledger.All.Count(item => item.ChatId == Group.ChatId && item.IsInGroup)));
            return;
        }
        ask(new QuestionModel($"Закрыть группу «{Title}»?",
            "Публичный адрес исчезнет, и посторонние больше не найдут группу. Те, кто уже вступил, останутся в ней.", "Закрыть группу",
            () => engine.Groups.SetAddress(Group.ChatId, "")));
    }

    [RelayCommand]
    private void EnableTopics() => ask(new QuestionModel($"Включить категории в группе «{Title}»?",
        "Участники увидят группу как список категорий. Старые сообщения останутся в общей ленте.", "Включить", async () =>
        {
            await engine.Groups.EnableTopics(Group.ChatId);
            engine.Librarian.MarkStale(Group.ChatId);
            engine.Look();
            Close();
        }));

    [RelayCommand]
    private void Remove() => ask(new QuestionModel($"Убрать группу «{Title}» из программы?",
        "Сама группа, её файлы в Telegram и папка на компьютере останутся. Программа просто перестанет загружать файлы из этой папки.", "Убрать",
        async () =>
        {
            await engine.Librarian.RemoveGroup(Group.ChatId);
            engine.Look();
            Close();
        }, dangerous: true));
}
