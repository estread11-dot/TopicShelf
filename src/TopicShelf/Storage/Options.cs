using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;
using TopicShelf.Papers;

namespace TopicShelf.Storage;

public enum PhotoMode
{
    /// <summary>Файлом, без потери качества.</summary>
    AsFile,

    /// <summary>Как обычное фото: крупно видно в ленте, но Telegram его сжимает.</summary>
    AsPhoto,
}

public enum EraseMode
{
    /// <summary>Сразу, минуя Корзину.</summary>
    Forever,

    /// <summary>В Корзину Windows.</summary>
    ToBin,
}

public enum ThemeChoice
{
    Light,
    Dark,

    /// <summary>Как в самой Windows.</summary>
    System,
}

/// <summary>Категория группы и её папка. Держится за номер категории, поэтому названия можно менять.</summary>
public sealed record TopicLink
{
    /// <summary>Номер темы в Telegram. Ноль у групп без категорий.</summary>
    public required int TopicId { get; init; }

    public required string Name { get; init; }

    /// <summary>Имя папки внутри папки группы. Пустое, если файлы лежат прямо в ней.</summary>
    public required string Folder { get; init; }

    /// <summary>Номер папки на диске: по нему узнаём папку, которую переименовали.</summary>
    public string? FolderId { get; init; }

    public int Color { get; init; }

    /// <summary>Пользователь удалил папку. Сама она больше не появится.</summary>
    public bool Hidden { get; init; }

    /// <summary>Владелец группы закрыл категорию для сообщений.</summary>
    public bool Closed { get; init; }

    /// <summary>Категорию удалили в Telegram.</summary>
    public bool Gone { get; init; }
}

/// <summary>Группа Telegram и её папка внутри главной.</summary>
public sealed record GroupLink
{
    public required long ChatId { get; init; }
    public required string Title { get; init; }
    public required string Folder { get; init; }
    public string? FolderId { get; init; }

    /// <summary>В группе включены категории (темы).</summary>
    public bool HasTopics { get; init; }

    /// <summary>
    /// Ложь, если в папке уже лежали файлы, когда группу подключили. Пока пользователь не подтвердит,
    /// что их надо загрузить и стереть, программа их не трогает.
    /// </summary>
    public bool Approved { get; init; } = true;

    public ImmutableArray<TopicLink> Topics { get; init; } = [];
}

public sealed record Options
{
    /// <summary>Главная папка. Внутри неё папки групп, а в них папки категорий.</summary>
    public string Root { get; init; } = "";

    public PhotoMode Photos { get; init; }
    public EraseMode Erase { get; init; }

    /// <summary>Подписывать фото и видео именем файла.</summary>
    public bool Captions { get; init; }

    /// <summary>Работать дальше возле часов, когда окно закрыли.</summary>
    public bool StayInTray { get; init; } = true;

    /// <summary>Не давать компьютеру заснуть, пока идёт загрузка.</summary>
    public bool KeepAwake { get; init; } = true;

    public bool Paused { get; init; }

    /// <summary>Стирать ли исходные файлы, которые перетащили в окно. Запоминается прошлый выбор.</summary>
    public bool EraseOriginals { get; init; }

    public ThemeChoice Theme { get; init; }

    /// <summary>Фон ленты в светлой теме. Null — обычный.</summary>
    public Paper? LightPaper { get; init; }

    /// <summary>Фон ленты в тёмной теме. Null — обычный.</summary>
    public Paper? DarkPaper { get; init; }

    /// <summary>Подсказку про значок возле часов уже показывали.</summary>
    public bool TrayExplained { get; init; }

    public ImmutableArray<GroupLink> Groups { get; init; } = [];
}

[JsonSourceGenerationOptions(WriteIndented = true, UseStringEnumConverter = true)]
[JsonSerializable(typeof(Options), TypeInfoPropertyName = "Saved")]
[JsonSerializable(typeof(Secrets))]
[JsonSerializable(typeof(Catalog))]
internal sealed partial class StorageJson : JsonSerializerContext;

public sealed class OptionsStore
{
    private readonly string path;
    private readonly Lock gate = new();
    private readonly Live<Options> state;

    public OptionsStore(string path)
    {
        this.path = path;
        state = new Live<Options>(Read());
    }

    public Options Current => state.Value;

    public event Action<Options>? Changed
    {
        add => state.Changed += value;
        remove => state.Changed -= value;
    }

    public void Update(Func<Options, Options> change)
    {
        lock (gate)
        {
            var next = change(state.Value);
            if (next == state.Value) return;
            SafeFile.Write(path, JsonSerializer.SerializeToUtf8Bytes(next, StorageJson.Default.Saved));
            state.Value = next;
        }
    }

    /// <summary>Меняет одну группу. Если её уже убрали из программы, ничего не делает.</summary>
    public void UpdateGroup(long chatId, Func<GroupLink, GroupLink> change) => Update(options =>
    {
        var index = options.Groups.FindIndex(group => group.ChatId == chatId);
        return index < 0 ? options : options with { Groups = options.Groups.SetItem(index, change(options.Groups[index])) };
    });

    private Options Read()
    {
        try
        {
            return JsonSerializer.Deserialize(File.ReadAllBytes(path), StorageJson.Default.Saved) ?? new Options();
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return new Options();
        }
        catch (JsonException)
        {
            // Запись повреждена. Откладываем её в сторону: группы придётся выбрать заново, а папки
            // программа узнает по названиям.
            File.Move(path, path + ".broken", overwrite: true);
            return new Options();
        }
    }
}

public static class ImmutableArrayExtensions
{
    public static int FindIndex<T>(this ImmutableArray<T> items, Func<T, bool> match)
    {
        for (var i = 0; i < items.Length; i++)
            if (match(items[i])) return i;
        return -1;
    }
}
