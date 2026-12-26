using TopicShelf.Fakes;
using TopicShelf.Files;
using TopicShelf.Ui;
using TopicShelf.Work;

namespace TopicShelf.Tests;

/// <summary>Главное окно без самого окна: что в списках, в ленте и на кнопках.</summary>
public sealed class ShellTests : LabTests
{
    private readonly List<DialogModel> asked = [];

    private ShellModel Open() => new(lab.Engine, new Themes(lab.Engine.Options, () => false), new FastTime(1), asked.Add);

    private static async Task See(ShellModel shell, Func<bool> ready, string what) => await Lab.Until(() =>
    {
        shell.Refresh();
        return ready();
    }, what);

    private static CategoryItem Row(ShellModel shell, string name) => shell.Categories.Single(row => row.Name == name);

    [Fact]
    public async Task Categories_look_like_chats_with_the_last_file_and_ticks()
    {
        await lab.StartWithGroup("Животные", "Лисы", "Коты");
        lab.Put(@"Животные\Лисы\лиса.mp4", "лиса");
        var shell = Open();
        await See(shell, () => Row(shell, "Лисы").Ticks == 2, "две галочки у загруженного файла");
        Assert.Equal(["General", "Коты", "Лисы"], shell.Categories.Select(row => row.Name));
        Assert.Equal(("лиса.mp4", "", "1 файл в Telegram"), (Row(shell, "Лисы").Preview, Row(shell, "Лисы").Badge, Row(shell, "Лисы").About));
        Assert.Equal("Пусто", Row(shell, "Коты").Preview);
        Assert.Equal("закрытая, только вы", shell.Group!.About);
    }

    [Fact]
    public async Task A_message_stays_the_same_from_the_queue_to_the_double_tick()
    {
        lab.Server.FateOf = _ => new Fate.StopAt(3);
        await lab.StartWithGroup("Животные", "Лисы");
        var shell = Open();
        shell.Category = Row(shell, "Лисы");
        Assert.Contains("Лисы", shell.Chat.Empty);
        var path = lab.Put(@"Животные\Лисы\лиса.txt", "лиса и лисята");
        await See(shell, () => shell.Chat.Items.OfType<FileBubble>().Any(bubble => bubble.IsSending && bubble.Fraction > 0), "сообщение загружается");
        var bubble = shell.Chat.Items.OfType<FileBubble>().Single();
        Assert.True(Row(shell, "Лисы").IsActive);
        Assert.Contains("%", Row(shell, "Лисы").Preview);
        Assert.Equal(("Загружаю в Telegram", StatusAction.Pause), (shell.Status.Title, shell.Status.Action));

        shell.Status.ActCommand.Execute(null);
        await See(shell, () => shell.Status.Action == StatusAction.Resume && bubble.IsWaiting, "пауза видна в ленте");
        lab.Server.FateOf = _ => new Fate.Arrive();
        shell.Status.ActCommand.Execute(null);
        await See(shell, () => shell.Chat.Items.OfType<FileBubble>().SingleOrDefault() is { IsDone: true }, "две галочки");
        Assert.Same(bubble, shell.Chat.Items.OfType<FileBubble>().Single());
        Assert.False(File.Exists(path));
        Assert.IsType<ServiceNote>(shell.Chat.Items[0]);
        Assert.False(shell.Status.IsShown);
    }

    [Fact]
    public async Task A_duplicate_is_told_about_by_a_message_with_buttons()
    {
        var group = await lab.StartWithGroup("Животные", "Лисы");
        lab.Put(@"Животные\Лисы\лиса.txt", "лиса");
        await Lab.Until(() => group.Messages.Count == 1, "первая загрузка");
        var again = lab.Put(@"Животные\Лисы\ещё лиса.txt", "лиса");
        var shell = Open();
        shell.Category = Row(shell, "Лисы");
        await See(shell, () => shell.Chat.Items.OfType<NoticeBubble>().Any(), "сообщение о повторе");
        var notice = shell.Chat.Items.OfType<NoticeBubble>().Single();
        Assert.True(notice is { CanEraseTwins: true, CanSendAgain: true, CanShow: true, CanApprove: false });
        Assert.True(Row(shell, "Лисы").IsTrouble);
        Assert.Equal("!", shell.Group!.Badge);

        FileBubble? shown = null;
        shell.Chat.Revealed += bubble => shown = bubble;
        shell.Chat.ShowTwinCommand.Execute(notice);
        Assert.Equal("лиса.txt", shown?.Name);
        await shell.Chat.EraseTwinsCommand.ExecuteAsync(notice);
        Assert.False(File.Exists(again));
        await See(shell, () => !shell.Chat.Items.OfType<NoticeBubble>().Any() && !Row(shell, "Лисы").IsTrouble, "беда улажена");
    }

    [Fact]
    public async Task Search_finds_categories_and_uploaded_files_and_opens_them()
    {
        await lab.StartWithGroup("Животные", "Лисы", "Коты");
        lab.Put(@"Животные\Лисы\рыжая лиса.txt", "лиса");
        lab.Put(@"Животные\Коты\рыжий кот.txt", "кот");
        var shell = Open();
        await See(shell, () => Row(shell, "Лисы").Ticks == 2 && Row(shell, "Коты").Ticks == 2, "оба файла загружены");
        shell.Category = Row(shell, "Коты");
        shell.Search = "рыж";
        Assert.Equal(2, shell.Found.Count);
        Assert.Empty(shell.Categories);
        Assert.Equal("Коты", shell.Category!.Name);
        shell.Search = "лис";
        Assert.Equal(["Лисы"], shell.Categories.Select(row => row.Name));

        FileBubble? shown = null;
        shell.Chat.Revealed += bubble => shown = bubble;
        shell.OpenFoundCommand.Execute(shell.Found.Single());
        Assert.Equal(("", "Лисы", "рыжая лиса.txt", true), (shell.Search, shell.Category!.Name, shown!.Name, shown.IsFound));
    }

    [Fact]
    public async Task Folders_with_troubles_have_their_own_rows_and_offers()
    {
        var group = await lab.StartWithGroup("Животные", "Лисы", "Коты");
        Directory.CreateDirectory(Path.Combine(lab.Root, @"Животные\Новая папка"));
        Directory.CreateDirectory(Path.Combine(lab.Root, "Еноты"));
        lab.Put("мимо.txt", "мимо");
        Directory.Delete(Path.Combine(lab.Root, @"Животные\Коты"));
        group.Topics.RemoveAll(topic => topic.Name == "Лисы");
        lab.Td.Announce(group);
        var shell = Open();
        await See(shell, () => shell.Categories.Count == 6 && Row(shell, "Коты").State == CategoryState.Hidden && Row(shell, "Лисы").State == CategoryState.Gone, "все строки на местах");

        string Offer(string name)
        {
            shell.Category = Row(shell, name);
            Assert.False(shell.CanAttach);
            Assert.NotEqual("", shell.Chat.Empty);
            return shell.ComposeOffer;
        }
        Assert.Equal("Открыть папку", Offer("Новая папка"));
        Assert.Equal("Создать папку", Offer("Коты"));
        Assert.Equal("Создать категорию заново", Offer("Лисы"));
        Assert.Equal("Открыть главную папку", Offer("Файлы мимо групп"));
        Assert.Equal("Сделать категорией", Offer("Еноты"));

        shell.ComposeCommand.Execute(null);
        await Assert.IsType<QuestionModel>(Assert.Single(asked)).AgreeCommand.ExecuteAsync(null);
        Assert.Contains(group.Topics, topic => topic.Name == "Еноты");
        Assert.True(Directory.Exists(Path.Combine(lab.Root, @"Животные\Еноты")));
        Assert.Equal(("Еноты", CategoryState.Ready, true), (shell.Category!.Name, shell.Category.State, shell.CanAttach));
    }

    [Fact]
    public async Task Old_files_wait_until_the_user_agrees()
    {
        var old = lab.Put(@"Животные\Лисы\старая.txt", "лиса");
        lab.Put(@"Животные\Коты\старый.txt", "кот");
        await lab.StartWithGroup("Животные", "Лисы", "Коты");
        var shell = Open();
        shell.Category = Row(shell, "General");
        await See(shell, () => shell.Chat.Items.OfType<NoticeBubble>().Any(), "вопрос о старых файлах");
        var notice = shell.Chat.Items.OfType<NoticeBubble>().Single();
        Assert.Contains("2 файла", notice.Title);
        await Task.Delay(300);
        Assert.True(File.Exists(old));
        shell.Chat.ApproveCommand.Execute(notice);
        await Assert.IsType<QuestionModel>(Assert.Single(asked)).AgreeCommand.ExecuteAsync(null);
        await Lab.Until(() => !File.Exists(old), "после согласия файлы загружены");
    }

    [Fact]
    public async Task Dropped_files_go_to_the_open_category()
    {
        var group = await lab.StartWithGroup("Животные", "Лисы", "Коты");
        using var outside = new TempFolder();
        var fox = outside.File("лиса.txt", "лиса");
        var shell = Open();
        shell.Category = Row(shell, "Лисы");
        shell.Accept([fox]);
        var box = Assert.IsType<SendFilesModel>(Assert.Single(asked));
        Assert.Equal("Отправить 1 файл в «Лисы»", box.Title);
        await box.SendCommand.ExecuteAsync(null);
        await Lab.Until(() => group.Messages.Count == 1, "файл в группе");
        Assert.Equal(Topic(group, "Лисы").Id, group.Messages[0].TopicId);
        await lab.Settle();
        Assert.Equal("лиса", File.ReadAllText(fox));
        Assert.Empty(Directory.GetFiles(lab.Root, "*", SearchOption.AllDirectories));
    }
}

public sealed class IntakeTests : IDisposable
{
    private readonly TempFolder temp = new();
    private long progress;

    private string Category => Directory.CreateDirectory(temp["Лисы"]).FullName;

    private void Place(bool move, params string[] paths) => Intake.Place(paths, Category, move, done => progress = done, default);

    private string[] Inside() => [.. Directory.GetFiles(Category, "*", SearchOption.AllDirectories).Select(path => Path.GetRelativePath(Category, path)).Order(NaturalOrder.Instance)];

    [Fact]
    public void Copies_leave_the_originals_alone()
    {
        var fox = temp.File(@"Видео\лиса.mp4", "лиса");
        Place(move: false, fox);
        Assert.Equal(["лиса.mp4"], Inside());
        Assert.Equal("лиса", File.ReadAllText(Path.Combine(Category, "лиса.mp4")));
        Assert.Equal(new FileInfo(fox).Length, progress);

        // Программа сотрёт загруженный файл, а исходный обязан остаться.
        var placed = Path.Combine(Category, "лиса.mp4");
        FileStamp stamp;
        using (var guard = FileGuard.TryOpen(placed)!) stamp = guard.Stamp;
        Assert.Equal(EraseResult.Done, Eraser.Erase(placed, stamp, toBin: false));
        Assert.Equal("лиса", File.ReadAllText(fox));
    }

    [Fact]
    public void Moving_takes_the_original_away()
    {
        var fox = temp.File(@"Видео\лиса.mp4", "лиса");
        Place(move: true, fox);
        Assert.Equal(["лиса.mp4"], Inside());
        Assert.False(File.Exists(fox));
    }

    [Fact]
    public void A_whole_folder_becomes_an_inner_one()
    {
        temp.File(@"Зима\лиса.mp4");
        temp.File(@"Зима\Январь\лиса.mp4");
        temp.File(@"Зима\Thumbs.db");
        Assert.Equal(2, Intake.Measure([temp["Зима"]]).Files);
        Place(move: false, temp["Зима"]);
        Assert.Equal(new HashSet<string> { @"Зима\лиса.mp4", @"Зима\Январь\лиса.mp4" }, Inside().ToHashSet());
    }

    [Fact]
    public void Nothing_is_overwritten()
    {
        File.WriteAllText(Path.Combine(Category, "лиса.mp4"), "прежняя");
        Place(move: false, temp.File(@"Видео\лиса.mp4", "новая"));
        Assert.Equal(["лиса (2).mp4", "лиса.mp4"], Inside().Order(StringComparer.Ordinal));
        Assert.Equal("прежняя", File.ReadAllText(Path.Combine(Category, "лиса.mp4")));
        // Файл, который уже лежит в этой папке, перекладывать некуда.
        Place(move: true, Path.Combine(Category, "лиса.mp4"));
        Assert.Equal(2, Inside().Length);
    }

    public void Dispose() => temp.Dispose();
}

public sealed class ThumbsTests : IDisposable
{
    private readonly TempFolder temp = new();

    [Fact]
    public void Keeps_and_forgets_small_pictures()
    {
        var picture = temp["cover.jpg"];
        var encoder = new System.Windows.Media.Imaging.JpegBitmapEncoder();
        encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(new System.Windows.Media.Imaging.WriteableBitmap(320, 200, 96, 96, System.Windows.Media.PixelFormats.Bgr24, null)));
        using (var file = File.Create(picture)) encoder.Save(file);

        var thumbs = new Thumbs(temp["thumbs"]);
        Assert.Null(thumbs.Load("1"));
        thumbs.Keep("1", picture);
        Assert.Equal(320, thumbs.Load("1")!.PixelWidth);
        Assert.Equal(76, thumbs.Load("1", width: 76)!.PixelWidth);
        thumbs.Forget("1");
        Assert.Null(thumbs.Load("1"));
        thumbs.Keep("2", temp["нет такой"]);
        File.WriteAllText(temp[@"thumbs\3.jpg"], "испорчена");
        Assert.Null(thumbs.Load("3"));
    }

    public void Dispose() => temp.Dispose();
}
