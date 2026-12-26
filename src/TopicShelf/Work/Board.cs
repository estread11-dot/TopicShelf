using System.Collections.Immutable;
using System.Runtime.InteropServices;
using TopicShelf.Files;
using TopicShelf.Telegram;

namespace TopicShelf.Work;

public enum FileState
{
    /// <summary>Файл только появился: ждём, пока он докопируется.</summary>
    Settling,

    /// <summary>Отправлять пока некуда, причина в <see cref="FileItem.Issue"/>.</summary>
    NoShelf,

    Waiting,

    /// <summary>Сверяем с уже загруженными.</summary>
    Checking,

    Sending,

    /// <summary>В Telegram, осталось стереть с компьютера.</summary>
    Erasing,

    /// <summary>Точно такой же файл уже есть в этой категории.</summary>
    Duplicate,

    TooBig,
    Empty,

    /// <summary>Ярлык вместо самого файла.</summary>
    Shortcut,

    /// <summary>Группа или категория сейчас не принимает файлы, причина в <see cref="FileItem.Refusal"/>.</summary>
    Blocked,

    /// <summary>Telegram отказался принять этот файл.</summary>
    Refused,

    /// <summary>Telegram сообщил другой размер, поэтому файл оставлен на компьютере.</summary>
    Mismatch,
}

/// <summary>Почему папка пока не принимает файлы.</summary>
public enum FolderIssue
{
    None,

    /// <summary>Программа вот-вот разберётся с этой папкой.</summary>
    Pending,

    /// <summary>В папке уже лежали файлы, когда подключили группу. Нужно согласие их загрузить.</summary>
    NotApproved,

    /// <summary>Папка называется «Новая папка».</summary>
    Unnamed,

    /// <summary>Группа чужая: создавать в ней категорию без спроса нельзя.</summary>
    NeedsConsent,

    /// <summary>Создавать категории в этой группе не разрешено.</summary>
    NoRight,

    /// <summary>Telegram отказался создать категорию.</summary>
    Failed,

    /// <summary>Категорию удалили в Telegram.</summary>
    TopicGone,

    /// <summary>Категорию закрыли для сообщений.</summary>
    TopicClosed,

    /// <summary>Группа недоступна.</summary>
    GroupGone,
}

/// <summary>Куда отправить файл.</summary>
public sealed record Shelf(long ChatId, int TopicId, string Group, string Category);

/// <summary>Файл в папке категории и то, что с ним сейчас происходит.</summary>
public sealed record FileItem
{
    public required string Path { get; init; }
    public required long Size { get; init; }
    public required DateTime Changed { get; init; }
    public Shelf? Shelf { get; init; }

    /// <summary>Вложенная папка внутри папки категории. Пустая, если файл лежит прямо в ней.</summary>
    public string Inner { get; init; } = "";

    public FolderIssue Issue { get; init; }
    public FileState State { get; init; }

    /// <summary>Когда файл впервые замечен таким, как сейчас.</summary>
    public DateTimeOffset Seen { get; init; }

    /// <summary>Очередь идёт в том порядке, в котором файлы появлялись.</summary>
    public long Order { get; init; }

    /// <summary>Раньше этого времени не пробовать.</summary>
    public DateTimeOffset NotBefore { get; init; }

    public int Attempts { get; init; }
    public Refusal? Refusal { get; init; }

    /// <summary>Пользователь велел загрузить, хотя такой файл уже есть.</summary>
    public bool Force { get; init; }

    /// <summary>Как видео или фото Telegram файл не принял, отправляем обычным файлом.</summary>
    public bool Plain { get; init; }

    /// <summary>Запись в памяти о загруженном: прежняя такая же или своя, если файл уже в группе.</summary>
    public string? DeliveryId { get; init; }

    public string Name => System.IO.Path.GetFileName(Path);

    /// <summary>Файл сейчас в работе, обход папок не должен его трогать.</summary>
    public bool InHands => State is FileState.Checking or FileState.Sending;

    /// <summary>Без пользователя этот файл не сдвинется.</summary>
    public bool NeedsAttention => State switch
    {
        FileState.NoShelf => Issue is not (FolderIssue.None or FolderIssue.Pending),
        FileState.Duplicate or FileState.TooBig or FileState.Empty or FileState.Shortcut
            or FileState.Blocked or FileState.Refused or FileState.Mismatch => true,
        FileState.Erasing => Attempts >= 3,
        _ => false,
    };
}

public readonly record struct ScannedFile(FoundFile File, Shelf? Shelf, FolderIssue Issue, string Inner = "");

/// <summary>Все файлы, которые сейчас лежат в папках. Меняют его обход папок и конвейер, читает окно.</summary>
public sealed class Board(TimeProvider time)
{
    /// <summary>Столько файл должен пролежать без изменений, чтобы считать его докопированным.</summary>
    public static readonly TimeSpan QuietTime = TimeSpan.FromSeconds(3);

    private readonly Lock gate = new();
    private ImmutableDictionary<string, FileItem> items = ImmutableDictionary.Create<string, FileItem>(StringComparer.OrdinalIgnoreCase);
    private long lastOrder;
    private int version;

    public int Version => Volatile.Read(ref version);

    public ImmutableDictionary<string, FileItem> Items => Volatile.Read(ref items);

    /// <summary>Меняет один файл. Если его уже нет, ничего не делает.</summary>
    public FileItem? Change(string path, Func<FileItem, FileItem> change)
    {
        lock (gate)
        {
            if (!items.TryGetValue(path, out var item)) return null;
            var next = change(item);
            Save(items.SetItem(path, next));
            return next;
        }
    }

    public void Remove(string path)
    {
        lock (gate) Save(items.Remove(path));
    }

    /// <summary>Меняет все подходящие файлы разом.</summary>
    public void ChangeAll(Func<FileItem, bool> match, Func<FileItem, FileItem> change)
    {
        lock (gate)
            Save(items.SetItems(items.Values.Where(match).Select(item => KeyValuePair.Create(item.Path, change(item))).ToList()));
    }

    public void Clear()
    {
        lock (gate) Save(items.Clear());
    }

    /// <summary>Сверяет список с тем, что на самом деле лежит в папках.</summary>
    /// <param name="found">Найденные файлы.</param>
    /// <param name="unerased">Файлы, которые уже в группе, но остались на диске: путь и запись о доставке.</param>
    public void Apply(IEnumerable<ScannedFile> found, IReadOnlyDictionary<string, Delivery> unerased)
    {
        lock (gate)
        {
            var now = time.GetUtcNow();
            var next = items.ToBuilder();
            var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var scanned in found)
            {
                var file = scanned.File;
                if (!present.Add(file.Path)) continue;
                next.TryGetValue(file.Path, out var known);
                if (known is { InHands: true }) continue;

                if (known is null || known.Size != file.Size || known.Changed != file.Changed)
                {
                    known = new FileItem { Path = file.Path, Size = file.Size, Changed = file.Changed, Seen = now, Order = known?.Order ?? ++lastOrder };
                    if (unerased.TryGetValue(file.Path, out var delivery) && delivery.Stamp.Size == file.Size && delivery.Stamp.Changed == file.Changed)
                        known = known with { State = FileState.Erasing, DeliveryId = delivery.Id };
                }
                next[file.Path] = Settle(known with { Shelf = scanned.Shelf, Issue = scanned.Issue, Inner = scanned.Inner }, known, now);
            }
            foreach (var item in items.Values)
                if (!item.InHands && !present.Contains(item.Path)) next.Remove(item.Path);
            Save(next.ToImmutable());
        }
    }

    /// <summary>Следующий подходящий файл, который пора отправить.</summary>
    public FileItem? Next(Func<FileItem, bool> suits)
    {
        var now = time.GetUtcNow();
        return Items.Values.Where(item => item.State == FileState.Waiting && item.NotBefore <= now && suits(item)).MinBy(item => item.Order);
    }

    /// <summary>Следующий файл, который пора стереть: он уже в группе.</summary>
    public FileItem? NextToErase()
    {
        var now = time.GetUtcNow();
        return Items.Values.Where(item => item.State == FileState.Erasing && item.NotBefore <= now).MinBy(item => item.Order);
    }

    private static FileItem Settle(FileItem item, FileItem before, DateTimeOffset now)
    {
        if (item.State is FileState.Erasing) return item;
        if (item.Issue != FolderIssue.None || item.Shelf is null)
            return item with { State = FileState.NoShelf, Issue = item.Issue == FolderIssue.None ? FolderIssue.Pending : item.Issue };

        var moved = before.Shelf is { } old && (old.ChatId != item.Shelf.ChatId || old.TopicId != item.Shelf.TopicId);
        return item.State switch
        {
            // Папка нашла свою категорию или файл перенесли в другую: всё решаем заново.
            FileState.NoShelf => Fresh(item, now),
            _ when moved => Fresh(item, now),
            FileState.Settling when now - item.Seen >= QuietTime && item.NotBefore <= now => item with { State = FileState.Waiting },
            FileState.Blocked when item.NotBefore <= now => item with { State = FileState.Waiting, Refusal = null },
            _ => item,
        };
    }

    private static FileItem Fresh(FileItem item, DateTimeOffset now) => item with
    {
        State = now - item.Seen >= QuietTime ? FileState.Waiting : FileState.Settling,
        Refusal = null, Force = false, Plain = false, DeliveryId = null, Attempts = 0, NotBefore = default,
    };

    private void Save(ImmutableDictionary<string, FileItem> next)
    {
        if (ReferenceEquals(next, items)) return;
        Volatile.Write(ref items, next);
        Interlocked.Increment(ref version);
    }
}

/// <summary>Порядок, как в Проводнике: «Лиса 2» раньше, чем «Лиса 10».</summary>
public sealed partial class NaturalOrder : IComparer<string>
{
    public static NaturalOrder Instance { get; } = new();

    public int Compare(string? one, string? other) => StrCmpLogicalW(one ?? "", other ?? "");

    [LibraryImport("shlwapi", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int StrCmpLogicalW(string one, string other);
}
