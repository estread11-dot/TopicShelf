using System.Collections.Immutable;
using TopicShelf.Files;
using TopicShelf.Storage;
using TopicShelf.Telegram;

namespace TopicShelf.Work;

/// <summary>Что программа знает о группе прямо сейчас.</summary>
public sealed record GroupState
{
    /// <summary>Null, пока Telegram не ответил или если группа недоступна.</summary>
    public GroupInfo? Info { get; init; }

    /// <summary>Telegram ответил, что группы нет или пользователя в ней нет.</summary>
    public bool Gone { get; init; }

    /// <summary>Папку группы удалили или она на отключённом диске.</summary>
    public bool FolderMissing { get; init; }

    public ImmutableArray<TopicInfo> Topics { get; init; } = [];

    /// <summary>Папки, которым не нашлось категории: имя папки и причина.</summary>
    public ImmutableDictionary<string, FolderIssue> Issues { get; init; } =
        ImmutableDictionary.Create<string, FolderIssue>(StringComparer.OrdinalIgnoreCase);

    /// <summary>Чем Telegram объяснил последний отказ создать категорию.</summary>
    public TdError? Error { get; init; }

    public bool Accepts => Info is { Permit: not Permit.None };
}

/// <summary>
/// Следит, чтобы папки на компьютере и категории в Telegram соответствовали друг другу.
/// Папка держится за номер категории, поэтому переименования ничего не ломают и дублей не создают.
/// </summary>
public sealed class Librarian(OptionsStore options, IGroups groups, Ledger ledger, TimeProvider time)
{
    /// <summary>Столько ждём, пока новой папке дадут имя, и только потом создаём категорию.</summary>
    public static readonly TimeSpan NamingTime = TimeSpan.FromSeconds(10);

    private static readonly TimeSpan RefreshTime = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan RetryTime = TimeSpan.FromMinutes(5);

    /// <summary>Цвета значков категорий, которые разрешает Telegram.</summary>
    private static readonly int[] Colors = [0x6FB9F0, 0xFFD67E, 0x8EEE98, 0xFF93B2, 0xFB6F5F];

    private readonly SemaphoreSlim turn = new(1, 1);
    private readonly Dictionary<long, DateTimeOffset> refreshed = [];
    private readonly Dictionary<string, DateTimeOffset> firstSeen = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTimeOffset> refusedAt = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> consents = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock staleGate = new();
    private readonly HashSet<long> stale = [];
    private ImmutableDictionary<long, GroupState> states = ImmutableDictionary<long, GroupState>.Empty;
    private int version;

    /// <summary>Растёт с каждым изменением.</summary>
    public int Version => Volatile.Read(ref version);

    /// <summary>В группе изменились права или категории: то, что раньше не принималось, может пройти.</summary>
    public event Action<long>? RightsChanged;

    public GroupState StateOf(long chatId) => Volatile.Read(ref states).GetValueOrDefault(chatId) ?? new GroupState();

    /// <summary>О группе надо спросить Telegram заново.</summary>
    public void MarkStale(long chatId)
    {
        lock (staleGate) stale.Add(chatId);
    }

    /// <summary>Приводит папки и категории всех групп в соответствие.</summary>
    public Task Tidy() => InTurn(async () =>
    {
        foreach (var chatId in options.Current.Groups.Select(group => group.ChatId).ToList())
        {
            try
            {
                var current = await Refresh(chatId).ConfigureAwait(false);
                await Arrange(current).ConfigureAwait(false);
            }
            catch (TdError e) when (!Refusal.IsConnection(e))
            {
                // Одна упрямая группа не должна задерживать остальные.
                ErrorLog.Write("Группа", e);
            }
        }
    });

    /// <summary>Подключает группу: создаёт её папку, а в ней папки категорий.</summary>
    public Task AddGroup(GroupInfo info) => InTurn(async () =>
    {
        var current = options.Current;
        if (current.Groups.All(group => group.ChatId != info.Id))
        {
            var name = FolderNames.Free(FolderNames.ForFolder(info.Title), busy => current.Groups.Any(group => IsSameFolder(group.Folder, busy)));
            var folder = Path.Combine(current.Root, name);
            // Папка с таким именем могла быть и раньше. Чужие файлы без спроса не загружаем и не стираем.
            var hadFiles = Directory.Exists(folder) && !Scanner.IsEmpty(folder);
            Directory.CreateDirectory(folder);
            options.Update(known => known with
            {
                Groups = known.Groups.Add(new GroupLink
                {
                    ChatId = info.Id, Title = info.Title, Folder = name, FolderId = Native.FolderId(folder),
                    HasTopics = info.HasTopics, Approved = !hadFiles,
                }),
            });
        }
        Save(info.Id, state => state with { Info = info });
        MarkStale(info.Id);
        await Arrange(await Refresh(info.Id).ConfigureAwait(false)).ConfigureAwait(false);
    });

    /// <summary>Убирает группу из программы. Папка, файлы и сама группа остаются.</summary>
    public Task RemoveGroup(long chatId) => InTurn(() =>
    {
        options.Update(known => known with { Groups = known.Groups.RemoveAll(group => group.ChatId == chatId) });
        Save(chatId, _ => new GroupState());
        return Task.CompletedTask;
    });

    /// <summary>Создаёт категорию в Telegram и папку для неё.</summary>
    public Task AddCategory(long chatId, string name) => InTurn(async () =>
    {
        if (Link(chatId) is not { } group) return;
        name = name.Trim();
        if (group.Topics.FirstOrDefault(topic => topic.Folder.Length > 0 && !topic.Gone && FolderNames.Same(topic.Name, name)) is { } known)
        {
            // Такая категория уже есть, нужна только папка.
            MakeFolder(group, known);
            return;
        }
        var created = await groups.CreateTopic(chatId, name, NextColor(group)).ConfigureAwait(false);
        AddTopic(chatId, created);
    });

    /// <summary>Возвращает папку, которую пользователь удалил.</summary>
    public Task RestoreFolder(long chatId, int topicId) => InTurn(() =>
    {
        if (Link(chatId) is { } group && group.Topics.FirstOrDefault(topic => topic.TopicId == topicId && topic.Hidden) is { } topic) MakeFolder(group, topic);
        return Task.CompletedTask;
    });

    /// <summary>Создаёт в Telegram категорию для папки, которая осталась без неё.</summary>
    public Task CreateTopicFor(long chatId, string folder) => InTurn(async () =>
    {
        if (Link(chatId) is not { } group) return;
        var created = await groups.CreateTopic(chatId, folder, NextColor(group)).ConfigureAwait(false);
        Attach(chatId, created, folder);
    });

    /// <summary>Создаёт заново папку группы, которую удалили.</summary>
    public Task RestoreGroupFolder(long chatId) => InTurn(async () =>
    {
        if (Link(chatId) is not { } group) return;
        var path = Path.Combine(options.Current.Root, group.Folder);
        Directory.CreateDirectory(path);
        options.UpdateGroup(chatId, link => link with { FolderId = Native.FolderId(path) });
        foreach (var topic in group.Topics.Where(topic => topic.Folder.Length > 0 && !topic.Gone)) MakeFolder(Link(chatId)!, topic);
        await Arrange(chatId).ConfigureAwait(false);
    });

    /// <summary>Переносит папку, которую создали рядом с группами, внутрь группы. Там она станет категорией.</summary>
    public Task Adopt(string folder, long chatId) => InTurn(async () =>
    {
        if (Link(chatId) is not { } group) return;
        var root = options.Current.Root;
        var name = FolderNames.Free(folder, busy => Directory.Exists(Path.Combine(root, group.Folder, busy)));
        var place = Path.Combine(root, group.Folder, name);
        Directory.Move(Path.Combine(root, folder), place);
        // Имя у папки уже есть, и пользователь только что подтвердил, что это категория: ждать нечего.
        firstSeen[place] = time.GetUtcNow() - NamingTime;
        consents.Add(place);
        await Arrange(chatId).ConfigureAwait(false);
    });

    /// <summary>Переносит работу в другую главную папку. В прежней программа больше ничего не трогает.</summary>
    public Task MoveRoot(string root) => InTurn(() =>
    {
        Directory.CreateDirectory(root);
        var moved = options.Current.Groups.Select(group =>
        {
            var folder = Path.Combine(root, group.Folder);
            var hadFiles = Directory.Exists(folder) && !Scanner.IsEmpty(folder);
            Directory.CreateDirectory(folder);
            return group with
            {
                FolderId = Native.FolderId(folder),
                Approved = !hadFiles,
                Topics = [.. group.Topics.Select(topic =>
                {
                    if (topic.Folder.Length == 0 || topic.Hidden || topic.Gone) return topic;
                    var inner = Directory.CreateDirectory(Path.Combine(folder, topic.Folder)).FullName;
                    return topic with { FolderId = Native.FolderId(inner) };
                })],
            };
        }).ToImmutableArray();
        options.Update(known => known with { Root = root, Groups = moved });
        Touch();
        return Task.CompletedTask;
    });

    /// <summary>Пользователь согласился загрузить и стереть файлы, которые уже лежали в папке группы.</summary>
    public void Approve(long chatId)
    {
        options.UpdateGroup(chatId, group => group with { Approved = true });
        Touch();
    }

    /// <summary>Все файлы в папках групп вместе с тем, куда их отправлять.</summary>
    public IReadOnlyList<ScannedFile> Scan()
    {
        var found = new List<ScannedFile>();
        var current = options.Current;
        foreach (var group in current.Groups)
        {
            var folder = Path.Combine(current.Root, group.Folder);
            if (!Directory.Exists(folder)) continue;
            var state = StateOf(group.ChatId);
            var common = state.Gone || state.Info is { Permit: Permit.None } ? FolderIssue.GroupGone
                : !group.Approved ? FolderIssue.NotApproved
                : FolderIssue.None;
            // Файлы прямо в папке группы идут в общую ленту.
            Add(folder, deep: !group.HasTopics, group.Topics.FirstOrDefault(topic => topic.Folder.Length == 0), FolderIssue.Pending);
            if (!group.HasTopics) continue;
            foreach (var inner in Scanner.Folders(folder))
                Add(inner.FullName, deep: true, group.Topics.FirstOrDefault(topic => !topic.Hidden && IsSameFolder(topic.Folder, inner.Name)),
                    state.Issues.GetValueOrDefault(inner.Name, FolderIssue.Pending));

            void Add(string path, bool deep, TopicLink? topic, FolderIssue without)
            {
                var issue = common != FolderIssue.None ? common
                    : topic is null ? without
                    : topic.Gone ? FolderIssue.TopicGone
                    : topic.Closed ? FolderIssue.TopicClosed
                    : FolderIssue.None;
                var shelf = topic is null ? null : new Shelf(group.ChatId, topic.TopicId, group.Title, topic.Folder.Length > 0 || group.HasTopics ? topic.Name : "");
                found.AddRange(Scanner.Files(path, deep).OrderBy(file => file.Path, NaturalOrder.Instance)
                    .Select(file => new ScannedFile(file, shelf, issue, Inner(path, file.Path))));
            }
        }
        return found;
    }

    private static string Inner(string folder, string file)
    {
        var inner = Path.GetRelativePath(folder, Path.GetDirectoryName(file)!);
        return inner == "." ? "" : inner;
    }

    /// <summary>Файлы и папки, которые лежат в главной папке мимо групп. Программа их не трогает.</summary>
    public IReadOnlyList<string> Strays()
    {
        var current = options.Current;
        if (!Directory.Exists(current.Root)) return [];
        var folders = Scanner.Folders(current.Root).Select(folder => folder.Name)
            .Where(name => !current.Groups.Any(group => IsSameFolder(group.Folder, name)));
        var files = Scanner.Files(current.Root, deep: false).Select(file => Path.GetFileName(file.Path));
        return [.. folders.Order(NaturalOrder.Instance), .. files.Order(NaturalOrder.Instance)];
    }

    /// <summary>Спрашивает Telegram о группе, если пора. Возвращает её номер: он мог смениться.</summary>
    private async Task<long> Refresh(long chatId)
    {
        var now = time.GetUtcNow();
        bool asked;
        lock (staleGate) asked = stale.Remove(chatId);
        if (!asked && refreshed.TryGetValue(chatId, out var last) && now - last < RefreshTime) return chatId;

        var actual = await groups.Follow(chatId).ConfigureAwait(false);
        if (actual != chatId)
        {
            ledger.MoveChat(chatId, actual);
            options.UpdateGroup(chatId, group => group with { ChatId = actual });
            Save(chatId, _ => new GroupState());
            chatId = actual;
        }
        var info = await groups.Find(chatId).ConfigureAwait(false);
        ImmutableArray<TopicInfo> topics = info is { HasTopics: true } ? [.. await groups.Topics(chatId).ConfigureAwait(false)] : [];
        refreshed[chatId] = now;
        if (info is not null) options.UpdateGroup(chatId, group => group with { Title = info.Title, HasTopics = info.HasTopics });
        var before = StateOf(chatId);
        Save(chatId, state => state with { Info = info, Gone = info is null, Topics = topics });
        if (before.Info is not null && (before.Info.Permit != info?.Permit || !before.Topics.SequenceEqual(topics))) RightsChanged?.Invoke(chatId);
        return chatId;
    }

    private async Task Arrange(long chatId)
    {
        if (Link(chatId) is not { } group || StateOf(chatId) is not { Info: { } info } state || !Directory.Exists(options.Current.Root)) return;
        if (LocateGroupFolder(group) is not { } folder)
        {
            Save(chatId, known => known with { FolderMissing = true });
            return;
        }
        group = Link(chatId)!;
        var issues = state.Issues.Clear();
        if (info.HasTopics) issues = await ArrangeTopics(group, info, state, folder).ConfigureAwait(false);
        else SaveTopics(chatId, [new TopicLink { TopicId = 0, Name = info.Title, Folder = "" }]);
        Save(chatId, known => known with { FolderMissing = false, Issues = issues });
    }

    private async Task<ImmutableDictionary<string, FolderIssue>> ArrangeTopics(GroupLink group, GroupInfo info, GroupState state, string folder)
    {
        var folders = Scanner.Folders(folder).ToDictionary(item => item.Name, item => item.FullName, StringComparer.OrdinalIgnoreCase);
        var topics = state.Topics.ToDictionary(topic => topic.Id);
        var links = new List<TopicLink>();

        // Общая категория — это сама папка группы.
        var general = state.Topics.FirstOrDefault(topic => topic.IsGeneral) ?? new TopicInfo(1, "General", IsGeneral: true);
        topics.Remove(general.Id);
        links.Add(Describe(new TopicLink { TopicId = general.Id, Name = general.Name, Folder = "" }, general, info));

        // Сначала папки, которые на своих местах, потом переименованные: их узнаём по номеру на диске.
        var known = group.Topics.Where(topic => topic.Folder.Length > 0).ToList();
        var places = new Dictionary<TopicLink, string?>();
        foreach (var link in known) places[link] = folders.Remove(link.Folder) ? link.Folder : null;
        foreach (var link in known.Where(link => places[link] is null && link.FolderId is not null))
        {
            var renamed = folders.FirstOrDefault(item => Native.FolderId(item.Value) == link.FolderId).Key;
            if (renamed is not null && folders.Remove(renamed)) places[link] = renamed;
        }

        foreach (var link in known)
        {
            var place = places[link];
            topics.Remove(link.TopicId, out var topic);
            if (topic is null)
            {
                // Категорию удалили в Telegram. Сами её не возвращаем: вдруг так и задумано.
                // Но если там появилась новая с тем же названием, папка теперь её.
                if (place is null) continue;
                topic = topics.Values.FirstOrDefault(item => FolderNames.Same(item.Name, place));
                if (topic is null)
                {
                    links.Add(link with { Folder = place, Gone = true, Hidden = false });
                    continue;
                }
                topics.Remove(topic.Id);
            }
            if (place is null)
            {
                links.Add(Describe(link with { Hidden = true }, topic, info));
                continue;
            }
            if (!IsSameFolder(place, link.Folder) && (info.CanManageTopics || topic.Mine) && !FolderNames.IsUnnamed(place) && !FolderNames.Same(place, topic.Name))
                topic = await Rename(group.ChatId, topic, place).ConfigureAwait(false);
            links.Add(Describe(link with { Folder = place, FolderId = Native.FolderId(Path.Combine(folder, place)), Hidden = false }, topic, info));
        }

        // Новые категории из Telegram получают папки.
        foreach (var topic in topics.Values.OrderBy(topic => topic.Id))
        {
            var place = folders.Keys.FirstOrDefault(name => FolderNames.Same(name, topic.Name));
            if (place is not null) folders.Remove(place);
            else if (topic.IsClosed && !info.CanManageTopics && !topic.Mine) continue;
            else
            {
                place = FolderNames.Free(FolderNames.ForFolder(topic.Name), name => Directory.Exists(Path.Combine(folder, name)) || links.Any(link => IsSameFolder(link.Folder, name)));
                Directory.CreateDirectory(Path.Combine(folder, place));
            }
            links.Add(Describe(new TopicLink { TopicId = topic.Id, Name = topic.Name, Folder = place, FolderId = Native.FolderId(Path.Combine(folder, place)) }, topic, info));
        }
        SaveTopics(group.ChatId, links);

        // Новые папки получают категории.
        var issues = state.Issues.Clear();
        foreach (var (name, path) in folders.OrderBy(item => item.Key, NaturalOrder.Instance))
        {
            var issue = Judge(name, path, info);
            if (issue == FolderIssue.None) issue = await CreateTopic(group.ChatId, name, path).ConfigureAwait(false);
            if (issue != FolderIssue.None) issues = issues.SetItem(name, issue);
        }
        return issues;
    }

    /// <summary>Можно ли создать категорию для новой папки прямо сейчас.</summary>
    private FolderIssue Judge(string name, string path, GroupInfo info)
    {
        if (FolderNames.IsUnnamed(name)) return FolderIssue.Unnamed;
        var now = time.GetUtcNow();
        if (!firstSeen.TryGetValue(path, out var seen)) firstSeen[path] = seen = now;
        if (now - seen < NamingTime) return FolderIssue.Pending;
        if (!info.CanCreateTopics) return FolderIssue.NoRight;
        if (!info.Mine && !consents.Contains(path)) return FolderIssue.NeedsConsent;
        return refusedAt.TryGetValue(path, out var refused) && now - refused < RetryTime ? FolderIssue.Failed : FolderIssue.None;
    }

    private async Task<FolderIssue> CreateTopic(long chatId, string name, string path)
    {
        try
        {
            var created = await groups.CreateTopic(chatId, name, NextColor(Link(chatId)!)).ConfigureAwait(false);
            Attach(chatId, created, name);
            return FolderIssue.None;
        }
        catch (TdError e) when (!Refusal.IsConnection(e))
        {
            refusedAt[path] = time.GetUtcNow();
            Save(chatId, state => state with { Error = e });
            return FolderIssue.Failed;
        }
    }

    private async Task<TopicInfo> Rename(long chatId, TopicInfo topic, string name)
    {
        try
        {
            await groups.RenameTopic(chatId, topic.Id, name).ConfigureAwait(false);
            topic = topic with { Name = name };
            Save(chatId, state => state with { Topics = [.. state.Topics.Select(item => item.Id == topic.Id ? topic : item)] });
        }
        catch (TdError e) when (!Refusal.IsConnection(e))
        {
            // Не вышло так не вышло: папка и категория всё равно связаны.
        }
        return topic;
    }

    private static TopicLink Describe(TopicLink link, TopicInfo topic, GroupInfo info) => link with
    {
        TopicId = topic.Id, Name = topic.Name, Color = topic.Color, Gone = false,
        Closed = topic.IsClosed && !info.CanManageTopics && !topic.Mine,
    };

    private void AddTopic(long chatId, TopicInfo topic)
    {
        var folder = Path.Combine(options.Current.Root, Link(chatId)!.Folder);
        var name = FolderNames.Free(FolderNames.ForFolder(topic.Name), busy =>
            Directory.Exists(Path.Combine(folder, busy)) && Link(chatId)!.Topics.Any(link => IsSameFolder(link.Folder, busy)));
        Directory.CreateDirectory(Path.Combine(folder, name));
        Attach(chatId, topic, name);
    }

    /// <summary>Связывает папку с только что созданной категорией.</summary>
    private void Attach(long chatId, TopicInfo topic, string folder)
    {
        var path = Path.Combine(options.Current.Root, Link(chatId)!.Folder, folder);
        var link = new TopicLink { TopicId = topic.Id, Name = topic.Name, Folder = folder, FolderId = Native.FolderId(path), Color = topic.Color };
        options.UpdateGroup(chatId, group => group with { Topics = [.. group.Topics.Where(other => !IsSameFolder(other.Folder, folder)), link] });
        Save(chatId, state => state with { Topics = [.. state.Topics.Where(other => other.Id != topic.Id), topic], Issues = state.Issues.Remove(folder), Error = null });
    }

    private void MakeFolder(GroupLink group, TopicLink topic)
    {
        var path = Path.Combine(options.Current.Root, group.Folder, topic.Folder);
        Directory.CreateDirectory(path);
        options.UpdateGroup(group.ChatId, known => known with
        {
            Topics = [.. known.Topics.Select(item => item.TopicId == topic.TopicId && item.Folder == topic.Folder
                ? item with { Hidden = false, FolderId = Native.FolderId(path) } : item)],
        });
        Touch();
    }

    /// <summary>Путь к папке группы. Переименованную узнаёт по номеру на диске. Null, если её нет.</summary>
    private string? LocateGroupFolder(GroupLink group)
    {
        var root = options.Current.Root;
        var path = Path.Combine(root, group.Folder);
        if (Directory.Exists(path))
        {
            if (group.FolderId is null) options.UpdateGroup(group.ChatId, link => link with { FolderId = Native.FolderId(path) });
            return path;
        }
        var renamed = group.FolderId is null ? null : Scanner.Folders(root).FirstOrDefault(item => Native.FolderId(item.FullName) == group.FolderId);
        if (renamed is null) return null;
        options.UpdateGroup(group.ChatId, link => link with { Folder = renamed.Name });
        return renamed.FullName;
    }

    private GroupLink? Link(long chatId) => options.Current.Groups.FirstOrDefault(group => group.ChatId == chatId);

    private static int NextColor(GroupLink group) => Colors[group.Topics.Count(topic => topic.Folder.Length > 0) % Colors.Length];

    private static bool IsSameFolder(string one, string other) => string.Equals(one, other, StringComparison.OrdinalIgnoreCase);

    private void SaveTopics(long chatId, IReadOnlyCollection<TopicLink> topics)
    {
        if (Link(chatId) is not { } group || group.Topics.SequenceEqual(topics)) return;
        options.UpdateGroup(chatId, known => known with { Topics = [.. topics] });
        Touch();
    }

    private void Save(long chatId, Func<GroupState, GroupState> change)
    {
        ImmutableInterlocked.Update(ref states, known => known.SetItem(chatId, change(known.GetValueOrDefault(chatId) ?? new GroupState())));
        Touch();
    }

    private void Touch() => Interlocked.Increment(ref version);

    private async Task InTurn(Func<Task> work)
    {
        await turn.WaitAsync().ConfigureAwait(false);
        try
        {
            await work().ConfigureAwait(false);
        }
        finally
        {
            turn.Release();
        }
    }
}
