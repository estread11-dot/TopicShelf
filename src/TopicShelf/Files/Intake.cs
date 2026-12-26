using System.Runtime.InteropServices;

namespace TopicShelf.Files;

/// <summary>Кладёт файлы, которые пользователь перетащил в окно или выбрал скрепкой, в папку категории.</summary>
public static partial class Intake
{
    /// <summary>Недокопированный файл. Обход папок такие пропускает.</summary>
    private const string Unfinished = ".part";

    /// <summary>Сколько всего весит выбранное, вместе с вложенными папками.</summary>
    public static (int Files, long Bytes) Measure(IEnumerable<string> paths)
    {
        var found = Expand(paths, "").ToList();
        return (found.Count, found.Sum(item => new FileInfo(item.Source).Length));
    }

    /// <summary>
    /// Кладёт выбранное в папку. Папки кладёт целиком, как вложенные.
    /// </summary>
    /// <param name="paths">Файлы и папки.</param>
    /// <param name="folder">Папка категории.</param>
    /// <param name="move">Перенести: тогда исходный файл сотрётся вместе с этим, когда загрузится.</param>
    /// <param name="progress">Сколько байт готово.</param>
    /// <param name="stop">Прервать. Уже положенное остаётся, недокопированное стирается.</param>
    public static void Place(IEnumerable<string> paths, string folder, bool move, Action<long> progress, CancellationToken stop)
    {
        var done = 0L;
        foreach (var (source, inner) in Expand(paths, "").ToList())
        {
            stop.ThrowIfCancellationRequested();
            var size = new FileInfo(source).Length;
            var place = Directory.CreateDirectory(Path.Combine(folder, inner)).FullName;
            if (string.Equals(Path.GetDirectoryName(source), place, StringComparison.OrdinalIgnoreCase)) continue;
            var target = Path.Combine(place, FreeName(place, Path.GetFileName(source)));
            if (move) Move(source, target, step => progress(done + step), stop);
            else if (!CreateHardLinkW(target, source, 0)) Copy(source, target, step => progress(done + step), stop);
            done += size;
            progress(done);
        }
    }

    private static IEnumerable<(string Source, string Inner)> Expand(IEnumerable<string> paths, string inner)
    {
        foreach (var path in paths)
        {
            if (File.Exists(path)) yield return (path, inner);
            else if (Directory.Exists(path))
                foreach (var file in Scanner.Files(path, deep: true))
                    yield return (file.Path, Path.Combine(inner, Path.GetFileName(Path.TrimEndingDirectorySeparator(path)), Path.GetRelativePath(path, Path.GetDirectoryName(file.Path)!)));
        }
    }

    private static void Move(string source, string target, Action<long> progress, CancellationToken stop)
    {
        if (string.Equals(Path.GetPathRoot(source), Path.GetPathRoot(target), StringComparison.OrdinalIgnoreCase))
        {
            File.Move(source, target);
            return;
        }
        Copy(source, target, progress, stop);
        File.Delete(source);
    }

    private static void Copy(string source, string target, Action<long> progress, CancellationToken stop)
    {
        var unfinished = target + Unfinished;
        try
        {
            using (var from = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.SequentialScan))
            using (var to = new FileStream(unfinished, FileMode.Create, FileAccess.Write, FileShare.None, 1))
            {
                var buffer = new byte[4 << 20];
                for (var done = 0L; from.Read(buffer) is var read and > 0;)
                {
                    stop.ThrowIfCancellationRequested();
                    to.Write(buffer, 0, read);
                    progress(done += read);
                }
                to.Flush(flushToDisk: true);
            }
            File.SetLastWriteTimeUtc(unfinished, File.GetLastWriteTimeUtc(source));
            File.Move(unfinished, target);
        }
        catch
        {
            File.Delete(unfinished);
            throw;
        }
    }

    private static string FreeName(string folder, string name)
    {
        var (stem, kind) = (Path.GetFileNameWithoutExtension(name), Path.GetExtension(name));
        return FolderNames.Free(stem, busy => File.Exists(Path.Combine(folder, busy + kind)) || File.Exists(Path.Combine(folder, busy + kind + Unfinished))) + kind;
    }

    /// <summary>
    /// Второе имя того же файла на том же диске: не занимает места и появляется мгновенно. Когда файл
    /// загрузится, программа сотрёт только это имя, а исходный файл останется на месте.
    /// </summary>
    [LibraryImport("kernel32", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateHardLinkW(string link, string existing, nint security);
}
