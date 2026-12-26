using System.ComponentModel;
using System.Diagnostics;
using Microsoft.Win32;
using TopicShelf.Storage;
using TopicShelf.Telegram;

namespace TopicShelf.Ui;

/// <summary>Открывает папки в Проводнике, а группы и сообщения — в Telegram.</summary>
public static class Links
{
    public static void Folder(string path)
    {
        if (Directory.Exists(path)) Start("explorer.exe", $"\"{path}\"");
    }

    /// <summary>Открывает папку и выделяет в ней файл.</summary>
    public static void File(string path)
    {
        if (System.IO.File.Exists(path)) Start("explorer.exe", $"/select,\"{path}\"");
        else if (Path.GetDirectoryName(path) is { } folder) Folder(folder);
    }

    public static void Site(string address) => Start(address);

    public static bool CanOpen(long chatId) => Groups.IsSupergroup(chatId);

    public static void Group(long chatId, int topicId) => Telegram(chatId, topicId == 0 ? "" : $"&thread={topicId}", topicId == 0 ? 1 : topicId);

    public static void Message(long chatId, int topicId, long messageId) => Telegram(chatId, topicId == 0 ? "" : $"&thread={topicId}", messageId >> 20);

    private static void Telegram(long chatId, string thread, long post)
    {
        if (!CanOpen(chatId)) return;
        var channel = Groups.SupergroupId(chatId);
        // Если Telegram установлен на компьютере, открываем сразу в нём, иначе — страницу в браузере.
        using var installed = Registry.ClassesRoot.OpenSubKey(@"tg\shell\open\command");
        Start(installed is not null ? $"tg://privatepost?channel={channel}&post={post}{thread}" : $"https://t.me/c/{channel}/{post}");
    }

    private static void Start(string file, string arguments = "")
    {
        try
        {
            Process.Start(new ProcessStartInfo(file, arguments) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception e) when (e is Win32Exception or FileNotFoundException)
        {
            ErrorLog.Write("Открытие ссылки", e);
        }
    }
}
