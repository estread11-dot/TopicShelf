using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using TopicShelf.Telegram;

namespace TopicShelf.Fakes;

public sealed class FakeTopic
{
    public required int Id { get; init; }
    public required string Name { get; set; }
    public int Color { get; init; } = 0x6FB9F0;
    public bool Closed { get; set; }

    /// <summary>Категорию создал сам пользователь.</summary>
    public bool Mine { get; init; }
}

public sealed class FakeMessage
{
    public required long Id { get; init; }
    public required int TopicId { get; init; }

    /// <summary>document, video, audio или photo.</summary>
    public required string Kind { get; init; }

    public required string FileName { get; init; }
    public required long Size { get; init; }

    /// <summary>Отпечаток того, что на самом деле дошло до «сервера».</summary>
    public required string Hash { get; init; }

    public string Caption { get; init; } = "";
    public int Width { get; init; }
    public int Height { get; init; }
    public DateTimeOffset Date { get; init; }
    public bool Mine { get; init; } = true;

    /// <summary>Постоянный номер содержимого на сервере.</summary>
    public string Copy { get; init; } = "";
}

public sealed class FakeGroup
{
    private static readonly string[] Sending = ["can_send_documents", "can_send_videos", "can_send_photos", "can_send_audios"];

    public required long Number { get; set; }
    public required string Title { get; set; }
    public string Status { get; set; } = "chatMemberStatusCreator";
    public bool Forum { get; set; } = true;
    public bool Basic { get; set; }
    public bool Channel { get; init; }
    public long UpgradedTo { get; set; }
    public string? Address { get; set; }
    public int Members { get; set; } = 1;
    public bool SlowMode { get; set; }
    public HashSet<string> Permissions { get; init; } = [.. Sending];
    public List<FakeTopic> Topics { get; init; } = [];
    public List<FakeMessage> Messages { get; init; } = [];

    /// <summary>В каждой группе сообщения и категории нумеруются сами по себе.</summary>
    public long LastMessage { get; set; } = 1000;

    /// <summary>Пользователь убрал группу в архив.</summary>
    public bool Archived { get; set; }

    public long ChatId => Basic ? -Number : -1_000_000_000_000 - Number;
}

/// <summary>Что случится с очередной отправкой.</summary>
public abstract record Fate
{
    public sealed record Arrive : Fate;

    /// <summary>Telegram откажет: сразу или когда файл уже загружен.</summary>
    public sealed record Refuse(int Code, string Text, double RetryAfter = 0, bool AtOnce = false) : Fate;

    /// <summary>Файл дойдёт до группы, но ответ об этом потеряется.</summary>
    public sealed record LoseAnswer : Fate;

    /// <summary>Загрузка остановится на этом байте и дальше не пойдёт.</summary>
    public sealed record StopAt(long Bytes) : Fate;

    /// <summary>Сервер сохранит не то, что ему отправили.</summary>
    public sealed record Spoil(string Content) : Fate;
}

/// <summary>Поддельный сервер Telegram: группы, категории и сообщения. Переживает перезапуски программы.</summary>
public sealed class FakeServer(TimeProvider time)
{
    public bool Online { get; set; } = true;

    public Lock Gate { get; } = new();
    public List<FakeGroup> Groups { get; } = [];
    public List<FakePaper> Papers { get; } = [];
    public bool SignedIn { get; set; }
    public bool Premium { get; set; } = true;
    public string? CloudPassword { get; set; }
    public string Name { get; set; } = "Иван Петров";

    /// <summary>Сколько байт каждого файла уже на сервере. Повторная отправка продолжает с этого места.</summary>
    public ConcurrentDictionary<string, long> Parts { get; } = new(StringComparer.OrdinalIgnoreCase);

    public long BytesPerSecond { get; set; } = long.MaxValue;
    public Func<string, Fate> FateOf { get; set; } = _ => new Fate.Arrive();
    public HashSet<string> TakenAddresses { get; } = ["koty", "telegram"];

    public FakeGroup AddGroup(string title, params string[] topics)
    {
        lock (Gate)
        {
            var group = new FakeGroup { Number = 1_000_000 + Groups.Count + 1, Title = title };
            group.Topics.Add(new FakeTopic { Id = 1, Name = "General" });
            Groups.Add(group);
            foreach (var name in topics) AddTopic(group, name);
            return group;
        }
    }

    public FakeTopic AddTopic(FakeGroup group, string name, int color = 0x6FB9F0, bool mine = false)
    {
        lock (Gate)
        {
            var topic = new FakeTopic { Id = (int)++group.LastMessage, Name = name, Color = color, Mine = mine };
            group.Topics.Add(topic);
            return topic;
        }
    }

    public FakeMessage Accept(FakeGroup group, int topicId, string kind, string path, string caption, int width, int height, string? instead = null)
    {
        using Stream file = instead is null ? new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete) : new MemoryStream(System.Text.Encoding.UTF8.GetBytes(instead));
        var hash = Convert.ToHexStringLower(SHA256.HashData(file));
        var message = new FakeMessage
        {
            Id = 0, TopicId = topicId, Kind = kind, FileName = Path.GetFileName(path), Size = file.Length,
            Hash = hash, Copy = hash[..16], Caption = caption, Width = width, Height = height, Date = time.GetUtcNow(),
        };
        lock (Gate)
        {
            message = Copy(message, ++group.LastMessage << 20);
            group.Messages.Add(message);
            Parts.TryRemove(path, out _);
            return message;
        }
    }

    private static FakeMessage Copy(FakeMessage it, long id) => new()
    {
        Id = id, TopicId = it.TopicId, Kind = it.Kind, FileName = it.FileName, Size = it.Size, Hash = it.Hash,
        Caption = it.Caption, Width = it.Width, Height = it.Height, Date = it.Date, Mine = it.Mine, Copy = it.Copy,
    };

    public DateTimeOffset Now => time.GetUtcNow();
}

/// <summary>Сверка с официальным описанием TDLib. В учебном режиме программы не нужна.</summary>
public interface ISchemeCheck
{
    void Request(JsonElement request);
    void Update(JsonElement update);
    void Answer(string function, JsonElement answer);
}

/// <summary>Поддельная TDLib, подключённая к поддельному серверу. На каждый запуск программы своя.</summary>
public sealed class FakeTdlib(FakeServer server, ISchemeCheck? check = null) : ITdTransport
{
    private const string Ok = """{"@type":"ok"}""";

    private readonly BlockingCollection<string> inbox = [];
    private readonly ConcurrentDictionary<long, CancellationTokenSource> flights = new();
    private readonly ConcurrentDictionary<long, (FakeGroup Group, FakeMessage Message)> accepted = new();

    /// <summary>Свои неотправленные и отвергнутые сообщения TDLib показывает в ленте вместе с настоящими.</summary>
    private readonly ConcurrentDictionary<long, (FakeGroup Group, int TopicId, JsonObject Message)> unsent = new();

    /// <summary>О чатах, которых нет в загруженной части списка, TDLib не знает ничего.</summary>
    private readonly ConcurrentDictionary<long, bool> met = new();
    private readonly ConcurrentQueue<string> asked = new();
    private readonly ConcurrentQueue<string> postponed = new();
    private long lastTemporary;
    private int lastFile;
    private volatile int client;
    private volatile bool dead;
    private volatile string files = "";
    private volatile string state = "authorizationStateWaitTdlibParameters";

    public int Opened => client;

    /// <summary>Первое расхождение с официальным описанием. Тест обязан убедиться, что его нет.</summary>
    public Exception? Mismatch { get; private set; }

    /// <summary>Названия всех запросов по порядку.</summary>
    public IReadOnlyList<string> Asked => [.. asked];

    /// <summary>Подменяет ответ на запрос. Null — отвечать как обычно.</summary>
    public Func<JsonElement, string?> Override { get; set; } = _ => null;

    public int Open()
    {
        state = "authorizationStateWaitTdlibParameters";
        met.Clear();
        unsent.Clear();
        return ++client;
    }

    public string? Receive(double timeoutSeconds) => inbox.TryTake(out var text, TimeSpan.FromSeconds(timeoutSeconds)) ? text : null;

    /// <summary>Программа внезапно закрылась: всё, что шло, обрывается на полуслове, сервер больше ничего не слышит.</summary>
    public void Kill()
    {
        SetState("authorizationStateClosing");
        dead = true;
        foreach (var flight in flights.Values) flight.Cancel();
    }

    public void SetOnline(bool online)
    {
        Update(Td.Make("updateConnectionState", ("state", Td.Make(online ? "connectionStateReady" : "connectionStateWaitingForNetwork"))));
        while (online && postponed.TryDequeue(out var request)) Send(client, request);
    }

    /// <summary>Сообщает программе, что у группы что-то изменилось.</summary>
    public void Announce(FakeGroup group)
    {
        met[group.ChatId] = true;
        if (group.Basic) Update(Td.Make("updateBasicGroup", ("basic_group", BasicGroup(group))));
        else Update(Td.Make("updateSupergroup", ("supergroup", Supergroup(group))));
        Update(Td.Make("updateNewChat", ("chat", Chat(group))));
        Update(Td.Make("updateChatPermissions", ("chat_id", group.ChatId), ("permissions", Permissions(group))));
    }

    public void SetState(string type, params (string, JsonNode?)[] fields)
    {
        state = type;
        Update(Td.Make("updateAuthorizationState", ("authorization_state", Td.Make(type, fields))));
    }

    public void Send(int from, string request)
    {
        using var document = JsonDocument.Parse(request);
        var message = document.RootElement.Clone();
        if (!dead)
        {
            asked.Enqueue(message.Type());
            Verify(() => check?.Request(message));
        }
        // Без связи TDLib не отказывает, а молча ждёт, когда она появится.
        if (!dead && !server.Online && message.Type() is "getInstalledBackgrounds" or "searchBackground" or "downloadFile")
        {
            postponed.Enqueue(request);
            return;
        }
        var answer = dead ? Error(500, "Request aborted") : Override(message) ?? Answer(message);
        if (answer.Length == 0) return;
        var reply = (JsonObject)JsonNode.Parse(answer)!;
        // Простое «ok» подставляется и там, где ответ никому не важен.
        if (answer != Ok) Verify(() => check?.Answer(message.Type(), JsonDocument.Parse(answer).RootElement));
        if (message.TryGetProperty("@extra", out var extra)) reply["@extra"] = extra.GetInt64();
        reply["@client_id"] = client;
        inbox.Add(reply.Text());
    }

    private string Answer(JsonElement message)
    {
        switch (message.Type())
        {
            case "getAuthorizationState":
                SetState(state);
                return "";
            case "setTdlibParameters":
                files = message.Str("files_directory");
                Update(Td.Make("updateOption", ("name", "is_premium"), ("value", Td.Make("optionValueBoolean", ("value", server.Premium)))));
                Update(Td.Make("updateOption", ("name", "unix_time"), ("value", Td.Make("optionValueInteger", ("value", Td.Int64(server.Now.ToUnixTimeSeconds()))))));
                SetOnline(true);
                SetState(server.SignedIn ? "authorizationStateReady" : "authorizationStateWaitPhoneNumber");
                return Ok;
            case "setAuthenticationPhoneNumber":
                SetState("authorizationStateWaitCode", ("code_info", Td.Make("authenticationCodeInfo",
                    ("phone_number", message.Str("phone_number")), ("type", Td.Make("authenticationCodeTypeTelegramMessage", ("length", 5))))));
                return Ok;
            case "checkAuthenticationCode":
                if (message.Str("code") == "00000") return Error(400, "PHONE_CODE_INVALID");
                if (server.CloudPassword is null) return SignIn();
                SetState("authorizationStateWaitPassword", ("password_hint", "любимый город"));
                return Ok;
            case "checkAuthenticationPassword":
                return message.Str("password") == server.CloudPassword ? SignIn() : Error(400, "PASSWORD_HASH_INVALID");
            case "logOut" or "destroy":
                server.SignedIn = false;
                foreach (var flight in flights.Values) flight.Cancel();
                SetState("authorizationStateLoggingOut");
                SetState("authorizationStateClosed");
                return Ok;
            case "close":
                foreach (var flight in flights.Values) flight.Cancel();
                SetState("authorizationStateClosing");
                SetState("authorizationStateClosed");
                return Ok;
            case "getMe":
                var words = server.Name.Split(' ');
                return Td.Make("user", ("id", 777), ("first_name", words[0]), ("last_name", words.Length > 1 ? words[1] : ""), ("is_premium", server.Premium)).Text();
            case "loadChats":
                var archive = message.Obj("chat_list")?.Type() == "chatListArchive";
                foreach (var group in Known().Where(group => group.Archived == archive)) Announce(group);
                return Error(404, "Not Found");
            case "getChat":
                return Find(message.Long("chat_id")) is { } chat ? Announced(chat, Chat(chat)) : Error(400, "Chat not found");
            case "getSupergroup":
                return Known().FirstOrDefault(item => !item.Basic && item.Number == message.Long("supergroup_id")) is { } super ? Supergroup(super).Text() : Error(400, "Supergroup not found");
            case "getBasicGroup":
                return Known().FirstOrDefault(item => item.Basic && item.Number == message.Long("basic_group_id")) is { } basic ? BasicGroup(basic).Text() : Error(400, "Group not found");
            case "createSupergroupChat":
                return Known().FirstOrDefault(item => !item.Basic && item.Number == message.Long("supergroup_id")) is { } moved ? Announced(moved, Chat(moved)) : Error(400, "Supergroup not found");
            case "createNewSupergroupChat":
                var created = server.AddGroup(message.Str("title"));
                created.Forum = message.Bool("is_forum");
                return Announced(created, Chat(created));
            case "upgradeBasicGroupChatToSupergroupChat":
                return Upgrade(Find(message.Long("chat_id"))!);
            case "toggleSupergroupIsForum":
                var toggled = Known().First(item => !item.Basic && item.Number == message.Long("supergroup_id"));
                if (toggled.Status != "chatMemberStatusCreator") return Error(400, "Not enough rights to convert the group to a forum");
                toggled.Forum = message.Bool("is_forum");
                Announce(toggled);
                return Ok;
            case "checkChatUsername":
                var wanted = message.Str("username");
                return Td.Make(server.TakenAddresses.Contains(wanted.ToLowerInvariant()) ? "checkChatUsernameResultUsernameOccupied"
                    : wanted.Length < 5 || !char.IsAsciiLetter(wanted[0]) ? "checkChatUsernameResultUsernameInvalid" : "checkChatUsernameResultOk").Text();
            case "setSupergroupUsername":
                var opened = Known().First(item => item.Number == message.Long("supergroup_id"));
                opened.Address = message.Str("username") is { Length: > 0 } address ? address : null;
                Announce(opened);
                return Ok;
            case "getForumTopics":
                return Find(message.Long("chat_id")) is { } forum ? Topics(forum, message.Int("offset_forum_topic_id")) : Error(400, "Chat not found");
            case "createForumTopic":
                return CreateTopic(Find(message.Long("chat_id"))!, message);
            case "editForumTopic":
                var edited = Find(message.Long("chat_id"))!.Topics.FirstOrDefault(topic => topic.Id == message.Int("forum_topic_id"));
                if (edited is null) return Error(400, "TOPIC_ID_INVALID");
                edited.Name = message.Str("name");
                return Ok;
            case "sendMessage":
                return SendMessage(message);
            case "deleteMessages":
                foreach (var id in message.List("message_ids")) Delete(Find(message.Long("chat_id")), id.GetInt64());
                return Ok;
            case "getMessage":
                var found = Find(message.Long("chat_id"))?.Messages.FirstOrDefault(item => item.Id == message.Long("message_id"));
                return found is null ? Error(404, "Not Found") : Message(Find(message.Long("chat_id"))!, found).Text();
            case "getChatHistory" or "getForumTopicHistory":
                return History(message);
            case "searchChatMessages":
                return Search(message);
            case "getInstalledBackgrounds":
                return Td.Make("backgrounds", ("backgrounds", new JsonArray([.. server.Papers.Where(paper => paper.Listed).Select(Background)]))).Text();
            case "searchBackground":
                return server.Papers.FirstOrDefault(paper => paper.Name == message.Str("name")) is { } paper ? Background(paper).Text() : Error(400, "WALLPAPER_INVALID");
            case "downloadFile":
                return Download(message.Int("file_id"));
            case "deleteFile":
                if (Path.Combine(files, "wallpapers", message.Int("file_id").ToString()) is var copy && File.Exists(copy)) File.Delete(copy);
                return Ok;
            default:
                return Ok;
        }
    }

    private JsonObject Background(FakePaper paper)
    {
        var number = server.Papers.IndexOf(paper);
        var fill = paper.Colors switch
        {
            [var one] => Td.Make("backgroundFillSolid", ("color", one)),
            [var top, var bottom] => Td.Make("backgroundFillGradient", ("top_color", top), ("bottom_color", bottom), ("rotation_angle", paper.Angle)),
            var many => Td.Make("backgroundFillFreeformGradient", ("colors", new JsonArray([.. many.Select(color => (JsonNode)color)]))),
        };
        return Td.Make("background", ("id", Td.Int64(5_000_000_000_000 + number)), ("is_default", paper.Default), ("is_dark", paper.Dark), ("name", paper.Name),
            ("document", paper.Content.Length == 0 ? null : Td.Make("document", ("file_name", "pattern.tgv"), ("mime_type", paper.IsPattern ? "application/x-tgwallpattern" : "image/jpeg"),
                ("thumbnail", paper.Small.Length == 0 ? null : Td.Make("thumbnail", ("format", Td.Make("thumbnailFormatPng")), ("width", 155), ("height", 320), ("file", PaperFile(number, small: true)))),
                ("document", PaperFile(number, small: false)))),
            ("type", paper.Content.Length == 0 ? Td.Make("backgroundTypeFill", ("fill", fill))
                : paper.IsPattern ? Td.Make("backgroundTypePattern", ("fill", fill), ("intensity", paper.Intensity), ("is_inverted", paper.Inverted), ("is_moving", false))
                : Td.Make("backgroundTypeWallpaper", ("is_blurred", paper.Blurred), ("is_moving", false))));
    }

    /// <summary>Номера файлов у обоев свои, чтобы не путались с отправкой.</summary>
    private JsonObject PaperFile(int number, bool small, string path = "")
    {
        var size = small ? server.Papers[number].Small.Length : server.Papers[number].Content.Length;
        return Td.Make("file", ("id", 2_000_000 + number * 2 + (small ? 1 : 0)), ("size", size),
            ("local", Td.Make("localFile", ("path", path), ("can_be_downloaded", true), ("is_downloading_completed", path.Length > 0), ("downloaded_size", path.Length > 0 ? size : 0))));
    }

    private string Download(int file)
    {
        var (number, small) = ((file - 2_000_000) / 2, file % 2 == 1);
        if (file < 2_000_000 || number >= server.Papers.Count) return Error(400, "Invalid file identifier");
        var path = Path.Combine(Directory.CreateDirectory(Path.Combine(files, "wallpapers")).FullName, file.ToString());
        File.WriteAllBytes(path, small ? server.Papers[number].Small : server.Papers[number].Content);
        return PaperFile(number, small, path).Text();
    }

    /// <summary>
    /// Как настоящая TDLib: временный номер уже отправленного сообщения она понимает и удаляет его с сервера.
    /// </summary>
    private void Delete(FakeGroup? group, long id)
    {
        unsent.TryRemove(id, out _);
        if (flights.TryRemove(id, out var flight)) flight.Cancel();
        lock (server.Gate)
        {
            if (accepted.TryRemove(id, out var sent)) sent.Group.Messages.Remove(sent.Message);
            else group?.Messages.RemoveAll(message => message.Id == id);
        }
    }

    private string SignIn()
    {
        server.SignedIn = true;
        SetState("authorizationStateReady");
        return Ok;
    }

    private string Upgrade(FakeGroup basic)
    {
        var super = server.AddGroup(basic.Title);
        super.Forum = false;
        basic.UpgradedTo = super.Number;
        basic.Status = "chatMemberStatusLeft";
        Announce(basic);
        return Announced(super, Chat(super));
    }

    private string Topics(FakeGroup group, int after)
    {
        // Настоящий Telegram отдаёт список частями, поэтому и здесь не больше трёх за раз.
        List<FakeTopic> page;
        lock (server.Gate) page = group.Topics.OrderByDescending(topic => topic.Id).Where(topic => after == 0 || topic.Id < after).Take(3).ToList();
        var last = page.LastOrDefault();
        return Td.Make("forumTopics", ("total_count", group.Topics.Count),
            ("topics", new JsonArray([.. page.Select(topic => Td.Make("forumTopic", ("info", Topic(group, topic))))])),
            ("next_offset_date", last is null ? 0 : 1), ("next_offset_message_id", 0), ("next_offset_forum_topic_id", last?.Id ?? 0)).Text();
    }

    private string CreateTopic(FakeGroup group, JsonElement message)
    {
        if (!group.Forum) return Error(400, "The chat is not a forum");
        if (group.Status != "chatMemberStatusCreator" && !group.Permissions.Contains("can_create_topics")) return Error(400, "Not enough rights to create a topic");
        return Topic(group, server.AddTopic(group, message.Str("name"), message.Obj("icon")?.Int("color") ?? 0, mine: true)).Text();
    }

    private string SendMessage(JsonElement message)
    {
        if (Find(message.Long("chat_id")) is not { } group) return Error(400, "Chat not found");
        var content = message.Obj("input_message_content")!.Value;
        var kind = content.Type()["inputMessage".Length..].ToLowerInvariant();
        var body = content.Obj(kind)!.Value;
        var path = body.Obj(kind)!.Value.Str("path");
        if (!File.Exists(path)) return Error(400, "Can't get stat about the file");
        var right = kind switch { "document" => "can_send_documents", "video" => "can_send_videos", "audio" => "can_send_audios", _ => "can_send_photos" };
        if (group.Status is not ("chatMemberStatusCreator" or "chatMemberStatusAdministrator") && !group.Permissions.Contains(right))
            return Error(400, $"Not enough rights to send {kind}s to the chat");
        var fate = server.FateOf(path);
        if (fate is Fate.Refuse { AtOnce: true } refuse) return Error(refuse.Code, refuse.Text);

        var topicId = message.Obj("topic_id")?.Int("forum_topic_id") ?? 0;
        var id = Interlocked.Increment(ref lastTemporary);
        var file = Interlocked.Increment(ref lastFile);
        var flight = new CancellationTokenSource();
        flights[id] = flight;
        var caption = content.Obj("caption")?.Str("text") ?? "";
        unsent[id] = (group, topicId, Td.Make("message", ("id", id), ("chat_id", group.ChatId), ("is_outgoing", true), ("date", (int)server.Now.ToUnixTimeSeconds()),
            ("sending_state", Td.Make("messageSendingStatePending")), ("content", Content(kind, file, new FileInfo(path).Length, body.Int("width"), body.Int("height"), Path.GetFileName(path)))));
        _ = Task.Run(() => Fly(id, file, group, topicId, kind, path, caption, body.Int("width"), body.Int("height"), fate, flight.Token));
        return Td.Make("message", ("id", id), ("chat_id", group.ChatId), ("sending_state", Td.Make("messageSendingStatePending")),
            ("content", Content(kind, file, new FileInfo(path).Length, body.Int("width"), body.Int("height")))).Text();
    }

    private async Task Fly(long id, int file, FakeGroup group, int topicId, string kind, string path, string caption, int width, int height, Fate fate, CancellationToken stop)
    {
        try
        {
            var size = new FileInfo(path).Length;
            var done = Math.Min(server.Parts.GetValueOrDefault(path), size);
            Progress();
            while (done < size)
            {
                var step = server.BytesPerSecond == long.MaxValue ? size : Math.Max(1, server.BytesPerSecond / 5);
                if (server.BytesPerSecond != long.MaxValue) await Task.Delay(200, stop);
                if (!server.Online) continue;
                if (fate is Fate.StopAt { Bytes: var limit } && done >= limit) await Task.Delay(Timeout.Infinite, stop);
                done = Math.Min(size, done + step);
                if (fate is Fate.StopAt { Bytes: var edge }) done = Math.Min(done, edge);
                server.Parts[path] = done;
                Progress();
            }
            await Task.Yield();
            stop.ThrowIfCancellationRequested();

            var topic = group.Topics.FirstOrDefault(item => item.Id == topicId);
            if (topicId != 0 && topic is null) fate = new Fate.Refuse(400, "TOPIC_DELETED");
            else if (topic is { Closed: true, Mine: false } && group.Status != "chatMemberStatusCreator") fate = new Fate.Refuse(400, "TOPIC_CLOSED");
            if (fate is Fate.Refuse refuse)
            {
                flights.TryRemove(id, out _);
                if (unsent.TryGetValue(id, out var mine)) mine.Message["sending_state"] = Td.Make("messageSendingStateFailed", ("retry_after", refuse.RetryAfter));
                var failed = Td.Make("error", ("code", refuse.Code), ("message", refuse.Text));
                Update(Td.Make("updateMessageSendFailed", ("old_message_id", id), ("error", failed),
                    ("message", Td.Make("message", ("id", id), ("chat_id", group.ChatId), ("sending_state", Td.Make("messageSendingStateFailed", ("retry_after", refuse.RetryAfter)))))));
                return;
            }
            var message = server.Accept(group, topicId, kind, path, caption, width, height, (fate as Fate.Spoil)?.Content);
            accepted[id] = (group, message);
            unsent.TryRemove(id, out _);
            if (fate is Fate.LoseAnswer) await Task.Delay(Timeout.Infinite, stop);
            flights.TryRemove(id, out _);
            Update(Td.Make("updateMessageSendSucceeded", ("old_message_id", id), ("message", Message(group, message))));

            void Progress() => Update(Td.Make("updateFile", ("file", FileOf(file, size, done))));
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException)
        {
        }
    }

    private string History(JsonElement message)
    {
        if (Find(message.Long("chat_id")) is not { } group) return Error(400, "Chat not found");
        var topicId = message.Int("forum_topic_id");
        if (topicId != 0 && group.Topics.All(topic => topic.Id != topicId)) return Error(400, "TOPIC_ID_INVALID");
        var from = message.Long("from_message_id");
        List<FakeMessage> page;
        lock (server.Gate)
            page = group.Messages.Where(item => (topicId == 0 || item.TopicId == topicId) && (from == 0 || item.Id < from)).OrderByDescending(item => item.Id).Take(5).ToList();
        var mine = from == 0 ? unsent.Values.Where(item => item.Group == group && (topicId == 0 || item.TopicId == topicId)).Select(item => item.Message.DeepClone()) : [];
        return Td.Make("messages", ("total_count", page.Count), ("messages", new JsonArray([.. mine, .. page.Select(item => Message(group, item))]))).Text();
    }

    private string Search(JsonElement message)
    {
        if (Find(message.Long("chat_id")) is not { } group) return Error(400, "Chat not found");
        var topicId = message.Obj("topic_id")?.Int("forum_topic_id") ?? 0;
        var from = message.Long("from_message_id");
        List<FakeMessage> suitable;
        lock (server.Gate) suitable = group.Messages.Where(item => topicId == 0 || item.TopicId == topicId).OrderByDescending(item => item.Id).ToList();
        var start = Math.Max(0, suitable.FindIndex(item => item.Id < from) is var index && index < 0 ? suitable.Count + message.Int("offset") : index + message.Int("offset"));
        var page = suitable.Skip(start).Take(message.Int("limit")).ToList();
        return Td.Make("foundChatMessages", ("total_count", suitable.Count), ("messages", new JsonArray([.. page.Select(item => Message(group, item))]))).Text();
    }

    private List<FakeGroup> Known()
    {
        lock (server.Gate) return [.. server.Groups];
    }

    private FakeGroup? Find(long chatId) => met.ContainsKey(chatId) ? Known().FirstOrDefault(group => group.ChatId == chatId) : null;

    private string Announced(FakeGroup group, JsonObject answer)
    {
        Announce(group);
        return answer.Text();
    }

    private static JsonObject Chat(FakeGroup group) => Td.Make("chat", ("id", group.ChatId), ("title", group.Title), ("permissions", Permissions(group)),
        ("type", group.Basic
            ? Td.Make("chatTypeBasicGroup", ("basic_group_id", group.Number))
            : Td.Make("chatTypeSupergroup", ("supergroup_id", group.Number), ("is_channel", group.Channel))));

    private static JsonObject Permissions(FakeGroup group) =>
        Td.Make("chatPermissions", [.. group.Permissions.Select(name => (name, (JsonNode?)true))]);

    private static JsonObject Status(FakeGroup group) => group.Status switch
    {
        "chatMemberStatusAdministrator" => Td.Make(group.Status, ("rights", Td.Make("chatAdministratorRights",
            ("can_manage_topics", group.Permissions.Contains("can_create_topics")), ("can_post_messages", true)))),
        "chatMemberStatusRestricted" => Td.Make(group.Status, ("is_member", true), ("permissions", Permissions(group))),
        _ => Td.Make(group.Status),
    };

    private static JsonObject Supergroup(FakeGroup group) => Td.Make("supergroup", ("id", group.Number), ("status", Status(group)),
        ("member_count", group.Members), ("is_forum", group.Forum), ("is_channel", group.Channel), ("is_slow_mode_enabled", group.SlowMode),
        ("usernames", group.Address is null ? null : Td.Make("usernames", ("active_usernames", new JsonArray(group.Address)))));

    private static JsonObject BasicGroup(FakeGroup group) => Td.Make("basicGroup", ("id", group.Number), ("status", Status(group)),
        ("member_count", group.Members), ("is_active", group.UpgradedTo == 0), ("upgraded_to_supergroup_id", group.UpgradedTo));

    private static JsonObject Topic(FakeGroup group, FakeTopic topic) => Td.Make("forumTopicInfo", ("chat_id", group.ChatId), ("forum_topic_id", topic.Id),
        ("name", topic.Name), ("icon", Td.Make("forumTopicIcon", ("color", topic.Color), ("custom_emoji_id", Td.Int64(0)))),
        ("is_general", topic.Id == 1), ("is_closed", topic.Closed), ("is_outgoing", topic.Mine));

    private static JsonObject Message(FakeGroup group, FakeMessage message) => Td.Make("message", ("id", message.Id), ("chat_id", group.ChatId),
        ("is_outgoing", message.Mine), ("date", (int)message.Date.ToUnixTimeSeconds()),
        ("topic_id", message.TopicId == 0 ? null : Td.Make("messageTopicForum", ("forum_topic_id", message.TopicId))),
        ("content", Content(message.Kind, 1_000_000, message.Size, message.Width, message.Height, message.FileName, message.Copy)));

    private static JsonObject Content(string kind, int file, long size, int width, int height, string name = "", string copy = "") => kind switch
    {
        "video" => Td.Make("messageVideo", ("video", Td.Make("video", ("file_name", name), ("video", FileOf(file, size, 0, copy))))),
        "audio" => Td.Make("messageAudio", ("audio", Td.Make("audio", ("file_name", name), ("audio", FileOf(file, size, 0, copy))))),
        "photo" => Td.Make("messagePhoto", ("photo", Td.Make("photo", ("sizes", new JsonArray(
            Td.Make("photoSize", ("type", "x"), ("photo", FileOf(file, size, 0)), ("width", width), ("height", height))))))),
        _ => Td.Make("messageDocument", ("document", Td.Make("document", ("file_name", name), ("document", FileOf(file, size, 0, copy))))),
    };

    private static JsonObject FileOf(int id, long size, long uploaded, string copy = "") => Td.Make("file", ("id", id), ("size", size),
        ("remote", Td.Make("remoteFile", ("unique_id", copy), ("uploaded_size", uploaded), ("is_uploading_completed", uploaded == size))));

    private static string Error(int code, string text) => Td.Make("error", ("code", code), ("message", text)).Text();

    public void Update(JsonObject update)
    {
        Verify(() => check?.Update(JsonDocument.Parse(update.Text()).RootElement));
        Push(update);
    }

    private void Push(JsonObject message)
    {
        if (dead) return;
        message["@client_id"] = client;
        inbox.Add(message.Text());
    }

    private void Verify(Action action)
    {
        try
        {
            action();
        }
        catch (Exception e)
        {
            Mismatch ??= e;
        }
    }
}
