using System.Collections.ObjectModel;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using TopicShelf.Files;
using TopicShelf.Papers;
using TopicShelf.Storage;
using TopicShelf.Telegram;
using TopicShelf.Work;

namespace TopicShelf.Ui;

/// <summary>По чему узнаём строку в списке: группа, номер категории и папка.</summary>
public readonly record struct CategoryKey(long ChatId, int TopicId, string Folder);

public enum CategoryState
{
    Ready,

    /// <summary>Папку удалили с компьютера.</summary>
    Hidden,

    /// <summary>Категорию удалили в Telegram.</summary>
    Gone,

    /// <summary>Владелец закрыл категорию.</summary>
    Closed,

    /// <summary>Папка есть, а категории нет.</summary>
    Issue,

    /// <summary>Папка лежит в главной папке рядом с группами.</summary>
    Stray,

    /// <summary>В главной папке лежат файлы сами по себе.</summary>
    StrayFiles,
}

/// <summary>Кружок группы в узкой полосе слева.</summary>
public sealed partial class GroupItem(long chatId) : ObservableObject
{
    [ObservableProperty] private string title = "";
    [ObservableProperty] private string initial = "";
    [ObservableProperty] private BitmapSource? photo;
    [ObservableProperty] private string about = "";
    [ObservableProperty] private string badge = "";
    [ObservableProperty] private bool isTrouble;

    public long ChatId { get; } = chatId;
    public Brush Circle { get; } = Glyphs.Circle(chatId);

    /// <summary>Так строку назовёт программа чтения с экрана.</summary>
    public override string ToString() => Title;
}

/// <summary>Строка категории в списке.</summary>
public sealed partial class CategoryItem(CategoryKey key) : ObservableObject
{
    [ObservableProperty] private string name = "";
    [ObservableProperty] private string letter = "";
    [ObservableProperty] private Brush brush = Brushes.Gray;
    [ObservableProperty] private string preview = "";
    [ObservableProperty] private bool isActive;
    [ObservableProperty] private string time = "";

    /// <summary>Галочки у последнего файла: одна — в Telegram, две — ещё и стёрт с компьютера.</summary>
    [ObservableProperty] private int ticks;

    [ObservableProperty] private string badge = "";
    [ObservableProperty] private bool isTrouble;
    [ObservableProperty] private CategoryState state;
    [ObservableProperty] private string about = "";

    public CategoryKey Key { get; } = key;
    public override string ToString() => Name;
    public string Path { get; set; } = "";
    public FolderIssue Issue { get; set; }
    public string EmptyText { get; set; } = "";

    /// <summary>Относится ли загруженный файл к этой категории.</summary>
    public bool Owns(Delivery item) => State is not (CategoryState.Issue or CategoryState.Stray or CategoryState.StrayFiles)
        && item.ChatId == Key.ChatId && item.TopicId == Key.TopicId;

    public bool Owns(FileItem item) => item.Shelf is { } shelf
        ? shelf.ChatId == Key.ChatId && shelf.TopicId == Key.TopicId && State is not (CategoryState.Issue or CategoryState.Stray)
        : State == CategoryState.Issue && item.Path.StartsWith(Path + System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
}

/// <summary>Загруженный файл, найденный поиском.</summary>
public sealed record FoundFile(string DeliveryId, CategoryKey Place, string Name, string About, string Time, string Glyph, BitmapSource? Picture)
{
    public override string ToString() => Name;
}

/// <summary>Главное окно: группы, категории и лента. Устроено так же, как группа с темами в Telegram Desktop.</summary>
public sealed partial class ShellModel : ObservableObject
{
    private const int GeneralColor = 0x8D99A5;
    private const int DefaultColor = 0x6FB9F0;

    private readonly Engine engine;
    private readonly Themes themes;
    private readonly TimeProvider time;
    private readonly Action<DialogModel> ask;
    private (int Board, int Librarian, int Ledger, Options? Options, bool Dark, long Group) seen;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsSearching))] private string search = "";
    [ObservableProperty] private bool isDrawerOpen;
    [ObservableProperty] private PaperView? paper;
    [ObservableProperty] private bool canAddCategory;
    [ObservableProperty] private string listHint = "";

    [ObservableProperty] private string account = "";
    [ObservableProperty] private string accountAbout = "";
    [ObservableProperty] private string accountInitial = "";

    [ObservableProperty] private bool canAttach;
    [ObservableProperty] private string composeOffer = "";
    [ObservableProperty] private string composeText = "";

    public ShellModel(Engine engine, Themes themes, TimeProvider time, Action<DialogModel> ask)
    {
        (this.engine, this.themes, this.time, this.ask) = (engine, themes, time, ask);
        Chat = new ChatModel(engine, ask);
        Status = new StatusModel(engine);
        Refresh();
    }

    public ObservableCollection<GroupItem> Groups { get; } = [];
    public ObservableCollection<CategoryItem> Categories { get; } = [];
    public ObservableCollection<FoundFile> Found { get; } = [];
    public ChatModel Chat { get; }
    public StatusModel Status { get; }
    public string Version { get; } = $"Версия {AppInfo.Version}";
    public bool IsSearching => Search.Trim().Length > 0;

    /// <summary>Переключатель «Пауза загрузки».</summary>
    public bool IsPaused
    {
        get => engine.Options.Current.Paused;
        set
        {
            if (value) engine.Conveyor.Pause();
            else engine.Conveyor.Resume();
            Refresh();
        }
    }

    /// <summary>Переключатель «Ночной режим».</summary>
    public bool IsDark
    {
        get => themes.IsDark;
        set
        {
            engine.Options.Update(options => options with { Theme = value ? ThemeChoice.Dark : ThemeChoice.Light });
            Refresh();
        }
    }

    /// <summary>Выбранная группа.</summary>
    public GroupItem? Group
    {
        get;
        set
        {
            // Список на миг теряет выделение, когда меняются строки. Закрывать из-за этого ленту нельзя.
            if (value is null && Groups.Count > 0 || !SetProperty(ref field, value)) return;
            Refresh();
        }
    }

    /// <summary>Выбранная категория: её лента справа.</summary>
    public CategoryItem? Category
    {
        get;
        set
        {
            if (value is null && Categories.Count > 0 || !SetProperty(ref field, value)) return;
            Chat.Open(value);
            ShowCompose();
        }
    }

    partial void OnSearchChanged(string value)
    {
        seen = default;
        Refresh();
    }

    public void Refresh()
    {
        Status.Refresh();
        ShowAccount();
        Paper = engine.Papers.Current(IsDark);
        var options = engine.Options.Current;
        var now = (engine.Board.Version, engine.Librarian.Version, engine.Ledger.Version, options, IsDark, Group?.ChatId ?? 0);
        if (seen != now)
        {
            seen = now;
            ShowGroups(options);
            // Выбор группы мог смениться прямо сейчас, тогда этот метод уже отработал внутри себя.
            if (seen == now) ShowCategories(options);
            OnPropertyChanged(nameof(IsPaused));
            OnPropertyChanged(nameof(IsDark));
        }
        ShowActivity();
        Chat.Refresh();
    }

    private void ShowAccount()
    {
        var ready = engine.Account.State.Value as SignIn.Ready;
        Account = ready is null ? "Соединение…" : ready.Name.Length > 0 ? ready.Name : "Вход выполнен";
        AccountAbout = ready is null ? "" : ready.Premium ? "Premium: файлы до 4 ГБ" : "Файлы до 2 ГБ";
        AccountInitial = Pictures.Initial(ready?.Name ?? "");
    }

    private void ShowGroups(Options options)
    {
        var known = Groups.ToDictionary(item => item.ChatId);
        var items = engine.Board.Items.Values.Where(item => item.Shelf is not null).ToLookup(item => item.Shelf!.ChatId);
        Groups.Become([.. options.Groups.Select(link =>
        {
            var item = known.GetValueOrDefault(link.ChatId) ?? new GroupItem(link.ChatId);
            var state = engine.Librarian.StateOf(link.ChatId);
            if (item.Title != link.Title) (item.Title, item.Initial) = (link.Title, Pictures.Initial(link.Title));
            if (item.Photo is null && state.Info?.Photo is { Length: > 0 } photo) item.Photo = Pictures.FromBase64(photo);
            item.About = AboutGroup(state);
            var troubles = items[link.ChatId].Count(file => file.NeedsAttention);
            var waiting = items[link.ChatId].Count(file => !file.NeedsAttention);
            item.IsTrouble = troubles > 0 || state.FolderMissing || state.Gone;
            item.Badge = item.IsTrouble ? "!" : waiting > 0 ? Round(waiting) : "";
            return item;
        })]);
        if (Group is null || !Groups.Contains(Group)) Group = Groups.FirstOrDefault();
        OnPropertyChanged(nameof(Group));
    }

    public static string AboutGroup(GroupState state) => state switch
    {
        { Gone: true } => "группа недоступна",
        { FolderMissing: true } => "папку группы удалили",
        { Info: null } => "",
        { Info: { } info } => string.Join(", ", new[]
        {
            info.IsOpen ? "открытая" : "закрытая",
            info.IsChannel ? Words.Count(info.Members, "подписчик", "подписчика", "подписчиков") : info.Members == 1 ? "только вы" : Words.Members(info.Members),
        }),
    };

    private void ShowCategories(Options options)
    {
        var link = options.Groups.FirstOrDefault(item => item.ChatId == Group?.ChatId);
        var state = engine.Librarian.StateOf(link?.ChatId ?? 0);
        CanAddCategory = state is { Info: { HasTopics: true, CanCreateTopics: true }, FolderMissing: false };
        ListHint = link is null ? "Здесь появятся категории вашей группы. Чтобы добавить группу, нажмите «+» слева." : "";

        var known = Categories.Concat(Category is null ? [] : [Category]).DistinctBy(item => item.Key).ToDictionary(item => item.Key);
        var wanted = Search.Trim();
        var rows = (link is null ? [] : Rows(options, link, state)).Select(row =>
        {
            var item = known.GetValueOrDefault(row.Key) ?? new CategoryItem(row.Key);
            row.Fill(item);
            return item;
        }).Where(item => wanted.Length == 0 || item.Name.Contains(wanted, StringComparison.CurrentCultureIgnoreCase)).ToList();
        FillActivity(rows, engine.Ledger.All);
        var chosen = Category?.Key;
        Categories.Become(rows);
        ShowFound(wanted);
        if (wanted.Length > 0) return;
        Category = Categories.FirstOrDefault(item => item.Key == chosen)
            ?? Categories.FirstOrDefault(item => item.Badge.Length > 0)
            ?? Categories.FirstOrDefault(item => item.Key.Folder.Length > 0 && item.State == CategoryState.Ready)
            ?? Categories.FirstOrDefault();
        OnPropertyChanged(nameof(Category));
        ShowCompose();
    }

    private readonly record struct Row(CategoryKey Key, Action<CategoryItem> Fill);

    private IEnumerable<Row> Rows(Options options, GroupLink link, GroupState state)
    {
        var folder = Path.Combine(options.Root, link.Folder);
        foreach (var topic in link.Topics.OrderBy(topic => topic.Folder.Length > 0).ThenBy(topic => topic.Hidden || topic.Gone).ThenBy(topic => topic.Name, NaturalOrder.Instance))
        {
            var common = topic.Folder.Length == 0;
            var name = common && !link.HasTopics ? "Общая лента" : topic.Name;
            yield return new Row(new CategoryKey(link.ChatId, topic.TopicId, topic.Folder), item =>
            {
                item.Name = name;
                item.Letter = common ? "#" : Pictures.Initial(name);
                item.Brush = Glyphs.Solid(common ? GeneralColor : topic.Color == 0 ? DefaultColor : topic.Color);
                item.Path = common ? folder : Path.Combine(folder, topic.Folder);
                item.State = topic.Gone ? CategoryState.Gone : topic.Hidden ? CategoryState.Hidden : topic.Closed ? CategoryState.Closed : CategoryState.Ready;
                item.Issue = topic.Gone ? FolderIssue.TopicGone : FolderIssue.None;
                item.EmptyText = item.State switch
                {
                    CategoryState.Hidden => "Папку этой категории удалили с компьютера",
                    CategoryState.Gone => "Эту категорию удалили в Telegram",
                    CategoryState.Closed => "Владелец группы закрыл эту категорию",
                    _ when common => "Файлы, которые лежат прямо в папке группы, появятся здесь",
                    _ => $"Пока пусто. Положите файлы в папку «{topic.Folder}» или перетащите их сюда",
                };
            });
        }
        foreach (var (name, issue) in state.Issues.OrderBy(item => item.Key, NaturalOrder.Instance))
        {
            yield return new Row(new CategoryKey(link.ChatId, -1, name), item =>
            {
                (item.Name, item.Letter, item.Brush, item.Path) = (name, "!", Glyphs.Solid(0xF0A93B), Path.Combine(folder, name));
                (item.State, item.Issue) = (CategoryState.Issue, issue);
                item.EmptyText = issue switch
                {
                    FolderIssue.Unnamed => "Дайте папке название, и программа создаст категорию с таким же",
                    FolderIssue.NeedsConsent => $"В группе «{link.Title}» нет категории «{name}». Если её создать, она появится у всех участников",
                    FolderIssue.NoRight => $"В группе «{link.Title}» нет категории «{name}», а создавать категории вам там не разрешено",
                    FolderIssue.Failed => "Telegram отказался создать эту категорию",
                    _ => "Создаю категорию…",
                };
            });
        }
        if (!CanAddCategory) yield break;
        var strays = engine.Librarian.Strays();
        foreach (var name in strays.Where(name => Directory.Exists(Path.Combine(options.Root, name))))
        {
            yield return new Row(new CategoryKey(0, -2, name), item =>
            {
                (item.Name, item.Letter, item.Brush, item.Path) = (name, "?", Glyphs.Solid(0xB4BEC6), Path.Combine(options.Root, name));
                item.State = CategoryState.Stray;
                item.EmptyText = $"Папка «{name}» лежит рядом с группами, поэтому программа её не трогает. Можно сделать её категорией группы «{link.Title}»";
            });
        }
        var files = strays.Where(name => File.Exists(Path.Combine(options.Root, name))).ToList();
        if (files.Count == 0) yield break;
        yield return new Row(new CategoryKey(0, -3, ""), item =>
        {
            (item.Name, item.Letter, item.Brush, item.Path) = ("Файлы мимо групп", "?", Glyphs.Solid(0xB4BEC6), options.Root);
            item.State = CategoryState.StrayFiles;
            item.EmptyText = $"В главной папке лежат {Words.Some(files)}. Программа загружает только то, что лежит в папках групп. Переложите файлы в папку категории";
        });
    }

    /// <summary>Последний файл, время, галочки и счётчики каждой строки.</summary>
    private void FillActivity(List<CategoryItem> rows, IReadOnlyList<Delivery> all)
    {
        var last = new Dictionary<(long, int), Delivery>();
        var counts = new Dictionary<(long, int), int>();
        foreach (var delivery in all)
        {
            if (!delivery.IsInGroup) continue;
            var place = (delivery.ChatId, delivery.TopicId);
            if (!last.TryGetValue(place, out var known) || known.SentAt <= delivery.SentAt) last[place] = delivery;
            counts[place] = counts.GetValueOrDefault(place) + 1;
        }
        var items = engine.Board.Items.Values.ToList();
        foreach (var row in rows)
        {
            var place = (row.Key.ChatId, row.Key.TopicId);
            var mine = items.Where(row.Owns).ToList();
            var troubles = mine.Count(item => item.NeedsAttention);
            var waiting = mine.Count - troubles;
            var delivery = last.GetValueOrDefault(place);
            row.IsTrouble = troubles > 0 || row is { State: CategoryState.Issue, Issue: not FolderIssue.Pending };
            row.Badge = row.IsTrouble ? troubles > 0 ? Round(troubles) : "!" : waiting > 0 ? Round(waiting) : "";
            row.Time = delivery is null ? "" : Words.Short(delivery.SentAt, time.GetUtcNow());
            row.Ticks = delivery is null || troubles > 0 || waiting > 0 ? 0 : delivery.State == DeliveryState.Finished ? 2 : 1;
            row.Preview = row.State switch
            {
                CategoryState.Hidden => "Папки нет на компьютере",
                CategoryState.Gone => "Удалена в Telegram",
                CategoryState.Closed => "Закрыта владельцем",
                CategoryState.Issue => row.Issue switch
                {
                    FolderIssue.Unnamed => "Дайте папке название",
                    FolderIssue.Pending => "Создаю категорию…",
                    _ => "Такой категории нет",
                },
                CategoryState.Stray => "Папка мимо групп",
                CategoryState.StrayFiles => "Программа их не трогает",
                _ when troubles > 0 => $"Нужна ваша помощь: {Words.Files(troubles)}",
                _ when waiting > 0 => $"{Words.Form(waiting, "Ждёт", "Ждут", "Ждут")} {Words.Files(waiting)}",
                _ => delivery?.Name ?? "Пусто",
            };
            var count = counts.GetValueOrDefault(place);
            row.About = string.Join(", ", new[]
            {
                count > 0 ? $"{Words.Files(count)} в Telegram" : null,
                waiting > 0 ? $"{Words.Files(waiting)} {Words.Form(waiting, "ждёт", "ждут", "ждут")}" : null,
            }.OfType<string>()) is { Length: > 0 } about ? about : row.Path;
        }
    }

    /// <summary>Строка категории, куда прямо сейчас идёт загрузка, подсвечена, как «печатает…» в Telegram.</summary>
    private void ShowActivity()
    {
        var view = engine.Conveyor.View;
        foreach (var row in Categories)
        {
            var active = view.Phase == Phase.Working && view.Item is { } item && row.Owns(item);
            if (active)
            {
                var percent = view.Item!.State == FileState.Sending && view.Item.Size > 0 ? $"{Math.Min(100, 100 * view.Done / view.Item.Size)} %, " : "";
                row.Preview = percent + view.Item.Name;
            }
            else if (row.IsActive) seen = default;
            row.IsActive = active;
        }
    }

    private void ShowFound(string wanted)
    {
        if (wanted.Length == 0)
        {
            Found.Clear();
            return;
        }
        Found.Become([.. engine.Ledger.All.Where(item => item.IsInGroup && item.Name.Contains(wanted, StringComparison.CurrentCultureIgnoreCase))
            .OrderByDescending(item => item.SentAt).Take(60)
            .Select(item => new FoundFile(item.Id, new CategoryKey(item.ChatId, item.TopicId, ""), item.Name,
                item.Category.Length > 0 ? $"{item.Category}, {item.Group}" : item.Group, Words.Short(item.SentAt, time.GetUtcNow()), Glyphs.Of(item.Path), engine.Thumbs.Load(item.Id, width: 76)))]);
    }

    private void ShowCompose()
    {
        (CanAttach, ComposeOffer, ComposeText) = Category switch
        {
            null => (false, "", ""),
            { State: CategoryState.Ready } => (true, "", ""),
            { State: CategoryState.Hidden } => (false, "Создать папку", ""),
            { State: CategoryState.Gone } => (false, "Создать категорию заново", ""),
            { State: CategoryState.Stray } => (false, "Сделать категорией", ""),
            { State: CategoryState.StrayFiles } => (false, "Открыть главную папку", ""),
            { State: CategoryState.Closed } => (false, "", "Отправлять файлы сюда нельзя"),
            { Issue: FolderIssue.Unnamed } => (false, "Открыть папку", ""),
            { Issue: FolderIssue.NeedsConsent or FolderIssue.Failed } => (false, "Создать категорию", ""),
            _ => (false, "", "Отправлять файлы сюда пока нельзя"),
        };
    }

    private static string Round(int count) => count > 999 ? $"{count / 1000}K" : count.ToString();

    [RelayCommand]
    private void OpenFound(FoundFile found)
    {
        Search = "";
        Group = Groups.FirstOrDefault(item => item.ChatId == found.Place.ChatId) ?? Group;
        if (Categories.FirstOrDefault(item => item.Key.ChatId == found.Place.ChatId && item.Key.TopicId == found.Place.TopicId) is not { } place) return;
        Category = place;
        Chat.Reveal(found.DeliveryId);
    }

    [RelayCommand]
    private void ToggleDrawer() => IsDrawerOpen = !IsDrawerOpen;

    [RelayCommand]
    private void OpenMainFolder()
    {
        IsDrawerOpen = false;
        Links.Folder(engine.Options.Current.Root);
    }

    [RelayCommand]
    private void OpenSettings()
    {
        IsDrawerOpen = false;
        ask(new OptionsModel(engine, themes, ask));
    }

    [RelayCommand]
    private void OpenGallery() => ask(new PaperGalleryModel(engine, themes, ask));

    [RelayCommand]
    private void AddGroup()
    {
        IsDrawerOpen = false;
        var picker = new GroupPickerModel(engine);
        picker.Added += info =>
        {
            picker.Close();
            Refresh();
            Group = Groups.FirstOrDefault(item => item.ChatId == info.Id) ?? Group;
            if (info is { Mine: true, HasTopics: true } && Categories.Count <= 1) NewCategory();
        };
        ask(picker);
        picker.Load().Watch("Список групп");
    }

    [RelayCommand]
    private void NewCategory()
    {
        IsDrawerOpen = false;
        if (Group is not { } group) return;
        ask(new NewCategoryModel(group.Title, async name =>
        {
            await engine.Librarian.AddCategory(group.ChatId, name);
            engine.Look();
            Refresh();
            Category = Categories.FirstOrDefault(item => FolderNames.Same(item.Name, name)) ?? Category;
        }));
    }

    [RelayCommand]
    private void ShowGroupInfo()
    {
        if (Group is { } group) ask(new GroupInfoModel(engine, group, ask));
    }

    [RelayCommand]
    private void OpenFolder()
    {
        if (Category is { } category) Links.Folder(Directory.Exists(category.Path) ? category.Path : engine.Options.Current.Root);
    }

    [RelayCommand]
    private void OpenInTelegram()
    {
        if (Category is { Key: { ChatId: < 0, TopicId: >= 0 } key }) Links.Group(key.ChatId, key.TopicId);
        else if (Group is { } group) Links.Group(group.ChatId, 0);
    }

    [RelayCommand]
    private void Attach()
    {
        if (Category is not { State: CategoryState.Ready } category) return;
        var dialog = new OpenFileDialog { Title = $"Какие файлы отправить в «{category.Name}»", Multiselect = true };
        if (dialog.ShowDialog() == true) Accept(dialog.FileNames);
    }

    /// <summary>Файлы перетащили в окно, вставили или выбрали скрепкой.</summary>
    public void Accept(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0 || Category is not { State: CategoryState.Ready } category) return;
        ask(new SendFilesModel(engine, paths, category.Name, category.Path));
    }

    /// <summary>Кнопка на месте строки ввода, когда отправлять в категорию нельзя.</summary>
    [RelayCommand]
    private void Compose()
    {
        if (Category is not { } category || Group is not { } group) return;
        switch (category.State)
        {
            case CategoryState.Hidden:
                With("Папка категории", () => engine.Librarian.RestoreFolder(category.Key.ChatId, category.Key.TopicId));
                break;
            case CategoryState.Gone:
                ask(new QuestionModel($"Создать категорию «{category.Key.Folder}» заново?", "В Telegram её удалили. Папка на компьютере и файлы в ней остались на месте.", "Создать", () => CreateTopic(category)));
                break;
            case CategoryState.Issue when category.Issue is FolderIssue.NeedsConsent or FolderIssue.Failed:
                ask(new QuestionModel($"Создать категорию «{category.Name}»?", "Её увидят все участники группы.", "Создать", () => CreateTopic(category)));
                break;
            case CategoryState.Stray:
                ask(new QuestionModel($"Сделать «{category.Name}» категорией?",
                    $"Папка переместится в группу «{group.Title}». Файлы из неё загрузятся в Telegram и сотрутся с компьютера.", "Сделать категорией", async () =>
                    {
                        await engine.Librarian.Adopt(category.Name, group.ChatId);
                        engine.Look();
                        Refresh();
                        Category = Categories.FirstOrDefault(item => item.Name == category.Name) ?? Category;
                    }));
                break;
            default:
                Links.Folder(category.Path);
                break;
        }
    }

    private async Task CreateTopic(CategoryItem category)
    {
        await engine.Librarian.CreateTopicFor(category.Key.ChatId, category.Key.Folder);
        engine.Look();
        Refresh();
        Category = Categories.FirstOrDefault(item => item.Key.Folder == category.Key.Folder) ?? Category;
    }

    private void With(string place, Func<Task> work)
    {
        async Task Run()
        {
            await work();
            engine.Look();
            Refresh();
        }
        Run().Watch(place);
    }
}
