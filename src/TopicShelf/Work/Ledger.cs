using System.Collections.Immutable;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using TopicShelf.Files;
using TopicShelf.Storage;
using TopicShelf.Telegram;

namespace TopicShelf.Work;

public enum DeliveryState
{
    /// <summary>Отправка начата, ответа Telegram ещё нет.</summary>
    Sending,

    /// <summary>Telegram подтвердил, что файл в группе. Осталось стереть его с компьютера.</summary>
    Sent,

    /// <summary>В группе, с компьютера стёрт.</summary>
    Finished,

    /// <summary>В группе оказалось не то, что лежит на диске. Стирать этот файл нельзя, и копией он не считается.</summary>
    Differs,
}

/// <summary>Один файл, который программа отправляла или уже отправила.</summary>
public sealed record Delivery
{
    public required string Id { get; init; }
    public required long ChatId { get; init; }
    public required int TopicId { get; init; }
    public required string Path { get; init; }
    public required FileStamp Stamp { get; init; }

    /// <summary>Отпечаток содержимого: по нему узнаём тот же файл под другим именем.</summary>
    public required string Hash { get; init; }

    public required ParcelKind Kind { get; init; }

    /// <summary>Размер картинки в точках. Нужен, чтобы найти сжатое фото в группе после сбоя.</summary>
    public int Width { get; init; }

    public int Height { get; init; }

    public int Seconds { get; init; }

    /// <summary>Названия на момент отправки, чтобы история читалась и после переименований.</summary>
    public string Group { get; init; } = "";

    public string Category { get; init; } = "";
    public DateTimeOffset Begun { get; init; }
    public DateTimeOffset SentAt { get; init; }
    public long MessageId { get; init; }

    /// <summary>Постоянный номер файла в Telegram. У разного содержимого он обязан быть разным.</summary>
    public string Copy { get; init; } = "";

    public DeliveryState State { get; init; }

    public string Name => System.IO.Path.GetFileName(Path);

    /// <summary>Telegram подтвердил, что этот файл лежит в группе.</summary>
    public bool IsInGroup => State is DeliveryState.Sent or DeliveryState.Finished;
}

/// <summary>
/// Память о загруженном. Каждое событие сразу дописывается в конец файла, поэтому обрыв питания
/// её не испортит, а загруженный файл не уйдёт второй раз.
/// </summary>
public sealed class Ledger : IDisposable
{
    private readonly string path;
    private readonly TimeProvider time;
    private readonly Lock gate = new();
    private readonly Dictionary<string, Delivery> known = [];

    /// <summary>Что и когда уже отправлялось по этому пути, даже если отправка сорвалась.</summary>
    private readonly Dictionary<(string Path, DateTime Changed), HashSet<string>> begun = [];

    private FileStream file;
    private ImmutableArray<Delivery>? snapshot;

    public Ledger(string path, TimeProvider time)
    {
        this.path = path;
        this.time = time;
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        var lines = Load();
        if (lines > known.Count * 4 + 1000) Compact();
        file = Append();
    }

    /// <summary>Растёт с каждым изменением: по нему окно узнаёт, что пора обновиться.</summary>
    public int Version { get; private set; }

    /// <summary>Всё, что программа помнит, от старого к новому.</summary>
    public ImmutableArray<Delivery> All
    {
        get
        {
            lock (gate) return snapshot ??= [.. known.Values.OrderBy(item => item.Begun)];
        }
    }

    public IEnumerable<Delivery> Unfinished => All.Where(item => item.State == DeliveryState.Sending);

    public IEnumerable<Delivery> NotErased => All.Where(item => item.State == DeliveryState.Sent);

    /// <summary>Прежние доставки файла с таким же содержимым в ту же категорию.</summary>
    /// <param name="chatId">Группа.</param>
    /// <param name="topicId">Категория.</param>
    /// <param name="hash">Отпечаток содержимого.</param>
    /// <param name="compressed">Годится ли сжатое фото вместо самого файла.</param>
    public IReadOnlyList<Delivery> Twins(long chatId, int topicId, string hash, bool compressed) =>
        [.. All.Where(item => item.IsInGroup && (compressed || item.Kind != ParcelKind.Photo) && Same(item, chatId, topicId, hash))];

    /// <summary>Этот файл уже отправляли, но в группе оказалось не то.</summary>
    public bool HasSpoiled(long chatId, int topicId, string hash) => All.Any(item => item.State == DeliveryState.Differs && Same(item, chatId, topicId, hash));

    private static bool Same(Delivery item, long chatId, int topicId, string hash) => item.Hash == hash && item.ChatId == chatId && item.TopicId == topicId;

    /// <summary>
    /// По этому же пути и с тем же временем изменения раньше отправлялось другое содержимое. TDLib узнаёт
    /// файлы только по пути и времени и отправила бы прежние данные вместо новых.
    /// </summary>
    public bool WouldBeMistaken(string path, DateTime changed, string hash)
    {
        lock (gate) return begun.TryGetValue((path.ToUpperInvariant(), changed), out var hashes) && (hashes.Count > 1 || !hashes.Contains(hash));
    }

    public Delivery Begin(Delivery delivery)
    {
        delivery = delivery with { Begun = delivery.Begun == default ? time.GetUtcNow() : delivery.Begun, State = DeliveryState.Sending };
        Record(LedgerLine.Of(delivery));
        return delivery;
    }

    public void Sent(string id, long messageId, string copy = "") =>
        Record(new LedgerLine { Event = "sent", Id = id, Message = messageId, Copy = copy.Length > 0 ? copy : null, At = time.GetUtcNow() });

    /// <summary>Telegram подтвердил отправку, но хранит не то, что лежит на диске.</summary>
    public void Differ(string id, long messageId) => Record(new LedgerLine { Event = "differs", Id = id, Message = messageId, At = time.GetUtcNow() });

    /// <summary>Файл в Telegram не попал: можно пробовать снова.</summary>
    public void Drop(string id) => Record(new LedgerLine { Event = "dropped", Id = id });

    /// <summary>С компьютера файл стёрт, дел с ним больше нет.</summary>
    public void Finish(string id) => Record(new LedgerLine { Event = "erased", Id = id });

    /// <summary>Забыть загруженный файл: если он снова появится в папке, программа загрузит его ещё раз.</summary>
    public void Forget(string id) => Record(new LedgerLine { Event = "forgotten", Id = id });

    /// <summary>Группа сменила номер, когда Telegram превратил её из маленькой в большую.</summary>
    public void MoveChat(long from, long to) => Record(new LedgerLine { Event = "moved", Chat = from, To = to });

    public void Dispose() => file.Dispose();

    private void Record(LedgerLine line)
    {
        lock (gate)
        {
            // Сначала на диск, потом в память: если записать не удалось, программа не должна считать дело сделанным.
            file.Write(line.Bytes());
            file.Flush(flushToDisk: true);
            Apply(line);
            snapshot = null;
            Version++;
        }
    }

    private void Apply(LedgerLine line)
    {
        switch (line.Event)
        {
            case "begin":
                var begin = known[line.Id!] = line.ToDelivery();
                var place = (begin.Path.ToUpperInvariant(), begin.Stamp.Changed);
                if (!begun.TryGetValue(place, out var hashes)) begun[place] = hashes = [];
                hashes.Add(begin.Hash);
                break;
            case "sent" when known.TryGetValue(line.Id!, out var item):
                known[item.Id] = item with { State = DeliveryState.Sent, MessageId = line.Message, Copy = line.Copy ?? "", SentAt = line.At };
                break;
            case "differs" when known.TryGetValue(line.Id!, out var item):
                known[item.Id] = item with { State = DeliveryState.Differs, MessageId = line.Message, SentAt = line.At };
                break;
            case "erased" when known.TryGetValue(line.Id!, out var item):
                known[item.Id] = item with { State = DeliveryState.Finished };
                break;
            case "dropped" or "forgotten":
                known.Remove(line.Id!);
                break;
            case "moved":
                foreach (var item in known.Values.Where(item => item.ChatId == line.Chat).ToList())
                    known[item.Id] = item with { ChatId = line.To };
                break;
        }
    }

    private int Load()
    {
        if (!File.Exists(path)) return 0;
        var count = 0;
        foreach (var text in File.ReadLines(path))
        {
            count++;
            // Последняя строка может оборваться вместе с питанием. Остальные от этого не страдают.
            if (LedgerLine.Parse(text) is { } line && (line.Id is not null || line.Event == "moved")) Apply(line);
        }
        return count;
    }

    private void Compact()
    {
        using var lines = new MemoryStream();
        foreach (var item in known.Values.OrderBy(item => item.Begun)) lines.Write(LedgerLine.Of(item).Bytes());
        SafeFile.Write(path, lines.ToArray());
    }

    private FileStream Append()
    {
        var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
        if (stream.Length > 0)
        {
            stream.Seek(-1, SeekOrigin.End);
            if (stream.ReadByte() != '\n') stream.WriteByte((byte)'\n');
        }
        stream.Seek(0, SeekOrigin.End);
        return stream;
    }
}

/// <summary>Строка журнала. Пустые поля не пишутся.</summary>
internal sealed record LedgerLine
{
    [JsonPropertyName("e")] public string Event { get; init; } = "";
    [JsonPropertyName("id")] public string? Id { get; init; }
    [JsonPropertyName("chat")] public long Chat { get; init; }
    [JsonPropertyName("to")] public long To { get; init; }
    [JsonPropertyName("topic")] public int Topic { get; init; }
    [JsonPropertyName("path")] public string? Path { get; init; }
    [JsonPropertyName("file")] public string? File { get; init; }
    [JsonPropertyName("size")] public long Size { get; init; }
    [JsonPropertyName("changed")] public DateTime Changed { get; init; }
    [JsonPropertyName("hash")] public string? Hash { get; init; }
    [JsonPropertyName("kind")] public ParcelKind Kind { get; init; }
    [JsonPropertyName("w")] public int Width { get; init; }
    [JsonPropertyName("h")] public int Height { get; init; }
    [JsonPropertyName("s")] public int Seconds { get; init; }
    [JsonPropertyName("group")] public string? Group { get; init; }
    [JsonPropertyName("category")] public string? Category { get; init; }
    [JsonPropertyName("at")] public DateTimeOffset At { get; init; }
    [JsonPropertyName("message")] public long Message { get; init; }
    [JsonPropertyName("copy")] public string? Copy { get; init; }
    [JsonPropertyName("sent")] public DateTimeOffset SentAt { get; init; }
    [JsonPropertyName("state")] public DeliveryState State { get; init; }

    public static LedgerLine Of(Delivery item) => new()
    {
        Event = "begin", Id = item.Id, Chat = item.ChatId, Topic = item.TopicId, Path = item.Path,
        File = item.Stamp.Id, Size = item.Stamp.Size, Changed = item.Stamp.Changed, Hash = item.Hash,
        Kind = item.Kind, Width = item.Width, Height = item.Height, Seconds = item.Seconds, Group = item.Group, Category = item.Category,
        At = item.Begun, Message = item.MessageId, Copy = item.Copy.Length > 0 ? item.Copy : null, SentAt = item.SentAt, State = item.State,
    };

    public Delivery ToDelivery() => new()
    {
        Id = Id!, ChatId = Chat, TopicId = Topic, Path = Path ?? "", Stamp = new FileStamp(File ?? "", Size, Changed),
        Hash = Hash ?? "", Kind = Kind, Width = Width, Height = Height, Seconds = Seconds, Group = Group ?? "", Category = Category ?? "",
        Begun = At, MessageId = Message, Copy = Copy ?? "", SentAt = SentAt, State = State,
    };

    public byte[] Bytes() => [.. JsonSerializer.SerializeToUtf8Bytes(this, LedgerJson.Relaxed.LedgerLine), (byte)'\n'];

    public static LedgerLine? Parse(string text)
    {
        try
        {
            return JsonSerializer.Deserialize(text, LedgerJson.Relaxed.LedgerLine);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault, UseStringEnumConverter = true)]
[JsonSerializable(typeof(LedgerLine))]
internal sealed partial class LedgerJson : JsonSerializerContext
{
    public static LedgerJson Relaxed { get; } = new(new JsonSerializerOptions
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter<ParcelKind>(), new JsonStringEnumConverter<DeliveryState>() },
    });
}
