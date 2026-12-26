using System.Collections.Concurrent;
using System.Text.Json;

namespace TopicShelf.Telegram;

/// <summary>Что из файлов можно отправлять в группу.</summary>
[Flags]
public enum Permit
{
    None = 0,
    Documents = 1,
    Videos = 2,
    Photos = 4,
    Audio = 8,
    All = Documents | Videos | Photos | Audio,
}

/// <summary>Группа аккаунта: своя или чужая, где пользователь состоит.</summary>
public sealed record GroupInfo
{
    public required long Id { get; init; }
    public required string Title { get; init; }
    public int Members { get; init; }

    /// <summary>Группу создал сам пользователь.</summary>
    public bool Mine { get; init; }

    /// <summary>У канала нет категорий, писать в него могут только администраторы.</summary>
    public bool IsChannel { get; init; }

    /// <summary>Старая маленькая группа. Чтобы включить в ней категории, Telegram превращает её в большую.</summary>
    public bool IsBasic { get; init; }

    public bool HasTopics { get; init; }

    /// <summary>Публичный адрес без @. Null у закрытой группы.</summary>
    public string? Address { get; init; }

    /// <summary>Группу может найти и прочитать кто угодно.</summary>
    public bool IsOpen { get; init; }

    public bool CanCreateTopics { get; init; }

    /// <summary>Можно переименовывать любые категории и писать в закрытые.</summary>
    public bool CanManageTopics { get; init; }

    public Permit Permit { get; init; }

    /// <summary>Владелец ограничил, как часто можно писать.</summary>
    public bool SlowMode { get; init; }

    /// <summary>Крошечная картинка группы в base64, если она есть.</summary>
    public string Photo { get; init; } = "";
}

/// <summary>Категория группы. В Telegram она называется темой.</summary>
public sealed record TopicInfo(int Id, string Name, int Color = 0, bool IsGeneral = false, bool IsClosed = false, bool Mine = false);

public enum AddressCheck { Free, Invalid, Taken, ForSale, TooMany, Unavailable }

/// <summary>Группы аккаунта и всё, что программа с ними делает.</summary>
public interface IGroups
{
    /// <summary>Группы, куда пользователь может отправлять файлы. Свои — первыми.</summary>
    Task<IReadOnlyList<GroupInfo>> List();

    /// <summary>Свежие сведения о группе. Null — её больше нет или пользователь из неё вышел.</summary>
    Task<GroupInfo?> Find(long chatId);

    /// <summary>
    /// Маленькая группа могла превратиться в большую, тогда у неё сменился номер.
    /// Возвращает новый номер или прежний, если ничего не изменилось.
    /// </summary>
    Task<long> Follow(long chatId);

    /// <summary>
    /// Есть ли такая группа у аккаунта. После запуска библиотека не знает ни одного чата, пока не загрузит
    /// их список, и на любой вопрос отвечает «чата нет». Поэтому сначала надо познакомиться.
    /// </summary>
    Task<bool> Know(long chatId);

    Task<IReadOnlyList<TopicInfo>> Topics(long chatId);
    Task<TopicInfo> CreateTopic(long chatId, string name, int color);
    Task RenameTopic(long chatId, int topicId, string name);

    /// <summary>Создаёт закрытую группу с категориями, в которой есть только сам пользователь.</summary>
    Task<GroupInfo> Create(string title);

    /// <summary>Включает категории в своей группе. Номер группы при этом может измениться.</summary>
    Task<GroupInfo> EnableTopics(long chatId);

    Task<AddressCheck> CheckAddress(long chatId, string address);

    /// <summary>Открывает группу по публичному адресу или закрывает её, если адрес пустой.</summary>
    Task SetAddress(long chatId, string address);
}

public sealed class Groups : IGroups
{
    /// <summary>Номера больших групп Telegram пишет с этой приставкой.</summary>
    private const long SupergroupBase = -1_000_000_000_000;

    private const int MaxPages = 20;

    private readonly TdClient td;
    private readonly ConcurrentDictionary<long, JsonElement> chats = new();
    private readonly ConcurrentDictionary<long, string> titles = new();
    private readonly ConcurrentDictionary<long, JsonElement> permissions = new();
    private readonly ConcurrentDictionary<long, JsonElement> supergroups = new();
    private readonly ConcurrentDictionary<long, JsonElement> basicGroups = new();

    public Groups(TdClient td)
    {
        this.td = td;
        td.On("updateNewChat", update =>
        {
            if (update.Obj("chat") is { } chat) Remember(chat);
        });
        td.On("updateChatTitle", update =>
        {
            titles[update.Long("chat_id")] = update.Str("title");
            Changed?.Invoke(update.Long("chat_id"));
        });
        td.On("updateChatPermissions", update =>
        {
            if (update.Obj("permissions") is not { } granted) return;
            permissions[update.Long("chat_id")] = granted;
            Changed?.Invoke(update.Long("chat_id"));
        });
        td.On("updateSupergroup", update =>
        {
            if (update.Obj("supergroup") is not { } group) return;
            supergroups[group.Long("id")] = group;
            Changed?.Invoke(SupergroupBase - group.Long("id"));
        });
        td.On("updateBasicGroup", update =>
        {
            if (update.Obj("basic_group") is not { } group) return;
            basicGroups[group.Long("id")] = group;
            Changed?.Invoke(-group.Long("id"));
        });
        td.On("updateForumTopicInfo", update =>
        {
            if (update.Obj("info") is { } topic) Changed?.Invoke(topic.Long("chat_id"));
        });
    }

    /// <summary>У группы что-то изменилось: название, права, категории.</summary>
    public event Action<long>? Changed;

    public async Task<IReadOnlyList<GroupInfo>> List()
    {
        await LoadChats().ConfigureAwait(false);
        return chats.Values.Select(Describe).OfType<GroupInfo>().Where(group => group.Permit != Permit.None)
            .OrderByDescending(group => group.Mine)
            .ThenBy(group => group.Title, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    public async Task<GroupInfo?> Find(long chatId)
    {
        if (await Chat(chatId).ConfigureAwait(false) is not { } chat || chat.Obj("type") is not { } type) return null;
        if (type.Type() == "chatTypeSupergroup")
        {
            var id = type.Long("supergroup_id");
            supergroups[id] = await td.Call("getSupergroup", ("supergroup_id", id)).ConfigureAwait(false);
        }
        else if (type.Type() == "chatTypeBasicGroup")
        {
            var id = type.Long("basic_group_id");
            basicGroups[id] = await td.Call("getBasicGroup", ("basic_group_id", id)).ConfigureAwait(false);
        }
        return Describe(chat);
    }

    public async Task<long> Follow(long chatId)
    {
        if (await Chat(chatId).ConfigureAwait(false) is not { } chat || chat.Obj("type") is not { } type) return chatId;
        if (type.Type() != "chatTypeBasicGroup") return chatId;
        var group = await td.Call("getBasicGroup", ("basic_group_id", type.Long("basic_group_id"))).ConfigureAwait(false);
        var successor = group.Long("upgraded_to_supergroup_id");
        if (successor == 0) return chatId;
        return (await td.Call("createSupergroupChat", ("supergroup_id", successor)).ConfigureAwait(false)).Long("id");
    }

    public async Task<bool> Know(long chatId) => await Chat(chatId).ConfigureAwait(false) is not null;

    public async Task<IReadOnlyList<TopicInfo>> Topics(long chatId)
    {
        var found = new Dictionary<int, TopicInfo>();
        var (date, message, topic) = (0, 0L, 0);
        for (var page = 0; page < MaxPages; page++)
        {
            var answer = await td.Call("getForumTopics",
                ("chat_id", chatId), ("query", ""),
                ("offset_date", date), ("offset_message_id", message), ("offset_forum_topic_id", topic),
                ("limit", 100)).ConfigureAwait(false);
            var before = found.Count;
            foreach (var item in answer.List("topics"))
                if (item.Obj("info") is { } info) found[info.Int("forum_topic_id")] = Topic(info);
            (date, message, topic) = (answer.Int("next_offset_date"), answer.Long("next_offset_message_id"), answer.Int("next_offset_forum_topic_id"));
            if (found.Count == before || topic == 0) break;
        }
        return found.Values.OrderBy(item => item.Id).ToList();
    }

    public async Task<TopicInfo> CreateTopic(long chatId, string name, int color) => Topic(await td.Call("createForumTopic",
        ("chat_id", chatId),
        ("name", name),
        ("icon", Td.Make("forumTopicIcon", ("color", color), ("custom_emoji_id", Td.Int64(0))))).ConfigureAwait(false));

    public Task RenameTopic(long chatId, int topicId, string name) => td.Call("editForumTopic",
        ("chat_id", chatId), ("forum_topic_id", topicId), ("name", name), ("edit_icon_custom_emoji", false));

    public async Task<GroupInfo> Create(string title)
    {
        var chat = await td.Call("createNewSupergroupChat",
            ("title", title), ("is_forum", true), ("is_channel", false)).ConfigureAwait(false);
        return await Fresh(chat.Long("id")).ConfigureAwait(false);
    }

    public async Task<GroupInfo> EnableTopics(long chatId)
    {
        var chat = await Chat(chatId).ConfigureAwait(false);
        if (chat?.Obj("type")?.Type() == "chatTypeBasicGroup")
            chatId = (await td.Call("upgradeBasicGroupChatToSupergroupChat", ("chat_id", chatId)).ConfigureAwait(false)).Long("id");
        await td.Call("toggleSupergroupIsForum",
            ("supergroup_id", SupergroupId(chatId)), ("is_forum", true), ("has_forum_tabs", false)).ConfigureAwait(false);
        return await Fresh(chatId).ConfigureAwait(false);
    }

    public async Task<AddressCheck> CheckAddress(long chatId, string address)
    {
        var answer = await td.Call("checkChatUsername", ("chat_id", chatId), ("username", address)).ConfigureAwait(false);
        return answer.Type() switch
        {
            "checkChatUsernameResultOk" => AddressCheck.Free,
            "checkChatUsernameResultUsernameInvalid" => AddressCheck.Invalid,
            "checkChatUsernameResultUsernameOccupied" => AddressCheck.Taken,
            "checkChatUsernameResultUsernamePurchasable" => AddressCheck.ForSale,
            "checkChatUsernameResultPublicChatsTooMany" => AddressCheck.TooMany,
            _ => AddressCheck.Unavailable,
        };
    }

    public Task SetAddress(long chatId, string address) =>
        td.Call("setSupergroupUsername", ("supergroup_id", SupergroupId(chatId)), ("username", address));

    public static long SupergroupId(long chatId) => SupergroupBase - chatId;

    public static bool IsSupergroup(long chatId) => chatId < SupergroupBase;

    private async Task<GroupInfo> Fresh(long chatId) =>
        await Find(chatId).ConfigureAwait(false) ?? throw new TdError(404, "Chat not found");

    private async Task<JsonElement?> Chat(long chatId)
    {
        if (await Ask().ConfigureAwait(false) is { } known) return known;
        // После запуска TDLib узнаёт о чате, только когда загрузит список.
        await LoadChats().ConfigureAwait(false);
        return await Ask().ConfigureAwait(false);

        async Task<JsonElement?> Ask()
        {
            try
            {
                var chat = await td.Call("getChat", ("chat_id", chatId)).ConfigureAwait(false);
                Remember(chat);
                return chat;
            }
            catch (TdError e) when (e.Code is 400 or 404)
            {
                return null;
            }
        }
    }

    private void Remember(JsonElement chat)
    {
        var id = chat.Long("id");
        chats[id] = chat;
        titles[id] = chat.Str("title");
        if (chat.Obj("permissions") is { } granted) permissions[id] = granted;
    }

    private async Task LoadChats()
    {
        // Группа могла лежать и в архиве.
        foreach (var list in new[] { "chatListMain", "chatListArchive" })
        {
            try
            {
                for (var page = 0; page < MaxPages; page++)
                    await td.Call("loadChats", ("chat_list", Td.Make(list)), ("limit", 100)).ConfigureAwait(false);
            }
            catch (TdError e) when (e.Code == 404)
            {
                // Так TDLib сообщает, что чаты в этом списке кончились.
            }
        }
    }

    private static TopicInfo Topic(JsonElement info) => new(
        info.Int("forum_topic_id"),
        info.Str("name"),
        info.Obj("icon")?.Int("color") ?? 0,
        info.Bool("is_general"),
        info.Bool("is_closed"),
        info.Bool("is_outgoing"));

    private GroupInfo? Describe(JsonElement chat)
    {
        var id = chat.Long("id");
        var type = chat.Obj("type");
        var basic = type?.Type() == "chatTypeBasicGroup";
        if (!(basic ? basicGroups : supergroups).TryGetValue(type?.Long(basic ? "basic_group_id" : "supergroup_id") ?? 0, out var info)) return null;
        if (info.Obj("status") is not { } status) return null;
        if (basic && !info.Bool("is_active")) return null;
        // Служебная переписка канала с читателями: файлам там не место.
        if (info.Bool("is_direct_messages_group")) return null;

        var channel = info.Bool("is_channel");
        var forAll = permissions.TryGetValue(id, out var granted) ? granted : default;
        var rights = status.Obj("rights");
        var (permit, creates) = status.Type() switch
        {
            "chatMemberStatusCreator" => (Permit.All, true),
            "chatMemberStatusAdministrator" when channel => (rights?.Bool("can_post_messages") == true ? Permit.All : Permit.None, false),
            "chatMemberStatusAdministrator" => (Permit.All, rights?.Bool("can_manage_topics") == true || forAll.Bool("can_create_topics")),
            "chatMemberStatusMember" when !channel => (PermitOf(forAll), forAll.Bool("can_create_topics")),
            "chatMemberStatusRestricted" when !channel && status.Bool("is_member") && status.Obj("permissions") is { } own =>
                (PermitOf(forAll) & PermitOf(own), forAll.Bool("can_create_topics") && own.Bool("can_create_topics")),
            _ => (Permit.None, false),
        };
        var mine = status.Type() == "chatMemberStatusCreator";
        var address = info.Obj("usernames")?.List("active_usernames").Select(name => name.GetString()).FirstOrDefault();
        return new GroupInfo
        {
            Id = id,
            Title = titles.TryGetValue(id, out var title) ? title : chat.Str("title"),
            Members = info.Int("member_count"),
            Mine = mine,
            IsChannel = channel,
            IsBasic = basic,
            HasTopics = info.Bool("is_forum"),
            Address = address,
            IsOpen = address is not null || info.Bool("has_location"),
            CanCreateTopics = creates,
            CanManageTopics = mine || rights?.Bool("can_manage_topics") == true,
            Permit = permit,
            SlowMode = info.Bool("is_slow_mode_enabled") && !mine && status.Type() != "chatMemberStatusAdministrator",
            Photo = chat.Obj("photo")?.Obj("minithumbnail")?.Str("data") ?? "",
        };
    }

    private static Permit PermitOf(JsonElement permissions) =>
        (permissions.Bool("can_send_documents") ? Permit.Documents : 0) |
        (permissions.Bool("can_send_videos") ? Permit.Videos : 0) |
        (permissions.Bool("can_send_photos") ? Permit.Photos : 0) |
        (permissions.Bool("can_send_audios") ? Permit.Audio : 0);
}
