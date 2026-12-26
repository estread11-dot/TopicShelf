using System.Security.AccessControl;
using System.Security.Principal;
using TopicShelf.Fakes;
using TopicShelf.Files;
using TopicShelf.Storage;
using TopicShelf.Telegram;
using TopicShelf.Work;

namespace TopicShelf.Tests;

/// <summary>Файл не стирается, пока нет полной уверенности, что он в группе.</summary>
public sealed class ErasingSafetyTests : LabTests
{
    private const string Folder = @"Животные\Лисы\";

    /// <summary>Время, за которое программа успела бы сделать лишнее.</summary>
    private static Task Quiet() => Task.Delay(1200);

    [Fact]
    public async Task A_failed_upload_is_not_taken_for_a_delivered_one()
    {
        var tries = 0;
        lab.Server.FateOf = _ => ++tries == 1 ? new Fate.Refuse(500, "Failed to read file part") : new Fate.Arrive();
        var group = await lab.StartWithGroup("Животные", "Лисы");
        var fox = lab.Put(Folder + "лиса.txt", "лиса");
        await Lab.Until(() => !File.Exists(fox), "файл загружен со второй попытки", seconds: 30);
        Assert.Equal(Lab.HashOf("лиса"), Assert.Single(group.Messages).Hash);
    }

    [Fact]
    public async Task The_last_copy_is_not_erased_when_the_message_was_deleted()
    {
        var group = await lab.StartWithGroup("Животные", "Лисы");
        var fox = lab.Put(Folder + "лиса.mp4", "лиса");
        using (new FileStream(fox, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            await Lab.Until(() => lab.Item(fox)?.State == FileState.Erasing, "файл загружен, но занят плеером");
            lock (lab.Server.Gate) group.Messages.Clear();
        }
        await Lab.Until(() => !File.Exists(fox), "файл загружен заново и только потом стёрт", seconds: 30);
        Assert.Equal(Lab.HashOf("лиса"), Assert.Single(group.Messages).Hash);
    }

    [Fact]
    public async Task Without_a_connection_nothing_is_erased_on_trust()
    {
        await lab.StartWithGroup("Животные", "Лисы");
        var fox = lab.Put(Folder + "лиса.mp4", "лиса");
        using (new FileStream(fox, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            await Lab.Until(() => lab.Item(fox)?.State == FileState.Erasing, "файл загружен, но занят плеером");
            lab.Td.SetOnline(false);
        }
        await Quiet();
        Assert.True(File.Exists(fox));
        lab.Td.SetOnline(true);
        await Lab.Until(() => !File.Exists(fox), "связь вернулась, файл проверен и стёрт", seconds: 30);
    }

    [Fact]
    public async Task When_telegram_stored_something_else_the_file_stays_forever_and_is_not_a_duplicate()
    {
        lab.Server.FateOf = _ => new Fate.Spoil("не то");
        var group = await lab.StartWithGroup("Животные", "Лисы");
        var fox = lab.Put(Folder + "лиса.mp4", "лиса");
        await Lab.Until(() => lab.Item(fox)?.State == FileState.Mismatch, "размер не совпал");
        await lab.Crash();
        await lab.Start();
        await Lab.Until(() => lab.Item(fox)?.State == FileState.Mismatch, "после перезапуска программа помнит об этом");
        await Quiet();
        Assert.True(File.Exists(fox));
        Assert.Single(group.Messages);
        Assert.False(await lab.Engine.Conveyor.EraseDuplicate(fox));
        Assert.True(File.Exists(fox));
    }
}

/// <summary>В группу попадает именно то, что лежит на диске.</summary>
public sealed class ContentSafetyTests : LabTests
{
    private const string Folder = @"Животные\Лисы\";

    [Fact]
    public async Task Another_file_with_the_same_path_and_date_is_sent_as_itself()
    {
        var group = await lab.StartWithGroup("Животные", "Лисы");
        var fox = lab.Put(Folder + "сейф.bin", "лиса");
        var date = File.GetLastWriteTimeUtc(fox);
        await Lab.Until(() => !File.Exists(fox), "первый файл загружен");

        // Библиотека узнаёт файлы по пути и дате. Если дату не сдвинуть, она отправит прежний.
        var dates = new Dictionary<DateTime, string> { [date] = "лиса" };
        lab.Server.FateOf = path => dates.TryGetValue(File.GetLastWriteTimeUtc(path), out var old) ? new Fate.Spoil(old) : new Fate.Arrive();
        lab.Put(Folder + "сейф.bin", "волк");
        File.SetLastWriteTimeUtc(fox, date);
        await Lab.Until(() => !File.Exists(fox), "второй файл загружен", seconds: 30);
        Assert.Equal([Lab.HashOf("лиса"), Lab.HashOf("волк")], group.Messages.Select(message => message.Hash));
    }

    [Fact]
    public async Task If_telegram_answers_with_an_earlier_file_the_new_one_stays()
    {
        var group = await lab.StartWithGroup("Животные", "Лисы");
        var fox = lab.Put(Folder + "лиса.bin", "лиса");
        await Lab.Until(() => !File.Exists(fox), "первый файл загружен");
        // Размер тот же, а внутри прежнее содержимое: выдаёт только постоянный номер файла в Telegram.
        lab.Server.FateOf = _ => new Fate.Spoil("лиса");
        var wolf = lab.Put(Folder + "волк.bin", "волк");
        await Lab.Until(() => lab.Item(wolf)?.State == FileState.Mismatch, "подмена замечена");
        Assert.True(File.Exists(wolf));
        Assert.Equal(2, group.Messages.Count);
    }

    [Fact]
    public async Task A_compressed_photo_is_not_a_copy_of_the_original()
    {
        var group = lab.Server.AddGroup("Животные", "Лисы");
        await lab.Start(options => options with { Photos = PhotoMode.AsPhoto });
        await lab.Connect(group);
        var fox = lab.Put(Folder + "лиса.jpg", "лиса");
        await Lab.Until(() => !File.Exists(fox), "фото загружено сжатым");
        lab.Put(Folder + "лиса.jpg", "лиса");
        await Lab.Until(() => lab.Item(fox)?.State == FileState.Duplicate, "пока фото сжимаются, это повтор");

        lab.Engine.Options.Update(options => options with { Photos = PhotoMode.AsFile });
        Assert.False(await lab.Engine.Conveyor.EraseDuplicate(fox));
        await Lab.Until(() => !File.Exists(fox), "оригинал загружен файлом", seconds: 30);
        Assert.Equal(["photo", "document"], group.Messages.Select(message => message.Kind));
    }

    [Fact]
    public void An_unreadable_folder_is_not_considered_empty()
    {
        using var temp = new TempFolder();
        var closed = Directory.CreateDirectory(temp["закрытая"]);
        Assert.True(Scanner.IsEmpty(temp.Path));
        var me = WindowsIdentity.GetCurrent().User!;
        var rule = new FileSystemAccessRule(me, FileSystemRights.ListDirectory, AccessControlType.Deny);
        var security = closed.GetAccessControl();
        security.AddAccessRule(rule);
        closed.SetAccessControl(security);
        try
        {
            Assert.False(Scanner.IsEmpty(temp.Path));
        }
        finally
        {
            security.RemoveAccessRule(rule);
            closed.SetAccessControl(security);
        }
        temp.File(@"закрытая\desktop.ini");
        Assert.True(Scanner.IsEmpty(temp.Path));
        temp.File(@"закрытая\лиса.jpg");
        Assert.False(Scanner.IsEmpty(temp.Path));
        Assert.False(Scanner.IsEmpty(temp["нет такой"]));
    }
}

/// <summary>После сбоя и перезапуска вторая копия не отправляется.</summary>
public sealed class RestartSafetyTests : LabTests
{
    private const string Folder = @"Животные\Лисы\";

    /// <summary>Время, за которое программа успела бы сделать лишнее.</summary>
    private static Task Quiet() => Task.Delay(1200);

    [Fact]
    public async Task Right_after_a_start_duplicates_are_still_recognized()
    {
        var group = await lab.StartWithGroup("Животные", "Лисы");
        var fox = lab.Put(Folder + "лиса.txt", "лиса");
        await Lab.Until(() => !File.Exists(fox), "файл загружен");
        await lab.Crash();
        lab.Put(Folder + "лиса.txt", "лиса");
        await lab.Start();
        await Lab.Until(() => lab.Item(fox)?.State == FileState.Duplicate, "повтор узнан сразу после запуска");
        await Quiet();
        Assert.Single(group.Messages);
        Assert.DoesNotContain("sendMessage", lab.Td.Asked);
    }

    [Fact]
    public async Task Equal_message_numbers_in_two_groups_do_not_confuse_the_search()
    {
        var birds = lab.Server.AddGroup("Птицы", "Совы");
        var group = await lab.StartWithGroup("Животные", "Лисы");
        await lab.Connect(birds);
        var owl = lab.Put(@"Птицы\Совы\сова.txt", "сова");
        await Lab.Until(() => !File.Exists(owl), "первый файл загружен");

        lab.Server.FateOf = _ => new Fate.LoseAnswer();
        var fox = lab.Put(Folder + "лиса.txt", "лиса");
        await Lab.Until(() => group.Messages.Count == 1, "второй файл дошёл, а ответ потерялся");
        Assert.Equal(birds.Messages.Single().Id, group.Messages.Single().Id);
        await lab.Crash();
        lab.Server.FateOf = _ => new Fate.Arrive();
        await lab.Start();
        await Lab.Until(() => !File.Exists(fox), "файл узнан и стёрт");
        await Quiet();
        Assert.Single(group.Messages);
    }

    [Fact]
    public async Task A_wrong_clock_does_not_hide_a_delivered_file()
    {
        await using var late = new Lab(clockError: TimeSpan.FromHours(3));
        late.Server.FateOf = _ => new Fate.LoseAnswer();
        var group = await late.StartWithGroup("Животные", "Лисы");
        var fox = late.Put(Folder + "лиса.txt", "лиса");
        await Lab.Until(() => group.Messages.Count == 1, "файл дошёл, а ответ потерялся");
        await late.Crash();
        late.Server.FateOf = _ => new Fate.Arrive();
        await late.Start();
        await Lab.Until(() => !File.Exists(fox), "файл узнан и стёрт");
        await Quiet();
        Assert.Single(group.Messages);
    }

    [Fact]
    public async Task While_telegram_cannot_tell_the_file_is_neither_resent_nor_erased()
    {
        lab.Server.FateOf = _ => new Fate.LoseAnswer();
        var group = await lab.StartWithGroup("Животные", "Лисы");
        var fox = lab.Put(Folder + "лиса.txt", "лиса");
        await Lab.Until(() => group.Messages.Count == 1, "файл дошёл, а ответ потерялся");
        await lab.Crash();
        lab.Server.FateOf = _ => new Fate.Arrive();
        await lab.Start();
        lab.Td.Override = request => request.Type() == "getForumTopicHistory" ? """{"@type":"error","code":400,"message":"INPUT_FETCH_ERROR"}""" : null;
        var wolf = lab.Put(Folder + "волк.txt", "волк");
        await Lab.Until(() => !File.Exists(wolf), "остальные файлы при этом идут", seconds: 30);
        await Quiet();
        Assert.True(File.Exists(fox));
        Assert.Equal(2, group.Messages.Count);

        lab.Td.Override = _ => null;
        await Lab.Until(() => !File.Exists(fox), "Telegram ответил, файл узнан и стёрт", seconds: 40);
        Assert.Equal(2, group.Messages.Count);
    }
}

/// <summary>Очередь слушается пользователя и не застревает.</summary>
public sealed class QueueSafetyTests : LabTests
{
    /// <summary>Записывает, что его просили отправить, и ничего не отправляет.</summary>
    private sealed class SilentPostman : IPostman
    {
        public List<Parcel> Asked { get; } = [];

        public Task<SendResult> Send(Parcel parcel, ISendWatcher watcher, CancellationToken stop)
        {
            Asked.Add(parcel);
            return Task.FromResult<SendResult>(new SendResult.Unknown());
        }

        public Task<bool> Exists(long chatId, long messageId) => Task.FromResult(false);
        public Task<bool> Confirm(long chatId, int topicId, long messageId) => Task.FromResult(false);
        public Task<SendResult.Sent?> Find(Delivery delivery, IReadOnlySet<long> known) => Task.FromResult<SendResult.Sent?>(null);
    }

    [Fact]
    public async Task A_file_of_a_removed_group_is_not_sent_even_if_it_was_already_in_the_queue()
    {
        var birds = lab.Server.AddGroup("Птицы");
        var group = await lab.StartWithGroup("Животные", "Лисы");
        await lab.Connect(birds);
        var (clock, postman) = (new HandTime(), new SilentPostman());
        var board = new Board(clock);
        var conveyor = new Conveyor(lab.Engine.Options, lab.Engine.Account, lab.Engine.Librarian, board, lab.Engine.Ledger, postman, new PlainMedia(), lab.Engine.Thumbs, lab.Paths, clock);
        var fox = new FileInfo(lab.Put("лиса.txt", "лиса"));
        void Queue()
        {
            var found = new ScannedFile(new FoundFile(fox.FullName, fox.Length, fox.LastWriteTimeUtc), new Shelf(group.ChatId, Topic(group, "Лисы").Id, "Животные", "Лисы"), FolderIssue.None);
            board.Apply([found], new Dictionary<string, Delivery>());
            clock.Pass(TimeSpan.FromSeconds(5));
            board.Apply([found], new Dictionary<string, Delivery>());
            Assert.Equal(FileState.Waiting, board.Items[fox.FullName].State);
        }

        Queue();
        Assert.True(await conveyor.Step(default));
        Assert.Single(postman.Asked);

        lab.Engine.Ledger.Drop(lab.Engine.Ledger.All.Single().Id);
        await lab.Engine.Librarian.RemoveGroup(group.ChatId);
        Queue();
        Assert.True(await conveyor.Step(default));
        Assert.Single(postman.Asked);
        Assert.True(fox.Exists);
        Assert.Empty(board.Items);
    }

    [Fact]
    public async Task A_stubborn_group_does_not_hold_the_others()
    {
        var stubborn = lab.Server.AddGroup("А. Упрямая", "Лисы");
        var birds = lab.Server.AddGroup("Птицы");
        await lab.Start();
        await lab.Connect(stubborn);
        await lab.Connect(birds);
        lab.Td.Override = request => request.Type() == "getForumTopics" && request.Long("chat_id") == stubborn.ChatId ? """{"@type":"error","code":400,"message":"UNKNOWN"}""" : null;
        lab.Engine.Librarian.MarkStale(stubborn.ChatId);
        var owl = lab.Put(@"Птицы\Совы\сова.txt", "сова");
        await Lab.Until(() => !File.Exists(owl), "новая категория соседней группы создана и файл загружен", seconds: 40);
        Assert.Equal("сова.txt", Assert.Single(birds.Messages).FileName);
    }

    [Fact]
    public void Pauses_do_not_depend_on_the_clock_of_the_computer()
    {
        var clock = new JumpingClock();
        var steady = new SteadyTime(clock);
        var before = steady.GetUtcNow();
        clock.Set(before.AddHours(-5));
        Assert.InRange((steady.GetUtcNow() - before).TotalSeconds, 0, 5);
        clock.Set(before.AddDays(3));
        Assert.InRange((steady.GetUtcNow() - before).TotalSeconds, 0, 5);
    }

    private sealed class JumpingClock : TimeProvider
    {
        private DateTimeOffset now = DateTimeOffset.UtcNow;
        public void Set(DateTimeOffset value) => now = value;
        public override DateTimeOffset GetUtcNow() => now;
    }
}
