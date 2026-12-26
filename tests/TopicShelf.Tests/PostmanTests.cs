using System.Text.Json;
using TopicShelf.Fakes;
using TopicShelf.Files;
using TopicShelf.Storage;
using TopicShelf.Telegram;
using TopicShelf.Work;

namespace TopicShelf.Tests;

public sealed class PostmanTests : IAsyncLifetime
{
    private readonly TempFolder temp = new();
    private readonly FakeServer server = new(TimeProvider.System) { SignedIn = true };
    private readonly FakeTdlib td;
    private readonly Account account;
    private readonly Postman postman;
    private readonly FakeGroup group;
    private readonly FakeTopic foxes;
    private readonly List<JsonElement> sent = [];

    public PostmanTests()
    {
        td = new FakeTdlib(server, new OfficialScheme());
        td.Override = request =>
        {
            if (request.Type() == "sendMessage") sent.Add(request);
            return null;
        };
        var client = new TdClient(td);
        var secrets = new SecretStore(temp["secrets.bin"], new ReversingCipher());
        secrets.Update(known => known with { ApiId = 1, ApiHash = "a" });
        account = new Account(client, secrets, temp["account"], new DeviceInfo("Windows 11", "", "1.0"));
        postman = new Postman(client, account, new Groups(client), stall: TimeSpan.FromSeconds(1.5));
        group = server.AddGroup("Животные", "Лисы");
        foxes = group.Topics[1];
    }

    public async Task InitializeAsync()
    {
        account.Start();
        await account.State.When(state => state is SignIn.Ready).WaitAsync(TimeSpan.FromSeconds(5));
    }

    private Parcel Fox(ParcelKind kind = ParcelKind.Document, string content = "лиса")
    {
        var path = temp.File("лиса.bin", content);
        return new Parcel { ChatId = group.ChatId, TopicId = foxes.Id, Path = path, Size = new FileInfo(path).Length, Kind = kind };
    }

    private sealed class Watcher(Action<long> progress, Action givingUp) : ISendWatcher
    {
        public void Progress(long done) => progress(done);
        public void GivingUp() => givingUp();
    }

    private Task<SendResult> Send(Parcel parcel, Action<long>? progress = null, CancellationToken stop = default, Action? givingUp = null) =>
        postman.Send(parcel, new Watcher(progress ?? (_ => { }), givingUp ?? (() => { })), stop).WaitAsync(TimeSpan.FromSeconds(10));

    [Fact]
    public async Task Delivers_a_file_to_its_category()
    {
        var parcel = Fox();
        var result = Assert.IsType<SendResult.Sent>(await Send(parcel));
        var message = Assert.Single(group.Messages);
        Assert.Equal((message.Id, message.Size), (result.MessageId, result.StoredSize));
        Assert.Equal((foxes.Id, "document", Lab.HashOf("лиса")), (message.TopicId, message.Kind, message.Hash));

        var request = Assert.Single(sent);
        Assert.True(request.Obj("options")!.Value.Bool("disable_notification"));
        // Telegram не должен угадывать, что внутри файла: иначе он может его пережать.
        Assert.True(request.Obj("input_message_content")!.Value.Obj("document")!.Value.Bool("disable_content_type_detection"));
    }

    [Fact]
    public async Task Describes_video_photo_and_music_as_the_scheme_requires()
    {
        var cover = new Cover(temp.File("cover.jpg"), 320, 180);
        await Send(Fox(ParcelKind.Video) with { Width = 1920, Height = 1080, Seconds = 12, Cover = cover, Caption = "Лиса" });
        await Send(Fox(ParcelKind.Photo) with { Width = 1280, Height = 960, Caption = "Лиса" });
        await Send(Fox(ParcelKind.Audio) with { Seconds = 100, Title = "Песня", Performer = "Певец", Cover = cover });
        Assert.Equal(["video", "photo", "audio"], group.Messages.Select(message => message.Kind));
        Assert.Equal(["Лиса", "Лиса", ""], group.Messages.Select(message => message.Caption));
        var video = sent[0].Obj("input_message_content")!.Value.Obj("video")!.Value;
        Assert.True(video.Bool("supports_streaming"));
        Assert.Equal((1920, 1080, 12), (video.Int("width"), video.Int("height"), video.Int("duration")));
    }

    [Fact]
    public async Task Sends_to_the_common_feed_when_there_are_no_categories()
    {
        group.Forum = false;
        await Send(Fox() with { TopicId = 0 });
        Assert.Equal(0, Assert.Single(group.Messages).TopicId);
        Assert.False(sent[0].TryGetProperty("topic_id", out _));
    }

    [Fact]
    public async Task Reports_refusals_both_early_and_late()
    {
        server.FateOf = _ => new Fate.Refuse(400, "Not enough rights to send documents to the chat", AtOnce: true);
        Assert.Equal(RefusalReason.NoRights, Assert.IsType<SendResult.Refused>(await Send(Fox())).Refusal.Reason);
        server.FateOf = _ => new Fate.Refuse(429, "Too Many Requests", RetryAfter: 40);
        var late = Assert.IsType<SendResult.Refused>(await Send(Fox())).Refusal;
        Assert.Equal((RefusalReason.Busy, TimeSpan.FromSeconds(40)), (late.Reason, late.RetryAfter));
        Assert.Empty(group.Messages);
    }

    [Fact]
    public async Task Pause_stops_the_upload_and_it_continues_from_the_same_place()
    {
        var parcel = Fox(content: new string('л', 5000));
        server.FateOf = _ => new Fate.StopAt(4000);
        using var pause = new CancellationTokenSource();
        var sending = Send(parcel, done =>
        {
            if (done == 4000) pause.Cancel();
        }, pause.Token);
        Assert.IsType<SendResult.Stopped>(await sending);
        Assert.Empty(group.Messages);

        server.FateOf = _ => new Fate.Arrive();
        server.BytesPerSecond = 100_000;
        var progress = new List<long>();
        Assert.IsType<SendResult.Sent>(await Send(parcel, progress.Add));
        Assert.Equal(4000, progress.First(done => done > 0));
    }

    [Fact]
    public async Task Pause_does_not_cancel_a_file_that_is_already_uploaded()
    {
        using var pause = new CancellationTokenSource();
        var parcel = Fox();
        // Пауза нажата, когда файл уже целиком на сервере: ждём ответа, а не отправляем потом ещё раз.
        var result = await Send(parcel, done =>
        {
            if (done == parcel.Size) pause.Cancel();
        }, pause.Token);
        Assert.IsType<SendResult.Sent>(result);
        Assert.Single(group.Messages);
    }

    [Fact]
    public async Task A_cancelled_upload_never_counts_even_if_telegram_accepted_it_at_that_very_moment()
    {
        var parcel = Fox();
        var steps = new List<string>();
        server.FateOf = _ => new Fate.StopAt(3);
        td.Override = request =>
        {
            if (request.Type() != "deleteMessages") return null;
            steps.Add("отмена");
            // Файл дошёл, и ответ об успехе отправлен, но TDLib тут же удаляет это сообщение: его просили отменить.
            var message = server.Accept(group, foxes.Id, "document", parcel.Path, "", 0, 0);
            td.Update(Td.Make("updateMessageSendSucceeded", ("old_message_id", request.List("message_ids").Single().GetInt64()),
                ("message", Td.Make("message", ("id", message.Id)))));
            group.Messages.Clear();
            return null;
        };
        using var pause = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        Assert.IsType<SendResult.Stopped>(await Send(parcel, stop: pause.Token, givingUp: () => steps.Add("вычеркнули")));
        // Сначала программа вычёркивает отправку у себя и только потом отменяет: иначе после сбоя она приняла бы её за удачную.
        Assert.Equal(["вычеркнули", "отмена"], steps);
    }

    [Fact]
    public async Task A_frozen_upload_is_cancelled()
    {
        server.FateOf = _ => new Fate.StopAt(3);
        var gaveUp = false;
        Assert.IsType<SendResult.Stopped>(await Send(Fox(), givingUp: () => gaveUp = true));
        Assert.True(gaveUp);
    }

    [Fact]
    public async Task Waits_patiently_while_there_is_no_connection()
    {
        server.FateOf = _ => new Fate.StopAt(3);
        td.SetOnline(false);
        using var enough = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        Assert.IsType<SendResult.Stopped>(await Send(Fox(), stop: enough.Token));
    }

    [Fact]
    public async Task When_the_answer_is_lost_the_outcome_is_unknown_and_the_file_can_be_found()
    {
        server.FateOf = _ => new Fate.LoseAnswer();
        var parcel = Fox();
        Assert.IsType<SendResult.Unknown>(await Send(parcel, givingUp: () => Assert.Fail("Загруженный файл отменять нельзя")));
        // Искать можно только в новом сеансе: старый мог бы удалить сообщение вслед за отменой.
        await account.State.When(state => state is SignIn.Ready).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, td.Opened);

        var delivery = Record(parcel, begun: DateTimeOffset.UtcNow.AddMinutes(-1));
        Assert.Equal(group.Messages.Single().Id, (await postman.Find(delivery, new HashSet<long>()))!.MessageId);
        // Сообщение, которое программа уже знает, — это другая доставка.
        Assert.Null(await postman.Find(delivery, new HashSet<long> { group.Messages.Single().Id }));
        // Сообщение, которое старше отправки, — тоже.
        Assert.Null(await postman.Find(delivery with { Begun = DateTimeOffset.UtcNow.AddHours(1) }, new HashSet<long>()));
        Assert.Null(await postman.Find(delivery with { Stamp = delivery.Stamp with { Size = 1 } }, new HashSet<long>()));
    }

    [Fact]
    public async Task Finds_a_file_behind_newer_messages()
    {
        var parcel = Fox(content: "та самая лиса");
        await Send(parcel);
        for (var number = 0; number < 12; number++) await Send(Fox(content: $"другая лиса {number:000000}"));
        Assert.Equal(group.Messages[0].Id, (await postman.Find(Record(parcel, DateTimeOffset.UtcNow.AddMinutes(-1)), new HashSet<long>()))!.MessageId);
    }

    [Fact]
    public async Task Only_the_very_same_file_is_recognized()
    {
        // Та же длина, та же категория, то же время, но имя другое: это чужой файл.
        var parcel = Fox();
        server.Accept(group, foxes.Id, "document", temp.File("снимок с телефона.bin", "волк"), "", 0, 0);
        Assert.Null(await postman.Find(Record(parcel, DateTimeOffset.UtcNow.AddMinutes(-1)), new HashSet<long>()));

        // У сжатого фото ни имени, ни размера файла нет. Такое же по размерам мог прислать и телефон.
        await Send(Fox(ParcelKind.Photo) with { Width = 1280, Height = 960 });
        Assert.Null(await postman.Find(Record(parcel, DateTimeOffset.UtcNow.AddMinutes(-1)) with { Kind = ParcelKind.Photo, Width = 1280, Height = 960 }, new HashSet<long>()));
    }

    [Fact]
    public async Task Its_own_unsent_message_is_not_mistaken_for_a_delivered_one()
    {
        var parcel = Fox();
        server.FateOf = _ => new Fate.Refuse(500, "Failed to read file part");
        Assert.Equal(RefusalReason.Network, Assert.IsType<SendResult.Refused>(await Send(parcel)).Refusal.Reason);
        Assert.Null(await postman.Find(Record(parcel, DateTimeOffset.UtcNow.AddMinutes(-1)), new HashSet<long>()));
        Assert.Empty(group.Messages);
    }

    [Fact]
    public async Task A_late_answer_about_another_chat_does_not_count()
    {
        server.FateOf = _ => new Fate.StopAt(3);
        var sending = Send(Fox());
        await Task.Delay(200);
        // Временные номера в разных чатах совпадают запросто.
        td.Update(Td.Make("updateMessageSendSucceeded", ("old_message_id", 1), ("message", Td.Make("message", ("id", 5L << 20), ("chat_id", group.ChatId - 1)))));
        Assert.IsType<SendResult.Stopped>(await sending);
    }

    [Fact]
    public async Task A_group_is_met_before_it_is_asked_about_anything()
    {
        // Свежий сеанс: библиотека не знает ни одного чата, и группа к тому же в архиве.
        group.Archived = true;
        Assert.IsType<SendResult.Sent>(await Send(Fox()));
        await account.Restart();
        await account.State.When(state => state is SignIn.Ready).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(await postman.Exists(group.ChatId, group.Messages.Single().Id));
        Assert.Equal(400, (await Assert.ThrowsAsync<TdError>(() => postman.Exists(-1_000_000_000_777, 1 << 20))).Code);
    }

    [Fact]
    public async Task A_failed_question_is_not_an_answer()
    {
        await Send(Fox());
        var id = group.Messages.Single().Id;
        td.Override = request => request.Type() is "getMessage" or "searchChatMessages" ? """{"@type":"error","code":400,"message":"INPUT_FETCH_ERROR"}""" : null;
        await Assert.ThrowsAsync<TdError>(() => postman.Exists(group.ChatId, id));
        await Assert.ThrowsAsync<TdError>(() => postman.Confirm(group.ChatId, foxes.Id, id));
    }

    [Fact]
    public async Task When_the_record_cannot_be_crossed_out_the_upload_is_not_cancelled()
    {
        server.FateOf = _ => new Fate.StopAt(3);
        var parcel = Fox();
        Assert.IsType<SendResult.Unknown>(await Send(parcel, givingUp: () => throw new IOException("нет места")));
        Assert.DoesNotContain("deleteMessages", td.Asked);
        Assert.Contains("close", td.Asked);
    }

    [Fact]
    public async Task Signing_out_in_the_middle_leaves_the_outcome_unknown()
    {
        server.FateOf = _ => new Fate.StopAt(3);
        var sending = Send(Fox());
        await Task.Delay(100);
        await account.SignOut();
        Assert.IsType<SendResult.Unknown>(await sending);
    }

    [Fact]
    public async Task Knows_whether_a_message_still_exists()
    {
        await Send(Fox());
        var id = group.Messages.Single().Id;
        Assert.True(await postman.Exists(group.ChatId, id));
        Assert.True(await postman.Confirm(group.ChatId, foxes.Id, id));
        Assert.False(await postman.Confirm(group.ChatId, 1, id));
        for (var number = 0; number < 9; number++) await Send(Fox());
        Assert.True(await postman.Confirm(group.ChatId, foxes.Id, id));
        group.Messages.Clear();
        Assert.False(await postman.Exists(group.ChatId, id));
        Assert.False(await postman.Confirm(group.ChatId, foxes.Id, id));
    }

    private Delivery Record(Parcel parcel, DateTimeOffset begun) => new()
    {
        Id = "1", ChatId = parcel.ChatId, TopicId = parcel.TopicId, Path = parcel.Path, Hash = "", Kind = ParcelKind.Document,
        Stamp = new FileStamp("", parcel.Size, default), Begun = begun,
    };

    public Task DisposeAsync()
    {
        temp.Dispose();
        Assert.Null(td.Mismatch);
        return Task.CompletedTask;
    }
}
