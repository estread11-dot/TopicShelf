namespace TopicShelf.Files;

/// <summary>Файл, найденный в папке.</summary>
public readonly record struct FoundFile(string Path, long Size, DateTime Changed);

/// <summary>Обходит папку категории вместе с вложенными и отбирает то, что надо загрузить.</summary>
public static class Scanner
{
    private static readonly HashSet<string> ServiceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "desktop.ini", "thumbs.db", ".ds_store",
    };

    /// <summary>Недокачанное браузерами и торрентами, временные файлы программ.</summary>
    private static readonly HashSet<string> UnfinishedKinds = new(StringComparer.OrdinalIgnoreCase)
    {
        ".tmp", ".temp", ".part", ".partial", ".crdownload", ".download", ".opdownload", ".!ut", ".!qb", ".aria2",
    };

    public static bool IsService(string name) =>
        ServiceNames.Contains(name) || name.StartsWith("~$", StringComparison.Ordinal) || UnfinishedKinds.Contains(Path.GetExtension(name));

    /// <summary>Файлы папки. <paramref name="deep"/> — вместе с вложенными папками.</summary>
    public static IEnumerable<FoundFile> Files(string folder, bool deep)
    {
        var waiting = new Stack<DirectoryInfo>([new DirectoryInfo(folder)]);
        while (waiting.TryPop(out var current))
        {
            foreach (var item in Items(current))
            {
                if (IsHidden(item) || IsLink(item)) continue;
                if (item is DirectoryInfo inner)
                {
                    if (deep) waiting.Push(inner);
                }
                else if (item is FileInfo file && !IsService(file.Name))
                {
                    // Список папки у жёстких ссылок бывает устаревшим, поэтому спрашиваем у самого файла.
                    file.Refresh();
                    if (file.Exists) yield return new FoundFile(file.FullName, file.Length, file.LastWriteTimeUtc);
                }
            }
        }
    }

    /// <summary>В папке точно нет файлов. Если какую-то её часть прочитать не удалось, это «не точно».</summary>
    public static bool IsEmpty(string folder)
    {
        try
        {
            return !new DirectoryInfo(folder).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = false, AttributesToSkip = FileAttributes.ReparsePoint })
                .Any(file => !IsHidden(file) && !IsService(file.Name));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Обычные папки внутри: без скрытых, служебных и ссылок на другие места.</summary>
    public static IEnumerable<DirectoryInfo> Folders(string folder) =>
        Items(new DirectoryInfo(folder)).OfType<DirectoryInfo>().Where(item => !IsHidden(item) && !IsLink(item));

    private static FileSystemInfo[] Items(DirectoryInfo folder)
    {
        try
        {
            return folder.GetFileSystemInfos();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Папку как раз переименовали или стёрли. При следующем обходе всё встанет на место.
            return [];
        }
    }

    private static bool IsHidden(FileSystemInfo item) => (item.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0;

    /// <summary>Ссылка ведёт в другое место диска. Идти по ней нельзя: можно стереть чужое.</summary>
    private static bool IsLink(FileSystemInfo item) =>
        (item.Attributes & FileAttributes.ReparsePoint) != 0 && item.LinkTarget is not null;
}
