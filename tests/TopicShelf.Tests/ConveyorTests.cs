using TopicShelf.Fakes;
using TopicShelf.Storage;
using TopicShelf.Telegram;
using TopicShelf.Work;

namespace TopicShelf.Tests;

/// <summary>Весь путь файла: из папки в группу и с диска долой. Файлы и папки настоящие, Telegram поддельный.</summary>
public abstract class LabTests : IAsyncLifetime
{
    private protected readonly Lab lab = new();

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await lab.DisposeAsync();

    private protected static FakeTopic Topic(FakeGroup group, string name) => group.Topics.Single(topic => topic.Name == name);

    private protected static string[] Names(FakeGroup group) => [.. group.Messages.Select(message => message.FileName)];
}

/// <summary>Обычный путь файла.</summary>
public sealed class ConveyorTests : LabTests
{
    [Fact]
    public async Task Files_go_to_their_categories_and_disappear_from_the_disk()
    {
        var group = await lab.StartWithGroup("Животные", "Коты", "Лисы");
        var cat = lab.Put(@"Животные\Коты\кот.mp4", "кот на видео");
        var fox = lab.Put(@"Животные\Лисы\Зима\лиса.jpg", "лиса зимой");
        var common = lab.Put(@"Животные\правила.txt", "правила группы");
        await Lab.Until(() => group.Messages.Count == 3 && !File.Exists(cat) && !File.Exists(fox) && !File.Exists(common), "три файла в группе и ни одного на диске");

        var byName = group.Messages.ToDictionary(message => message.FileName);
        Assert.Equal((Topic(group, "Коты").Id, "video", Lab.HashOf("кот на видео")), (byName["кот.mp4"].TopicId, byName["кот.mp4"].Kind, byName["кот.mp4"].Hash));
        // Картинки по умолчанию уходят файлом: сжатую копию вернуть было бы нельзя.
        Assert.Equal((Topic(group, "Лисы").Id, "document", Lab.HashOf("лиса зимой")), (byName["лиса.jpg"].TopicId, byName["лиса.jpg"].Kind, byName["лиса.jpg"].Hash));
        Assert.Equal(1, byName["правила.txt"].TopicId);
        await lab.Settle();
        Assert.Equal(3, group.Messages.Count);
        Assert.True(Directory.Exists(Path.Combine(lab.Root, @"Животные\Лисы\Зима")));
        Assert.All(lab.Engine.Ledger.All, delivery => Assert.Equal(DeliveryState.Finished, delivery.State));
    }

    [Fact]
    public async Task A_file_that_is_still_being_copied_is_not_touched()
    {
        var group = await lab.StartWithGroup("Животные", "Лисы");
        var fox = Path.Combine(lab.Root, @"Животные\Лисы\лиса.bin");
        await using (var copying = new FileStream(fox, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
        {
            for (var part = 0; part < 20; part++)
            {
                copying.Write(new byte[1000]);
                copying.Flush();
                await Task.Delay(50);
            }
            Assert.Empty(group.Messages);
        }
        await Lab.Until(() => !File.Exists(fox), "докопированный файл загружен");
        Assert.Equal(20_000, Assert.Single(group.Messages).Size);
    }

    [Fact]
    public async Task Pause_stops_everything_and_resume_continues()
    {
        lab.Server.FateOf = _ => new Fate.StopAt(3);
        var group = await lab.StartWithGroup("Животные", "Лисы");
        var fox = lab.Put(@"Животные\Лисы\лиса.txt", "лиса и лисята");
        await Lab.Until(() => lab.Server.Parts.GetValueOrDefault(fox) == 3, "отправка началась");
        lab.Engine.Conveyor.Pause();
        await Lab.Until(() => lab.Engine.Conveyor.View.Phase == Phase.Paused, "пауза");
        Assert.Equal(FileState.Waiting, lab.Item(fox)!.State);
        Assert.Empty(lab.Engine.Ledger.All);
        // На паузе файл свободен: его можно переименовать или убрать.
        File.Move(fox, fox = Path.Combine(lab.Root, @"Животные\Лисы\лисята.txt"));

        lab.Server.FateOf = _ => new Fate.Arrive();
        await Task.Delay(300);
        Assert.Empty(group.Messages);
        lab.Engine.Conveyor.Resume();
        await Lab.Until(() => !File.Exists(fox), "загрузка продолжилась");
        Assert.Equal(["лисята.txt"], Names(group));
    }

    [Fact]
    public async Task Hundreds_of_files_arrive_in_order_and_each_once()
    {
        var group = await lab.StartWithGroup("Животные", "Лисы");
        lab.Engine.Conveyor.Pause();
        for (var number = 1; number <= 200; number++) lab.Put($@"Животные\Лисы\лиса {number}.txt", $"лиса номер {number}");
        await Lab.Until(() => lab.Engine.Board.Items.Count == 200 && lab.Engine.Board.Items.Values.All(item => item.State == FileState.Waiting), "двести файлов в очереди");
        var finished = 0;
        lab.Engine.Conveyor.Finished += files => finished += files;
        lab.Engine.Conveyor.Resume();
        await Lab.Until(() => group.Messages.Count == 200 && lab.Engine.Board.Items.IsEmpty, "двести файлов в группе", seconds: 40);
        await lab.Settle();
        Assert.Equal(Enumerable.Range(1, 200).Select(number => $"лиса {number}.txt"), Names(group));
        Assert.Empty(Directory.GetFiles(lab.Root, "*", SearchOption.AllDirectories));
        Assert.Equal(200, finished);
    }

    [Fact]
    public async Task Captions_are_made_from_names_only_when_asked()
    {
        var group = lab.Server.AddGroup("Животные", "Лисы");
        await lab.Start(options => options with { Captions = true });
        await lab.Connect(group);
        lab.Put(@"Животные\Лисы\Зима\Лиса в снегу.mp4", "лиса");
        await Lab.Until(() => group.Messages.Count == 1, "видео загружено");
        Assert.Equal("Зима / Лиса в снегу", group.Messages[0].Caption);
    }
}

/// <summary>Аварии: программа закрылась, ответ потерялся, файл занят.</summary>
public sealed class CrashTests : LabTests
{
    [Fact]
    public async Task The_file_stays_until_telegram_confirms()
    {
        lab.Server.FateOf = _ => new Fate.LoseAnswer();
        var group = await lab.StartWithGroup("Животные", "Лисы");
        var fox = lab.Put(@"Животные\Лисы\лиса.txt", "лиса");
        await Lab.Until(() => group.Messages.Count == 1, "файл дошёл до сервера");
        await Task.Delay(500);
        Assert.True(File.Exists(fox));
        Assert.Equal(FileState.Sending, lab.Item(fox)!.State);
        Assert.Throws<IOException>(() => File.WriteAllText(fox, "подмена"));
    }

    [Fact]
    public async Task After_a_crash_a_delivered_file_is_recognized_and_not_sent_twice()
    {
        lab.Server.FateOf = _ => new Fate.LoseAnswer();
        var group = await lab.StartWithGroup("Животные", "Лисы");
        var fox = lab.Put(@"Животные\Лисы\лиса.txt", "лиса");
        await Lab.Until(() => group.Messages.Count == 1, "файл дошёл до сервера");
        await lab.Crash();
        Assert.True(File.Exists(fox));

        lab.Server.FateOf = _ => new Fate.Arrive();
        await lab.Start();
        await Lab.Until(() => !File.Exists(fox), "файл узнан и стёрт");
        await lab.Settle();
        Assert.Single(group.Messages);
        Assert.DoesNotContain("sendMessage", lab.Td.Asked);
        Assert.Equal(DeliveryState.Finished, lab.Engine.Ledger.All.Single().State);
    }

    [Fact]
    public async Task After_a_crash_an_undelivered_file_continues_from_the_same_place()
    {
        lab.Server.FateOf = _ => new Fate.StopAt(6000);
        var group = await lab.StartWithGroup("Животные", "Лисы");
        var fox = lab.Put(@"Животные\Лисы\лиса.bin", new string('f', 10_000));
        await Lab.Until(() => lab.Server.Parts.GetValueOrDefault(fox) == 6000, "часть файла загружена");
        await lab.Crash();
        Assert.True(File.Exists(fox));
        Assert.Empty(group.Messages);

        lab.Server.FateOf = _ => new Fate.Arrive();
        await lab.Start();
        await Lab.Until(() => !File.Exists(fox), "файл догружен и стёрт");
        await lab.Settle();
        Assert.Equal(Lab.HashOf(new string('f', 10_000)), Assert.Single(group.Messages).Hash);
    }

    [Fact]
    public async Task A_file_replaced_while_the_program_was_off_is_not_erased()
    {
        lab.Server.FateOf = _ => new Fate.LoseAnswer();
        var group = await lab.StartWithGroup("Животные", "Лисы");
        var fox = lab.Put(@"Животные\Лисы\лиса.txt", "лиса");
        await Lab.Until(() => group.Messages.Count == 1, "файл дошёл до сервера");
        await lab.Crash();

        // Другое содержимое того же размера и с той же датой: отличить можно, только прочитав файл.
        var changed = File.GetLastWriteTimeUtc(fox);
        File.WriteAllText(fox, "волк");
        File.SetLastWriteTimeUtc(fox, changed);
        lab.Server.FateOf = _ => new Fate.Arrive();
        await lab.Start();
        await Lab.Until(() => group.Messages.Count == 2 && !File.Exists(fox), "новый файл загружен сам по себе");
        Assert.Equal([Lab.HashOf("лиса"), Lab.HashOf("волк")], group.Messages.Select(message => message.Hash));
    }

    [Fact]
    public async Task A_file_held_by_a_player_is_erased_later_and_never_resent()
    {
        var group = await lab.StartWithGroup("Животные", "Лисы");
        var fox = lab.Put(@"Животные\Лисы\лиса.mp4", "лиса");
        using (new FileStream(fox, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            await Lab.Until(() => group.Messages.Count == 1, "файл загружен");
            await Task.Delay(700);
            Assert.True(File.Exists(fox));
            Assert.Equal(FileState.Erasing, lab.Item(fox)!.State);
        }
        await Lab.Until(() => !File.Exists(fox), "файл стёрт, когда его отпустили", seconds: 30);
        await lab.Settle();
        Assert.Single(group.Messages);
    }

    [Fact]
    public async Task A_file_that_could_not_be_erased_is_remembered_after_restart()
    {
        var group = await lab.StartWithGroup("Животные", "Лисы");
        var fox = lab.Put(@"Животные\Лисы\лиса.mp4", "лиса");
        using (new FileStream(fox, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            await Lab.Until(() => lab.Item(fox)?.State == FileState.Erasing, "файл загружен, но занят");
            await lab.Crash();
        }
        await lab.Start();
        await Lab.Until(() => !File.Exists(fox), "файл стёрт после перезапуска");
        await lab.Settle();
        Assert.Single(group.Messages);
    }

    [Fact]
    public async Task If_the_memory_cannot_be_written_nothing_is_erased()
    {
        var group = await lab.StartWithGroup("Животные", "Лисы");
        lab.Engine.Ledger.Dispose();
        var fox = lab.Put(@"Животные\Лисы\лиса.txt", "лиса");
        await Task.Delay(1000);
        Assert.True(File.Exists(fox));
        Assert.Empty(group.Messages);
    }

    [Fact]
    public async Task Signing_out_in_the_middle_loses_nothing()
    {
        lab.Server.FateOf = _ => new Fate.StopAt(3);
        var group = await lab.StartWithGroup("Животные", "Лисы");
        var fox = lab.Put(@"Животные\Лисы\лиса.txt", "лиса и лисята");
        await Lab.Until(() => lab.Server.Parts.GetValueOrDefault(fox) == 3, "отправка началась");
        await lab.Engine.Account.SignOut();
        await Lab.Until(() => lab.Engine.Conveyor.View.Phase == Phase.SignedOut, "вышли из аккаунта");
        Assert.True(File.Exists(fox));

        lab.Server.FateOf = _ => new Fate.Arrive();
        await lab.Engine.Account.SendPhone("+79990000000");
        await lab.Engine.Account.SendCode("12345");
        await Lab.Until(() => !File.Exists(fox), "после входа файл загружен");
        Assert.Single(group.Messages);
    }
}

/// <summary>Один и тот же файл не уходит дважды.</summary>
public sealed class DuplicateTests : LabTests
{
    [Fact]
    public async Task The_same_file_never_goes_to_the_same_category_twice()
    {
        var group = await lab.StartWithGroup("Животные", "Коты", "Лисы");
        lab.Put(@"Животные\Лисы\лиса.txt", "лиса");
        await Lab.Until(() => group.Messages.Count == 1, "первая загрузка");
        await lab.Settle();

        var again = lab.Put(@"Животные\Лисы\совсем другое имя.txt", "лиса");
        var elsewhere = lab.Put(@"Животные\Коты\лиса.txt", "лиса");
        await Lab.Until(() => lab.Item(again)?.State == FileState.Duplicate && !File.Exists(elsewhere), "повтор замечен, а в другую категорию файл ушёл");
        Assert.True(File.Exists(again));
        Assert.True(lab.Item(again)!.NeedsAttention);
        Assert.Equal(2, group.Messages.Count);

        // Программа помнит загруженное и после перезапуска.
        await lab.Crash();
        await lab.Start();
        await Lab.Until(() => lab.Item(again)?.State == FileState.Duplicate, "повтор замечен и после перезапуска");
        Assert.Equal(2, group.Messages.Count);

        Assert.True(await lab.Engine.Conveyor.EraseDuplicate(again));
        Assert.False(File.Exists(again));
    }

    [Fact]
    public async Task Two_copies_put_together_are_sent_once()
    {
        var group = await lab.StartWithGroup("Животные", "Лисы");
        lab.Put(@"Животные\Лисы\лиса.txt", "лиса");
        lab.Put(@"Животные\Лисы\лиса — копия.txt", "лиса");
        await Lab.Until(() => lab.Engine.Board.Items.Values.Any(item => item.State == FileState.Duplicate), "вторая копия замечена");
        await lab.Settle();
        Assert.Single(group.Messages);
    }

    [Fact]
    public async Task A_duplicate_can_be_sent_on_purpose()
    {
        var group = await lab.StartWithGroup("Животные", "Лисы");
        lab.Put(@"Животные\Лисы\1.txt", "лиса");
        await Lab.Until(() => group.Messages.Count == 1, "первая загрузка");
        var again = lab.Put(@"Животные\Лисы\2.txt", "лиса");
        await Lab.Until(() => lab.Item(again)?.State == FileState.Duplicate, "повтор замечен");
        lab.Engine.Conveyor.Force(again);
        await Lab.Until(() => group.Messages.Count == 2 && !File.Exists(again), "повтор загружен по просьбе");
    }

    [Fact]
    public async Task A_file_deleted_in_telegram_is_not_a_duplicate_anymore()
    {
        var group = await lab.StartWithGroup("Животные", "Лисы");
        lab.Put(@"Животные\Лисы\1.txt", "лиса");
        await Lab.Until(() => group.Messages.Count == 1, "первая загрузка");
        await lab.Settle();
        var again = lab.Put(@"Животные\Лисы\2.txt", "лиса");
        await Lab.Until(() => lab.Item(again)?.State == FileState.Duplicate, "повтор замечен");

        // Стереть повтор нельзя, если самого файла в группе уже нет: это была бы последняя копия.
        group.Messages.Clear();
        Assert.False(await lab.Engine.Conveyor.EraseDuplicate(again));
        Assert.True(File.Exists(again) || group.Messages.Count == 1);
        await Lab.Until(() => group.Messages.Count == 1 && !File.Exists(again), "файл загружен заново");
    }
}

/// <summary>Отказы, ограничения и отсутствие связи.</summary>
public sealed class ObstacleTests : LabTests
{
    [Fact]
    public async Task A_refused_file_stays_on_the_disk_and_does_not_hold_the_others()
    {
        lab.Server.FateOf = path => path.EndsWith("плохой.txt") ? new Fate.Refuse(400, "MEDIA_INVALID") : new Fate.Arrive();
        var group = await lab.StartWithGroup("Животные", "Лисы");
        var bad = lab.Put(@"Животные\Лисы\а плохой.txt", "плохой");
        var good = lab.Put(@"Животные\Лисы\б хороший.txt", "хороший");
        await Lab.Until(() => !File.Exists(good) && lab.Item(bad)?.State == FileState.Refused, "хороший загружен, плохой отложен");
        Assert.True(File.Exists(bad));

        lab.Server.FateOf = _ => new Fate.Arrive();
        lab.Engine.Conveyor.Retry(item => item.State == FileState.Refused);
        await Lab.Until(() => !File.Exists(bad), "со второго раза загружен и плохой");
        Assert.Equal(["б хороший.txt", "а плохой.txt"], Names(group));
    }

    [Fact]
    public async Task A_video_telegram_does_not_like_goes_as_a_plain_file()
    {
        var kinds = 0;
        lab.Server.FateOf = _ => ++kinds == 1 ? new Fate.Refuse(400, "VIDEO_CONTENT_TYPE_INVALID") : new Fate.Arrive();
        var group = await lab.StartWithGroup("Животные", "Лисы");
        var fox = lab.Put(@"Животные\Лисы\лиса.mp4", "лиса");
        await Lab.Until(() => !File.Exists(fox), "видео ушло файлом");
        Assert.Equal("document", Assert.Single(group.Messages).Kind);
    }

    [Fact]
    public async Task Telegrams_request_to_wait_is_respected()
    {
        var tries = 0;
        lab.Server.FateOf = _ => ++tries == 1 ? new Fate.Refuse(429, "Too Many Requests: retry after 60") : new Fate.Arrive();
        var group = await lab.StartWithGroup("Животные", "Лисы");
        var fox = lab.Put(@"Животные\Лисы\лиса.txt", "лиса");
        await Lab.Until(() => lab.Engine.Conveyor.View.Phase == Phase.Busy, "Telegram попросил подождать");
        Assert.Empty(group.Messages);
        Assert.True(File.Exists(fox));
        await Lab.Until(() => !File.Exists(fox), "после ожидания файл загружен");
        Assert.Equal(2, tries);
    }

    [Fact]
    public async Task Slow_mode_of_one_group_does_not_hold_another()
    {
        var slow = lab.Server.AddGroup("Медленная", "Лисы");
        (slow.Status, slow.SlowMode) = ("chatMemberStatusMember", true);
        var fast = lab.Server.AddGroup("Быстрая", "Лисы");
        lab.Server.FateOf = path => path.Contains("Медленная") ? new Fate.Refuse(429, "Too Many Requests: retry after 3000") : new Fate.Arrive();
        await lab.Start();
        await lab.Connect(slow);
        await lab.Connect(fast);
        var held = lab.Put(@"Медленная\Лисы\а.txt", "медленно");
        await Lab.Until(() => lab.Engine.Conveyor.View.Phase == Phase.Busy, "медленная группа просит подождать");
        var free = lab.Put(@"Быстрая\Лисы\б.txt", "быстро");
        await Lab.Until(() => !File.Exists(free), "в другую группу файл ушёл сразу");
        Assert.True(File.Exists(held));
        Assert.False(lab.Item(held)!.NeedsAttention);
    }

    [Fact]
    public async Task When_rights_return_blocked_files_go_by_themselves()
    {
        var group = lab.Server.AddGroup("Чужая", "Лисы");
        group.Status = "chatMemberStatusMember";
        group.Permissions.Remove("can_send_documents");
        await lab.Start();
        await lab.Connect(group);
        var fox = lab.Put(@"Чужая\Лисы\лиса.txt", "лиса");
        await Lab.Until(() => lab.Item(fox)?.State == FileState.Blocked, "файлы в группе запрещены");
        Assert.Equal(RefusalReason.NoRights, lab.Item(fox)!.Refusal!.Reason);
        group.Permissions.Add("can_send_documents");
        lab.Td.Announce(group);
        await Lab.Until(() => !File.Exists(fox), "разрешили — файл ушёл сам", seconds: 10);
    }

    [Fact]
    public async Task Unfit_files_are_left_alone_with_a_reason()
    {
        lab.Server.Premium = false;
        var group = await lab.StartWithGroup("Животные", "Лисы");
        var empty = lab.Put(@"Животные\Лисы\пустой.txt", "");
        var link = lab.Put(@"Животные\Лисы\лиса.lnk", "ярлык");
        var big = lab.Put(@"Животные\Лисы\большой.bin", "x");
        // Разрежённый файл: занимает на диске пару килобайт, а размер у него больше двух гигабайт.
        await using (var file = new FileStream(big, FileMode.Open)) MakeSparse(file, Conveyor.PlainLimit + 1);
        await Lab.Until(() => lab.Item(big)?.State == FileState.TooBig && lab.Item(empty)?.State == FileState.Empty && lab.Item(link)?.State == FileState.Shortcut, "все три отложены");
        Assert.Empty(group.Messages);
        Assert.All((string[])[empty, link, big], path => Assert.True(File.Exists(path) && lab.Item(path)!.NeedsAttention));
    }

    private static void MakeSparse(FileStream file, long length)
    {
        using var made = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("fsutil.exe", $"sparse setflag \"{file.Name}\"") { CreateNoWindow = true, RedirectStandardOutput = true });
        made!.WaitForExit();
        file.SetLength(length);
    }

    [Fact]
    public async Task Without_a_connection_files_wait_for_it()
    {
        var group = await lab.StartWithGroup("Животные", "Лисы");
        lab.Td.SetOnline(false);
        var fox = lab.Put(@"Животные\Лисы\лиса.txt", "лиса");
        await Lab.Until(() => lab.Item(fox)?.State == FileState.Waiting && lab.Engine.Conveyor.View.Phase == Phase.Offline, "ждём связи");
        await Task.Delay(300);
        Assert.Empty(group.Messages);
        lab.Td.SetOnline(true);
        await Lab.Until(() => !File.Exists(fox), "связь вернулась, файл ушёл");
    }

    [Fact]
    public async Task Nothing_happens_without_a_main_folder()
    {
        await lab.StartWithGroup("Животные", "Лисы");
        Directory.Move(lab.Root, lab.Root + " отключён");
        await Lab.Until(() => lab.Engine.Conveyor.View.Phase == Phase.NoRoot, "папки нет на месте");
        Directory.Move(lab.Root + " отключён", lab.Root);
        await Lab.Until(() => lab.Engine.Conveyor.View.Phase == Phase.Idle, "папка вернулась");
        Assert.False(lab.Engine.Options.Current.Groups.Single().Topics.Single(topic => topic.Folder == "Лисы").Hidden);
    }
}
