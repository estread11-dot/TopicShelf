using TopicShelf.Files;
using TopicShelf.Telegram;
using TopicShelf.Work;

namespace TopicShelf.Ui;

/// <summary>Чем можно помочь файлам, которые сами не сдвинутся.</summary>
[Flags]
public enum Remedy
{
    None = 0,
    OpenFolder = 1,

    /// <summary>Загрузить файлы, которые лежали в папке до подключения группы.</summary>
    Approve = 2,

    CreateTopic = 4,
    Retry = 8,

    /// <summary>Стереть повторы с компьютера.</summary>
    EraseTwins = 16,

    /// <summary>Загрузить повторы ещё раз.</summary>
    SendAgain = 32,

    ShowInTelegram = 64,
}

/// <summary>Одинаковая беда у одного или многих файлов.</summary>
public sealed record AttentionInfo(string Key, string Title, string Text, Remedy Remedies, IReadOnlyList<FileItem> Files)
{
    /// <summary>Папка, о которой речь: её имя внутри папки группы.</summary>
    public string Folder { get; init; } = "";

    public long ChatId { get; init; }
}

/// <summary>Собирает файлы, которым нужен пользователь, и объясняет, что делать.</summary>
public static class Attention
{
    /// <param name="items">Файлы, которые ждут пользователя.</param>
    /// <param name="place">По файлу находит номер группы, её название и имя папки внутри папки группы.</param>
    public static IReadOnlyList<AttentionInfo> Of(IEnumerable<FileItem> items, Func<FileItem, (long ChatId, string Group, string Folder)> place) =>
        [.. items.GroupBy(item =>
        {
            var (chat, group, folder) = place(item);
            return (item.State, item.Issue, Reason: item.Refusal?.Reason, Why: item.State == FileState.Refused ? item.Refusal?.Text : null, Chat: chat, Group: group, Folder: folder);
        })
        .OrderBy(group => Order(group.Key.State)).ThenBy(group => group.Key.Folder, NaturalOrder.Instance)
        .Select(group =>
        {
            var files = group.OrderBy(item => item.Order).ToList();
            var (title, text, remedies) = Explain(files, group.Key.Group, group.Key.Folder);
            return new AttentionInfo($"{group.Key}", title, text, remedies, files) { Folder = group.Key.Folder, ChatId = group.Key.Chat };
        })];

    private static int Order(FileState state) => state switch
    {
        FileState.NoShelf => 0,
        FileState.Blocked => 1,
        FileState.Refused or FileState.Mismatch => 2,
        FileState.Erasing => 3,
        FileState.Duplicate => 4,
        _ => 5,
    };

    private static (string Title, string Text, Remedy Remedies) Explain(List<FileItem> files, string group, string folder)
    {
        var first = files[0];
        var count = Words.Files(files.Count);
        var size = Words.Size(files.Sum(file => file.Size));
        var one = files.Count == 1;
        var category = first.Shelf?.Category is { Length: > 0 } name ? name : folder.Length > 0 ? folder : group;
        return first.State switch
        {
            FileState.NoShelf => first.Issue switch
            {
                FolderIssue.NotApproved => ($"В папке «{group}» уже {Words.Form(files.Count, "лежал", "лежало", "лежало")} {count}, {size}",
                    "Они были там до подключения группы. Загрузить их в Telegram и стереть с компьютера?", Remedy.Approve | Remedy.OpenFolder),
                FolderIssue.Unnamed => ("Папке нужно название",
                    $"Папка в группе «{group}» называется «{folder}». Переименуйте её, и программа создаст категорию с таким же названием.", Remedy.OpenFolder),
                FolderIssue.NeedsConsent => ($"В группе «{group}» нет категории «{folder}»",
                    $"Группа не ваша, поэтому программа сначала спрашивает. Новую категорию увидят все участники. Ждёт {count}.", Remedy.CreateTopic | Remedy.OpenFolder),
                FolderIssue.NoRight => ($"В группе «{group}» нет категории «{folder}»",
                    $"Создавать категории в этой группе вам не разрешено. Переложите {count} в папку другой категории.", Remedy.OpenFolder),
                FolderIssue.Failed => ($"Не получилось создать категорию «{folder}»",
                    $"Telegram отказался создать её в группе «{group}». Попробуйте ещё раз или измените название папки.", Remedy.CreateTopic | Remedy.OpenFolder),
                FolderIssue.TopicGone => ($"Категорию «{category}» удалили в Telegram",
                    $"Ждёт {count}. Создайте категорию заново или переложите файлы в другую папку.", Remedy.CreateTopic | Remedy.OpenFolder),
                FolderIssue.TopicClosed => ($"Категория «{category}» закрыта",
                    $"Владелец группы «{group}» запретил писать в неё. Когда её откроют, файлы уйдут сами. Ждёт {count}.", Remedy.OpenFolder),
                _ => ($"Группа «{group}» не принимает файлы",
                    "Её удалили, вы из неё вышли или вам запретили отправлять туда файлы. Файлы остались на месте.", Remedy.OpenFolder),
            },
            FileState.Duplicate => (one ? $"«{first.Name}» уже есть в категории «{category}»" : $"{count} уже есть в категории «{category}»",
                one ? "Точно такой же файл программа загрузила раньше, второй раз она его не отправит."
                    : "Точно такие же файлы программа загрузила раньше, второй раз она их не отправит.",
                Remedy.EraseTwins | Remedy.SendAgain | (one ? Remedy.ShowInTelegram : Remedy.None)),
            FileState.TooBig => (one ? $"«{first.Name}» слишком большой" : $"{count} слишком {Words.Form(files.Count, "большой", "большие", "большие")}",
                $"Telegram принимает файлы до 2 ГБ, а с подпиской Premium до 4 ГБ. {(one ? $"Этот весит {size}." : "")} Файлы остались на месте.".Replace("  ", " "), Remedy.OpenFolder),
            FileState.Empty => (one ? $"«{first.Name}» пустой" : $"{count} {Words.Form(files.Count, "пустой", "пустые", "пустые")}",
                "Внутри ничего нет, а пустые файлы Telegram не принимает.", Remedy.OpenFolder),
            FileState.Shortcut => (one ? $"«{first.Name}» — это ярлык" : $"{count} — это ярлыки",
                "Ярлык только показывает на файл, который лежит в другом месте. Положите в папку сам файл.", Remedy.OpenFolder),
            FileState.Erasing when first.Refusal is not null => (one ? $"«{first.Name}» пока остаётся на компьютере" : $"{count} пока {Words.Form(files.Count, "остаётся", "остаются", "остаются")} на компьютере",
                "Программа не смогла проверить, что файл всё ещё в группе, а без этого не стирает. Она попробует снова сама.", Remedy.Retry | Remedy.OpenFolder),
            FileState.Erasing => (one ? $"«{first.Name}» загружен, но не стирается" : $"{count} {Words.Form(files.Count, "загружен", "загружены", "загружены")}, но не {Words.Form(files.Count, "стирается", "стираются", "стираются")}",
                "Файл уже в Telegram, но его держит другая программа, например плеер. Закройте её. Второй раз файл не загрузится.", Remedy.Retry | Remedy.OpenFolder),
            FileState.Mismatch => (one ? $"Проверьте «{first.Name}» в группе" : $"Проверьте {count} в группе «{group}»",
                "Telegram сообщил другой размер файла, поэтому программа не стала стирать его с компьютера.", Remedy.OpenFolder),
            FileState.Blocked => first.Refusal?.Reason == RefusalReason.NoRights
                ? ($"В группе «{group}» такие файлы запрещены", $"Владелец не разрешает отправлять файлы этого вида. Ждёт {count}. Если разрешит, они уйдут сами.", Remedy.Retry | Remedy.OpenFolder)
                : ($"Категория «{category}» не принимает файлы", $"Программа попробует снова сама. Ждёт {count}.", Remedy.Retry | Remedy.OpenFolder),
            _ => (one ? $"Telegram не принял «{first.Name}»" : $"Telegram не принял {count}",
                $"Файлы остались на месте. Ответ Telegram: {first.Refusal?.Text}", Remedy.Retry | Remedy.OpenFolder),
        };
    }
}
