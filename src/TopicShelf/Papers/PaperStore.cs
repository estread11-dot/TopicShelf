using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TopicShelf.Media;
using TopicShelf.Storage;

namespace TopicShelf.Papers;

/// <summary>Что Telegram предложил в прошлый раз.</summary>
public sealed record Catalog
{
    /// <summary>Классический светлый узор. Null, пока Telegram его не прислал.</summary>
    public Paper? Classic { get; init; }

    public ImmutableArray<Paper> Papers { get; init; } = [];
}

/// <summary>Фоны на диске: список, маленькие картинки для галереи и сами рисунки. Всё, что здесь лежит, видно и без интернета.</summary>
public sealed class PaperStore
{
    private const int LongestSide = 2560;
    private const string Small = ".small";

    private readonly Lock writing = new();
    private readonly string list;
    private readonly string offered;
    private readonly string mine;

    public PaperStore(string folder)
    {
        (list, offered, mine) = (Path.Combine(folder, "list.json"), Path.Combine(folder, "telegram"), Path.Combine(folder, "mine"));
        Catalog = Read();
    }

    public Catalog Catalog { get; private set; }

    /// <summary>Картинки пользователя, новые первыми.</summary>
    public IReadOnlyList<Paper> Mine => !Directory.Exists(mine) ? [] : [.. new DirectoryInfo(mine).GetFiles("*.jpg").OrderByDescending(file => file.CreationTimeUtc)
        .Select(file => new Paper { Id = Path.GetFileNameWithoutExtension(file.Name), Kind = PaperKind.Image, Mine = true })];

    public void Remember(Catalog catalog)
    {
        lock (writing) SafeFile.Write(list, JsonSerializer.SerializeToUtf8Bytes(catalog, StorageJson.Default.Catalog));
        Catalog = catalog;
    }

    /// <summary>Файл с рисунком или null, если его на диске нет.</summary>
    public string? FileOf(Paper paper, bool small = false)
    {
        var path = PathOf(paper, small);
        return File.Exists(path) ? path : null;
    }

    public string Keep(Paper paper, byte[] content, bool small)
    {
        var path = PathOf(paper, small);
        SafeFile.Write(path, content);
        return path;
    }

    public void Drop(Paper paper) => File.Delete(PathOf(paper, small: false));

    /// <summary>Копирует картинку к себе: с исходным файлом потом может случиться что угодно. Null, если это не картинка.</summary>
    public Paper? Add(string picture) => PhotoMaker.Shrink(picture, mine, LongestSide) is { } copy
        ? new Paper { Id = Path.GetFileNameWithoutExtension(copy.Path), Kind = PaperKind.Image, Mine = true }
        : null;

    /// <summary>Имена приходят извне, поэтому в названия файлов попадают только их отпечатки.</summary>
    private string PathOf(Paper paper, bool small) => paper.Mine
        ? Path.Combine(mine, Path.GetFileName(paper.Id) + ".jpg")
        : Path.Combine(offered, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(paper.Id)))[..32] + (small ? Small : ""));

    private Catalog Read()
    {
        try
        {
            return JsonSerializer.Deserialize(File.ReadAllBytes(list), StorageJson.Default.Catalog) ?? new Catalog();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            // Списка ещё нет, или он испортился. Telegram пришлёт его снова.
            return new Catalog();
        }
    }
}
