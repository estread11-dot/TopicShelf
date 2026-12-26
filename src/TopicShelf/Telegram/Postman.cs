using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using TopicShelf.Work;

namespace TopicShelf.Telegram;

/// <summary>Чем файл станет в Telegram.</summary>
public enum ParcelKind { Document, Video, Photo, Audio }

public sealed record Cover(string Path, int Width, int Height);

/// <summary>Файл, готовый к отправке, и то, что о нём надо сообщить Telegram.</summary>
public sealed record Parcel
{
    public required long ChatId { get; init; }

    /// <summary>Номер категории. Ноль, если в группе их нет.</summary>
    public required int TopicId { get; init; }

    public required string Path { get; init; }
    public required long Size { get; init; }
    public ParcelKind Kind { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    public int Seconds { get; init; }
    public string Title { get; init; } = "";
    public string Performer { get; init; } = "";
    public Cover? Cover { get; init; }
    public string Caption { get; init; } = "";
}

/// <summary>Чем закончилась отправка.</summary>
public abstract record SendResult
{
    /// <summary>Telegram подтвердил: сообщение с файлом есть в группе.</summary>
    /// <param name="MessageId">Номер сообщения.</param>
    /// <param name="StoredSize">Сколько байт Telegram сохранил.</param>
    /// <param name="Copy">Постоянный номер файла в Telegram: у одного и того же содержимого он один.</param>
    public sealed record Sent(long MessageId, long StoredSize, string Copy) : SendResult;

    public sealed record Refused(Refusal Refusal) : SendResult;

    /// <summary>Отправку отменили, в группе файла нет.</summary>
    public sealed record Stopped : SendResult;

    /// <summary>Сеанс оборвался, и чем всё кончилось, неизвестно. Перед повтором надо проверить группу.</summary>
    public sealed record Unknown : SendResult;
}

/// <summary>Что программа хочет знать, пока файл отправляется.</summary>
public interface ISendWatcher
{
    void Progress(long done);

    /// <summary>
    /// Отправка сейчас будет отменена. Вызывается до самой отмены: отменённое сообщение TDLib удалит
    /// с сервера, даже если оно туда успело попасть, поэтому считать такой файл доставленным нельзя.
    /// </summary>
    void GivingUp();
}

/// <summary>Отправляет файлы и ищет отправленное.</summary>
public interface IPostman
{
    Task<SendResult> Send(Parcel parcel, ISendWatcher watcher, CancellationToken stop);

    /// <summary>Есть ли сообщение в группе, насколько это известно библиотеке. Если спросить не удалось, бросает отказ.</summary>
    Task<bool> Exists(long chatId, long messageId);

    /// <summary>Спрашивает у самого сервера, на месте ли сообщение. Нужно, когда от ответа зависит удаление файла.</summary>
    Task<bool> Confirm(long chatId, int topicId, long messageId);

    /// <summary>
    /// Ищет в группе файл, отправка которого оборвалась вместе с сеансом. Null, если его там нет.
    /// Сжатое фото узнать нельзя: имени и размера файла у него нет, а похожее мог прислать и телефон.
    /// После отмены отправки вызывать нельзя: найденное сообщение может быть вот-вот удалено.
    /// </summary>
    Task<SendResult.Sent?> Find(Delivery delivery, IReadOnlySet<long> known);
}

/// <summary>
/// Отправляет файлы от имени пользователя через TDLib.
///
/// TDLib сама режет большой файл на части, повторяет сбойные и после обрыва продолжает с того места,
/// где остановилась. Здесь остаётся дождаться её ответа о каждом сообщении.
/// </summary>
public sealed class Postman : IPostman
{
    private const int HistoryPages = 20;
    private static readonly TimeSpan ClockSlack = TimeSpan.FromMinutes(10);

    private sealed record Outcome(JsonElement? Message, TdError? Error, double RetryAfter);

    private readonly TdClient td;
    private readonly Account account;
    private readonly IGroups groups;
    private readonly TimeSpan stall;

    /// <summary>Временные номера сообщений в разных чатах бывают одинаковыми, поэтому рядом всегда номер чата.</summary>
    private readonly ConcurrentDictionary<(long Chat, long Message), Outcome> outcomes = new();

    private readonly ConcurrentDictionary<int, long> uploaded = new();

    /// <summary>Срабатывает, когда пришло хоть что-то новое: ответ, продвижение или перемена связи.</summary>
    private volatile TaskCompletionSource news = NewSignal();

    public Postman(TdClient td, Account account, IGroups groups, TimeSpan? stall = null)
    {
        (this.td, this.account, this.groups) = (td, account, groups);
        this.stall = stall ?? TimeSpan.FromMinutes(5);
        td.On("updateMessageSendSucceeded", update =>
        {
            outcomes[(update.Obj("message")?.Long("chat_id") ?? 0, update.Long("old_message_id"))] = new Outcome(update.Obj("message"), null, 0);
            Announce();
        });
        td.On("updateMessageSendFailed", update =>
        {
            var error = update.Obj("error");
            var wait = update.Obj("message")?.Obj("sending_state")?.Double("retry_after") ?? 0;
            outcomes[(update.Obj("message")?.Long("chat_id") ?? 0, update.Long("old_message_id"))] =
                new Outcome(null, new TdError(error?.Int("code") ?? 0, error?.Str("message") ?? ""), wait);
            Announce();
        });
        td.On("updateFile", update =>
        {
            if (update.Obj("file") is not { } file || file.Obj("remote") is not { } remote) return;
            uploaded[file.Int("id")] = remote.Long("uploaded_size");
            Announce();
        });
        account.State.Changed += _ => Announce();
        account.Online.Changed += _ => Announce();
    }

    public async Task<SendResult> Send(Parcel parcel, ISendWatcher watcher, CancellationToken stop)
    {
        uploaded.Clear();
        JsonElement message;
        try
        {
            await Meet(parcel.ChatId).ConfigureAwait(false);
            message = await td.Call("sendMessage",
                ("chat_id", parcel.ChatId),
                ("topic_id", Topic(parcel.TopicId)),
                // Без звука: сотня файлов подряд не должна сто раз побеспокоить участников группы.
                ("options", Td.Make("messageSendOptions", ("disable_notification", true))),
                ("input_message_content", Content(parcel))).ConfigureAwait(false);
        }
        catch (TdError e)
        {
            return new SendResult.Refused(Refusal.Of(e));
        }
        return await Follow(parcel, message.Long("id"), FileId(message), watcher, stop).ConfigureAwait(false);
    }

    private async Task<SendResult> Follow(Parcel parcel, long messageId, int fileId, ISendWatcher watcher, CancellationToken stop)
    {
        await using var _ = stop.Register(Announce);
        long seen = -1;
        var quietSince = DateTime.UtcNow;
        while (true)
        {
            // Сигнал берём до проверок: всё, что случится после них, мы не пропустим.
            var signal = news.Task;
            if (outcomes.TryRemove((parcel.ChatId, messageId), out var outcome)) return ResultOf(outcome);
            if (account.State.Value is not SignIn.Ready) return new SendResult.Unknown();

            var now = uploaded.GetValueOrDefault(fileId);
            if (now != seen || !account.Online.Value)
            {
                quietSince = DateTime.UtcNow;
                if (now != seen) watcher.Progress(seen = now);
            }

            // Когда файл уже целиком на сервере, Telegram вот-вот ответит. Отменять поздно, надо дождаться.
            var uploading = now < parcel.Size;
            var left = stall - (DateTime.UtcNow - quietSince);
            if (uploading && (stop.IsCancellationRequested || left <= TimeSpan.Zero))
            {
                try
                {
                    watcher.GivingUp();
                }
                catch (IOException)
                {
                    // Вычеркнуть отправку не удалось: на диске нет места. Отменять её теперь нельзя, но и бросить
                    // нельзя. Новый сеанс о ней не вспомнит, а дошёл ли файл, покажет сама группа.
                    await account.Restart().ConfigureAwait(false);
                    return new SendResult.Unknown();
                }
                await Cancel(parcel.ChatId, messageId).ConfigureAwait(false);
                return new SendResult.Stopped();
            }
            if (left <= TimeSpan.Zero)
            {
                // Файл на сервере, связь есть, а ответа нет. Начинаем новый сеанс и смотрим в самой группе.
                await account.Restart().ConfigureAwait(false);
                return new SendResult.Unknown();
            }
            await Task.WhenAny(signal, Task.Delay(left, CancellationToken.None)).ConfigureAwait(false);
        }
    }

    /// <summary>Отказ «такой группы нет» после этого значит, что её и правда нет, а не что список чатов ещё не загружен.</summary>
    private async Task Meet(long chatId)
    {
        if (!await groups.Know(chatId).ConfigureAwait(false)) throw new TdError(400, "Chat not found");
    }

    public async Task<bool> Exists(long chatId, long messageId)
    {
        await Meet(chatId).ConfigureAwait(false);
        try
        {
            await td.Call("getMessage", ("chat_id", chatId), ("message_id", messageId)).ConfigureAwait(false);
            return true;
        }
        catch (TdError e) when (e.Code == 404)
        {
            // Только так TDLib говорит, что сообщения нет. Любой другой отказ ничего о нём не сообщает.
            return false;
        }
    }

    public async Task<bool> Confirm(long chatId, int topicId, long messageId)
    {
        await Meet(chatId).ConfigureAwait(false);
        try
        {
            // Просим сообщение вместе с соседями: так ответ не зависит от того, входит ли в него крайнее.
            var answer = await td.Call("searchChatMessages",
                ("chat_id", chatId), ("topic_id", Topic(topicId)), ("query", ""),
                ("from_message_id", messageId), ("offset", -2), ("limit", 5)).ConfigureAwait(false);
            return answer.List("messages").Any(message => message.Long("id") == messageId && message.IsOnServer());
        }
        catch (TdError e) when (Refusal.Of(e).Reason == RefusalReason.NoTopic)
        {
            // Категорию удалили, а вместе с ней и всё, что в ней лежало.
            return false;
        }
    }

    public async Task<SendResult.Sent?> Find(Delivery delivery, IReadOnlySet<long> known)
    {
        await Meet(delivery.ChatId).ConfigureAwait(false);
        var from = 0L;
        for (var page = 0; page < HistoryPages; page++)
        {
            var answer = delivery.TopicId == 0
                ? await td.Call("getChatHistory", ("chat_id", delivery.ChatId), ("from_message_id", from), ("offset", 0), ("limit", 100)).ConfigureAwait(false)
                : await td.Call("getForumTopicHistory", ("chat_id", delivery.ChatId), ("forum_topic_id", delivery.TopicId),
                    ("from_message_id", from), ("offset", 0), ("limit", 100)).ConfigureAwait(false);
            var messages = answer.List("messages").ToList();
            if (messages.Count == 0) return null;
            foreach (var message in messages)
            {
                if (DateTimeOffset.FromUnixTimeSeconds(message.Long("date")) < delivery.Begun - ClockSlack) return null;
                // В канале сообщения идут от имени самого канала.
                if (message.IsOnServer() && (message.Bool("is_outgoing") || message.Bool("is_channel_post")) && !known.Contains(message.Long("id")) && IsSame(message, delivery)) return SentOf(message);
            }
            if (messages[^1].Long("id") == from) return null;
            from = messages[^1].Long("id");
        }
        return null;
    }

    private static bool IsSame(JsonElement message, Delivery delivery)
    {
        if (delivery.Kind == ParcelKind.Photo || message.Obj("content") is not { } content) return false;
        return FileOf(content)?.Long("size") == delivery.Stamp.Size && Letters(NameOf(content)) == Letters(delivery.Name);
    }

    /// <summary>Служебные знаки в имени Telegram мог заменить, а буквы и цифры остаются.</summary>
    private static string Letters(string name) => string.Concat(name.Where(char.IsLetterOrDigit)).ToLowerInvariant();

    private static string NameOf(JsonElement content) => content.Type() switch
    {
        "messageDocument" => content.Obj("document")?.Str("file_name") ?? "",
        "messageVideo" => content.Obj("video")?.Str("file_name") ?? "",
        "messageAudio" => content.Obj("audio")?.Str("file_name") ?? "",
        "messageAnimation" => content.Obj("animation")?.Str("file_name") ?? "",
        _ => "",
    };

    /// <summary>
    /// Отменяет отправку. Загруженные части TDLib помнит, и повтор продолжит с них. Если в этот самый миг
    /// Telegram всё-таки принял файл, сообщение удалится, поэтому запоздалый ответ об успехе не считается.
    /// </summary>
    private async Task Cancel(long chatId, long messageId)
    {
        try
        {
            await td.Call("deleteMessages",
                ("chat_id", chatId), ("message_ids", new JsonArray(messageId)), ("revoke", true)).ConfigureAwait(false);
        }
        catch (TdError)
        {
            // Сеанс закрывается, и отправка обрывается вместе с ним.
        }
        outcomes.TryRemove((chatId, messageId), out _);
    }

    private static SendResult ResultOf(Outcome outcome) => outcome.Error is { } error
        ? new SendResult.Refused(Refusal.Of(error, outcome.RetryAfter))
        : SentOf(outcome.Message ?? default);

    private static SendResult.Sent SentOf(JsonElement message)
    {
        var file = message.Obj("content") is { } content ? FileOf(content) : null;
        return new SendResult.Sent(message.Long("id"), file?.Long("size") ?? 0, file?.Obj("remote")?.Str("unique_id") ?? "");
    }

    private static JsonObject? Topic(int topicId) => topicId == 0 ? null : Td.Make("messageTopicForum", ("forum_topic_id", topicId));

    private static JsonObject Content(Parcel parcel)
    {
        var caption = parcel.Caption.Length > 0 ? Td.FormattedText(parcel.Caption) : null;
        var file = Td.LocalFile(parcel.Path);
        var cover = parcel.Cover is { } picture
            ? Td.Make("inputThumbnail", ("thumbnail", Td.LocalFile(picture.Path)), ("width", picture.Width), ("height", picture.Height))
            : null;
        return parcel.Kind switch
        {
            ParcelKind.Video => Td.Make("inputMessageVideo", ("caption", caption),
                ("video", Td.Make("inputVideo", ("video", file), ("thumbnail", cover), ("duration", parcel.Seconds),
                    ("width", parcel.Width), ("height", parcel.Height), ("supports_streaming", true)))),
            ParcelKind.Photo => Td.Make("inputMessagePhoto", ("caption", caption),
                ("photo", Td.Make("inputPhoto", ("photo", file), ("width", parcel.Width), ("height", parcel.Height)))),
            ParcelKind.Audio => Td.Make("inputMessageAudio", ("caption", caption),
                ("audio", Td.Make("inputAudio", ("audio", file), ("album_cover_thumbnail", cover), ("duration", parcel.Seconds),
                    ("title", parcel.Title), ("performer", parcel.Performer)))),
            // Telegram не должен угадывать, что внутри: файл обязан дойти без изменений.
            _ => Td.Make("inputMessageDocument", ("caption", caption),
                ("document", Td.Make("inputDocument", ("document", file), ("thumbnail", cover), ("disable_content_type_detection", true)))),
        };
    }

    private static int FileId(JsonElement message) =>
        message.Obj("content") is { } content && FileOf(content) is { } file ? file.Int("id") : 0;

    /// <summary>Описание файла внутри сообщения. У фото — самая большая картинка.</summary>
    private static JsonElement? FileOf(JsonElement content) => content.Type() switch
    {
        "messageDocument" => content.Obj("document")?.Obj("document"),
        "messageVideo" => content.Obj("video")?.Obj("video"),
        "messageAudio" => content.Obj("audio")?.Obj("audio"),
        "messageAnimation" => content.Obj("animation")?.Obj("animation"),
        "messagePhoto" => content.Obj("photo")?.List("sizes").Select(size => size.Obj("photo")).LastOrDefault(),
        _ => null,
    };

    private void Announce() => Interlocked.Exchange(ref news, NewSignal()).TrySetResult();

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
