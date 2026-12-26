namespace TopicShelf.Work;

/// <summary>Сообщает, что в главной папке что-то изменилось. Подробности узнаёт обход папок.</summary>
public sealed class RootWatcher : IDisposable
{
    private FileSystemWatcher? watcher;
    private string root = "";

    public event Action? Changed;

    /// <summary>Следит за папкой. Если она пропала или сменилась, начинает заново.</summary>
    public void Follow(string folder)
    {
        if (watcher is { EnableRaisingEvents: true } && root == folder) return;
        Drop();
        if (!Directory.Exists(folder)) return;
        try
        {
            var next = new FileSystemWatcher(folder)
            {
                IncludeSubdirectories = true,
                InternalBufferSize = 64 * 1024,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.Size | NotifyFilters.LastWrite,
            };
            next.Created += (_, _) => Changed?.Invoke();
            next.Deleted += (_, _) => Changed?.Invoke();
            next.Renamed += (_, _) => Changed?.Invoke();
            next.Changed += (_, _) => Changed?.Invoke();
            next.Error += (_, _) =>
            {
                // Событий слишком много или диск отключили. Обход папок всё равно ничего не пропустит.
                next.EnableRaisingEvents = false;
                Changed?.Invoke();
            };
            next.EnableRaisingEvents = true;
            (watcher, root) = (next, folder);
        }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException)
        {
            // Некоторые сетевые диски не умеют сообщать об изменениях. Остаётся обход по расписанию.
        }
    }

    public void Dispose() => Drop();

    private void Drop()
    {
        watcher?.Dispose();
        watcher = null;
    }
}
