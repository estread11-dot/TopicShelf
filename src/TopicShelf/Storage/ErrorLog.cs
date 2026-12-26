namespace TopicShelf.Storage;

/// <summary>Журнал сбоев самой программы. Ключей, номеров и названий чатов в нём не бывает.</summary>
public static class ErrorLog
{
    private const long MaxSize = 512 * 1024;
    private static readonly Lock Gate = new();
    private static string? path;

    public static void Open(string file) => path = file;

    public static void Write(string place, Exception error)
    {
        if (path is null) return;
        lock (Gate)
        {
            try
            {
                if (File.Exists(path) && new FileInfo(path).Length > MaxSize) File.Delete(path);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.AppendAllText(path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {place}{Environment.NewLine}{error}{Environment.NewLine}{Environment.NewLine}");
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    /// <summary>Запускает работу, результата которой никто не ждёт. Сбой не теряется, а попадает в журнал.</summary>
    public static async void Watch(this Task work, string place)
    {
        try
        {
            await work.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception e)
        {
            Write(place, e);
        }
    }
}
