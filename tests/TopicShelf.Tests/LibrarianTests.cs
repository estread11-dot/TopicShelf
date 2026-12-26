using TopicShelf.Fakes;
using TopicShelf.Files;
using TopicShelf.Storage;
using TopicShelf.Telegram;
using TopicShelf.Work;

namespace TopicShelf.Tests;

public sealed class LibrarianTests : IDisposable
{
    private readonly TempFolder temp = new();
    private readonly HandTime time = new();
    private readonly FakeServer server;
    private readonly FakeTdlib td;
    private readonly Groups groups;
    private readonly OptionsStore options;
    private readonly Ledger ledger;
    private Librarian librarian;

    public LibrarianTests()
    {
        server = new FakeServer(time) { SignedIn = true };
        td = new FakeTdlib(server, new OfficialScheme());
        var client = new TdClient(td);
        groups = new Groups(client);
        client.Open();
        options = new OptionsStore(temp["settings.json"]);
        options.Update(known => known with { Root = Directory.CreateDirectory(temp["Папка"]).FullName });
        ledger = new Ledger(temp["ledger.jsonl"], time);
        librarian = new Librarian(options, groups, ledger, time);
    }

    private string At(params string[] parts) => Path.Combine([options.Current.Root, .. parts]);

    private string[] Folders(string group) => [.. Directory.GetDirectories(At(group)).Select(path => Path.GetFileName(path)!).Order()];

    private async Task<FakeGroup> Connect(FakeGroup group)
    {
        await librarian.AddGroup((await groups.Find(group.ChatId))!);
        return group;
    }

    private GroupLink Link => options.Current.Groups.Single();

    private TopicLink Topic(string folder) => Link.Topics.Single(topic => topic.Folder == folder);

    /// <summary>Папки разобраны, а новым дали время получить имя.</summary>
    private async Task Tidy(bool wait = true)
    {
        await librarian.Tidy();
        if (!wait) return;
        time.Pass(Librarian.NamingTime);
        await librarian.Tidy();
    }

    private async Task RefreshAndTidy(FakeGroup group)
    {
        librarian.MarkStale(group.ChatId);
        await Tidy();
    }

    private FolderIssue IssueOf(string folder) => librarian.StateOf(Link.ChatId).Issues.GetValueOrDefault(folder);

    [Fact]
    public async Task Every_category_of_a_connected_group_gets_a_folder()
    {
        var group = server.AddGroup("Животные Ивана", "Коты", "Собаки", "Фото: лисы?");
        group.Status = "chatMemberStatusMember";
        await Connect(group);
        Assert.Equal(["Коты", "Собаки", "Фото - лисы"], Folders("Животные Ивана"));
        Assert.Equal(group.Topics[3].Id, Topic("Фото - лисы").TopicId);
        // Общая категория — это сама папка группы.
        Assert.Equal(1, Topic("").TopicId);
    }

    [Fact]
    public async Task A_new_folder_becomes_a_category_after_it_gets_a_name()
    {
        var group = await Connect(server.AddGroup("Животные"));
        Directory.CreateDirectory(At("Животные", "Новая папка"));
        await Tidy();
        Assert.Equal(FolderIssue.Unnamed, IssueOf("Новая папка"));
        Assert.Single(group.Topics);

        Directory.Move(At("Животные", "Новая папка"), At("Животные", "Лисы"));
        await Tidy(wait: false);
        Assert.Equal(FolderIssue.Pending, IssueOf("Лисы"));
        await Tidy();
        Assert.Equal(["General", "Лисы"], group.Topics.Select(topic => topic.Name));
        Assert.Equal(group.Topics[1].Id, Topic("Лисы").TopicId);
        await Tidy();
        Assert.Equal(2, group.Topics.Count);
    }

    [Fact]
    public async Task A_category_created_in_telegram_gets_a_folder_and_a_ready_folder_is_reused()
    {
        var group = await Connect(server.AddGroup("Животные"));
        Directory.CreateDirectory(At("Животные", "волки"));
        await librarian.Tidy();
        server.AddTopic(group, "Лисы");
        server.AddTopic(group, "Волки");
        await RefreshAndTidy(group);
        Assert.Equal(["волки", "Лисы"], Folders("Животные"));
        Assert.Equal(3, group.Topics.Count);
    }

    [Fact]
    public async Task Renaming_a_folder_renames_the_category_instead_of_creating_another()
    {
        var group = await Connect(server.AddGroup("Животные", "Коты", "Собаки"));
        var id = Topic("Коты").TopicId;
        Directory.Move(At("Животные", "Коты"), At("Животные", "Кошки"));
        await Tidy();
        Assert.Equal(id, Topic("Кошки").TopicId);
        Assert.Equal(["General", "Кошки", "Собаки"], group.Topics.Select(topic => topic.Name));
        Assert.Equal(["Кошки", "Собаки"], Folders("Животные"));
    }

    [Fact]
    public async Task In_someone_elses_group_a_renamed_folder_just_stays_linked()
    {
        var group = server.AddGroup("Чужая", "Коты");
        group.Status = "chatMemberStatusMember";
        await Connect(group);
        Directory.Move(At("Чужая", "Коты"), At("Чужая", "Мои коты"));
        await Tidy();
        Assert.Equal(group.Topics[1].Id, Topic("Мои коты").TopicId);
        Assert.Equal("Коты", group.Topics[1].Name);
        Assert.Equal(["Мои коты"], Folders("Чужая"));
    }

    [Fact]
    public async Task Swapped_folders_are_told_apart_by_their_names()
    {
        // Папки поменяли названиями: теперь «Коты» — это бывшие «Собаки». Файлы идут туда, как написано на папке.
        var group = await Connect(server.AddGroup("Животные", "Коты", "Собаки"));
        Directory.Move(At("Животные", "Коты"), At("Животные", "x"));
        Directory.Move(At("Животные", "Собаки"), At("Животные", "Коты"));
        Directory.Move(At("Животные", "x"), At("Животные", "Собаки"));
        await Tidy();
        Assert.Equal(group.Topics[1].Id, Topic("Коты").TopicId);
        Assert.Equal(["General", "Коты", "Собаки"], group.Topics.Select(topic => topic.Name));
    }

    [Fact]
    public async Task A_deleted_folder_does_not_come_back_by_itself()
    {
        var group = await Connect(server.AddGroup("Животные", "Коты", "Собаки"));
        Directory.Delete(At("Животные", "Коты"));
        await RefreshAndTidy(group);
        Assert.Equal(["Собаки"], Folders("Животные"));
        Assert.True(Topic("Коты").Hidden);

        await librarian.RestoreFolder(group.ChatId, Topic("Коты").TopicId);
        Assert.Equal(["Коты", "Собаки"], Folders("Животные"));
        Assert.False(Topic("Коты").Hidden);

        // Папку можно вернуть и просто в Проводнике.
        Directory.Delete(At("Животные", "Коты"));
        await Tidy();
        Directory.CreateDirectory(At("Животные", "Коты"));
        await Tidy();
        Assert.False(Topic("Коты").Hidden);
        Assert.Equal(3, group.Topics.Count);
    }

    [Fact]
    public async Task A_category_deleted_in_telegram_is_not_resurrected()
    {
        var group = await Connect(server.AddGroup("Животные", "Коты"));
        File.WriteAllText(At("Животные", "Коты", "кот.txt"), "кот");
        group.Topics.RemoveAt(1);
        await RefreshAndTidy(group);
        Assert.Single(group.Topics);
        Assert.True(Topic("Коты").Gone);
        Assert.Equal(FolderIssue.TopicGone, librarian.Scan().Single().Issue);

        await librarian.CreateTopicFor(group.ChatId, "Коты");
        await Tidy();
        Assert.Equal(["General", "Коты"], group.Topics.Select(topic => topic.Name));
        Assert.Equal((FolderIssue.None, group.Topics[1].Id), (librarian.Scan().Single().Issue, librarian.Scan().Single().Shelf!.TopicId));
        Assert.Single(Link.Topics, topic => topic.Folder == "Коты");
    }

    [Fact]
    public async Task A_folder_finds_a_category_recreated_with_the_same_name()
    {
        var group = await Connect(server.AddGroup("Животные", "Коты"));
        group.Topics.RemoveAt(1);
        await RefreshAndTidy(group);
        var again = server.AddTopic(group, "Коты");
        await RefreshAndTidy(group);
        Assert.Equal((again.Id, false), (Topic("Коты").TopicId, Topic("Коты").Gone));
        Assert.Equal(["Коты"], Folders("Животные"));
    }

    [Fact]
    public async Task In_someone_elses_group_categories_are_created_only_with_consent()
    {
        var group = server.AddGroup("Чужая", "Коты");
        group.Status = "chatMemberStatusMember";
        await Connect(group);
        Directory.CreateDirectory(At("Чужая", "Лисы"));
        await Tidy();
        Assert.Equal(FolderIssue.NoRight, IssueOf("Лисы"));

        group.Permissions.Add("can_create_topics");
        await RefreshAndTidy(group);
        Assert.Equal(FolderIssue.NeedsConsent, IssueOf("Лисы"));
        Assert.Equal(2, group.Topics.Count);

        await librarian.CreateTopicFor(group.ChatId, "Лисы");
        Assert.Equal(["General", "Коты", "Лисы"], group.Topics.Select(topic => topic.Name));
        Assert.Equal(FolderIssue.None, IssueOf("Лисы"));
    }

    [Fact]
    public async Task Closed_categories_of_someone_elses_group_are_respected()
    {
        var group = server.AddGroup("Чужая", "Правила", "Коты");
        group.Status = "chatMemberStatusMember";
        group.Topics[1].Closed = true;
        await Connect(group);
        Assert.Equal(["Коты"], Folders("Чужая"));

        File.WriteAllText(At("Чужая", "Коты", "кот.txt"), "кот");
        group.Topics[2].Closed = true;
        await RefreshAndTidy(group);
        Assert.Equal(FolderIssue.TopicClosed, librarian.Scan().Single().Issue);
        group.Topics[2].Closed = false;
        await RefreshAndTidy(group);
        Assert.Equal(FolderIssue.None, librarian.Scan().Single().Issue);
    }

    [Fact]
    public async Task Files_that_were_already_in_the_folder_wait_for_approval()
    {
        Directory.CreateDirectory(At("Животные", "Коты"));
        File.WriteAllText(At("Животные", "Коты", "кот.txt"), "кот");
        var group = await Connect(server.AddGroup("Животные", "Коты"));
        Assert.Equal(FolderIssue.NotApproved, librarian.Scan().Single().Issue);
        librarian.Approve(group.ChatId);
        Assert.Equal(FolderIssue.None, librarian.Scan().Single().Issue);
    }

    [Fact]
    public async Task Scan_knows_the_shelf_of_every_file()
    {
        var group = await Connect(server.AddGroup("Животные", "Лисы"));
        Directory.CreateDirectory(At("Животные", "Лисы", "Зима", "Январь"));
        foreach (var name in (string[])["общий.txt", @"Лисы\лиса 10.txt", @"Лисы\лиса 2.txt", @"Лисы\Зима\Январь\лиса.txt"]) File.WriteAllText(At("Животные", name), name);
        File.WriteAllText(At("мимо.txt"), "мимо");
        Directory.CreateDirectory(At("Сама по себе"));

        var found = librarian.Scan();
        Assert.Equal(["общий.txt", @"Зима\Январь\лиса.txt", "лиса 2.txt", "лиса 10.txt"], found.Select(item => Path.Combine(item.Inner, Path.GetFileName(item.File.Path))));
        Assert.Equal([1, group.Topics[1].Id, group.Topics[1].Id, group.Topics[1].Id], found.Select(item => item.Shelf!.TopicId));
        Assert.Equal(["Сама по себе", "мимо.txt"], librarian.Strays());
    }

    [Fact]
    public async Task A_group_without_categories_takes_everything_into_the_common_feed()
    {
        var group = server.AddGroup("Канал");
        group.Forum = false;
        await Connect(group);
        Directory.CreateDirectory(At("Канал", "Лисы"));
        File.WriteAllText(At("Канал", "Лисы", "лиса.txt"), "лиса");
        await Tidy();
        Assert.Equal((0, FolderIssue.None, "Лисы"), (librarian.Scan().Single().Shelf!.TopicId, librarian.Scan().Single().Issue, librarian.Scan().Single().Inner));

        // Владелец включил категории: папки сами становятся ими.
        group.Forum = true;
        await RefreshAndTidy(group);
        Assert.Equal(group.Topics.Single(topic => topic.Name == "Лисы").Id, librarian.Scan().Single().Shelf!.TopicId);
    }

    [Fact]
    public async Task Follows_a_small_group_when_it_becomes_a_big_one()
    {
        var group = server.AddGroup("Семья");
        (group.Basic, group.Forum) = (true, false);
        await Connect(group);
        ledger.Begin(new Delivery { Id = "1", ChatId = group.ChatId, TopicId = 0, Path = "a", Hash = "h", Kind = ParcelKind.Document, Stamp = default });
        ledger.Sent("1", 5);
        var upgraded = await groups.EnableTopics(group.ChatId);
        await RefreshAndTidy(group);
        Assert.Equal((upgraded.Id, true), (Link.ChatId, Link.HasTopics));
        Assert.Equal(upgraded.Id, ledger.All.Single().ChatId);
    }

    [Fact]
    public async Task Two_groups_with_the_same_name_get_different_folders()
    {
        await Connect(server.AddGroup("Животные", "Коты"));
        await Connect(server.AddGroup("Животные", "Лисы"));
        Assert.Equal(["Животные", "Животные (2)"], options.Current.Groups.Select(group => group.Folder));
        Assert.Equal(["Лисы"], Folders("Животные (2)"));
    }

    [Fact]
    public async Task Two_categories_with_the_same_name_get_different_folders()
    {
        var group = await Connect(server.AddGroup("Животные", "Лисы", "лисы"));
        Assert.Equal(["Лисы", "лисы (2)"], Folders("Животные"));
        await RefreshAndTidy(group);
        Assert.Equal(["Лисы", "лисы (2)"], Folders("Животные"));
        Assert.Equal(3, group.Topics.Count);
    }

    [Fact]
    public async Task Finds_a_renamed_group_folder_and_reports_a_deleted_one()
    {
        var group = await Connect(server.AddGroup("Животные", "Коты"));
        Directory.Move(At("Животные"), At("Звери"));
        await Tidy();
        Assert.Equal("Звери", Link.Folder);
        Assert.Equal(2, group.Topics.Count);

        Directory.Delete(At("Звери"), recursive: true);
        await Tidy();
        Assert.True(librarian.StateOf(group.ChatId).FolderMissing);
        Assert.False(Directory.Exists(At("Звери")));
        await librarian.RestoreGroupFolder(group.ChatId);
        Assert.Equal(["Коты"], Folders("Звери"));
        Assert.False(librarian.StateOf(group.ChatId).FolderMissing);
    }

    [Fact]
    public async Task A_disconnected_disk_is_not_mistaken_for_deleted_folders()
    {
        var group = await Connect(server.AddGroup("Животные", "Коты"));
        Directory.Move(temp["Папка"], temp["Диск отключили"]);
        await RefreshAndTidy(group);
        Assert.False(Topic("Коты").Hidden);
        Assert.False(Directory.Exists(temp["Папка"]));
        Directory.Move(temp["Диск отключили"], temp["Папка"]);
        await Tidy();
        Assert.False(Topic("Коты").Hidden);
    }

    [Fact]
    public async Task Moving_the_main_folder_recreates_the_folders_there()
    {
        await Connect(server.AddGroup("Животные", "Коты"));
        File.WriteAllText(At("Животные", "Коты", "кот.txt"), "кот");
        var old = options.Current.Root;
        await librarian.MoveRoot(temp["Новое место"]);
        Assert.Equal(["Коты"], Folders("Животные"));
        Assert.Empty(librarian.Scan());
        Assert.True(File.Exists(Path.Combine(old, "Животные", "Коты", "кот.txt")));
        await Tidy();
        Assert.False(Topic("Коты").Hidden);
    }

    [Fact]
    public async Task Adding_a_category_makes_both_a_topic_and_a_folder()
    {
        var group = await Connect(server.AddGroup("Животные"));
        await librarian.AddCategory(group.ChatId, "  Лисы  ");
        await librarian.AddCategory(group.ChatId, "лисы");
        await librarian.AddCategory(group.ChatId, "Что? Где?");
        Assert.Equal(["General", "Лисы", "Что? Где?"], group.Topics.Select(topic => topic.Name));
        Assert.Equal(["Лисы", "Что Где"], Folders("Животные"));
        await Tidy();
        Assert.Equal(3, group.Topics.Count);
        Assert.Equal(["Лисы", "Что Где"], Folders("Животные"));
    }

    [Fact]
    public async Task Leaving_a_group_stops_its_files()
    {
        var group = await Connect(server.AddGroup("Чужая", "Коты"));
        File.WriteAllText(At("Чужая", "Коты", "кот.txt"), "кот");
        group.Status = "chatMemberStatusLeft";
        await RefreshAndTidy(group);
        Assert.Equal(FolderIssue.GroupGone, librarian.Scan().Single().Issue);
        Assert.False(librarian.StateOf(group.ChatId).Accepts);
        server.Groups.Clear();
        await RefreshAndTidy(group);
        Assert.True(librarian.StateOf(group.ChatId).Gone);
        Assert.Equal(FolderIssue.GroupGone, librarian.Scan().Single().Issue);
    }

    [Fact]
    public async Task Links_survive_restart()
    {
        var group = await Connect(server.AddGroup("Животные", "Коты"));
        Directory.Move(At("Животные", "Коты"), At("Животные", "Кошки"));
        librarian = new Librarian(options, groups, ledger, time);
        await Tidy();
        Assert.Equal(2, group.Topics.Count);
        Assert.Equal(group.Topics[1].Id, Topic("Кошки").TopicId);
    }

    public void Dispose()
    {
        ledger.Dispose();
        temp.Dispose();
        Assert.Null(td.Mismatch);
    }
}
