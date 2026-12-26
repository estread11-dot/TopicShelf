namespace TopicShelf.Storage;

/// <summary>Где программа хранит своё: настройки, вход и память о загруженных файлах.</summary>
public sealed record AppPaths(string Home)
{
    public string Options => Path.Combine(Home, "settings.json");
    public string Secrets => Path.Combine(Home, "secrets.bin");
    public string Ledger => Path.Combine(Home, "ledger.jsonl");
    public string Account => Path.Combine(Home, "account");
    public string Covers => Path.Combine(Home, "covers");
    public string Thumbs => Path.Combine(Home, "thumbs");
    public string Papers => Path.Combine(Home, "papers");
    public string Errors => Path.Combine(Home, "errors.log");

    public static AppPaths Default { get; } = new(
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TopicShelf"));
}

public static class SafeFile
{
    /// <summary>Записывает файл целиком или не трогает прежний: оборваться посередине запись не может.</summary>
    public static void Write(string path, ReadOnlySpan<byte> content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".new";
        using (var file = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            file.Write(content);
            file.Flush(flushToDisk: true);
        }
        File.Move(temp, path, overwrite: true);
    }
}
