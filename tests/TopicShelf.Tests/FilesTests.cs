using TopicShelf.Files;
using TopicShelf.Telegram;
using TopicShelf.Work;

namespace TopicShelf.Tests;

public sealed class FilesTests : IDisposable
{
    private readonly TempFolder temp = new();

    private static FileStamp StampOf(string path)
    {
        using var guard = FileGuard.TryOpen(path)!;
        return guard.Stamp;
    }

    [Fact]
    public async Task A_guarded_file_can_be_read_but_not_changed()
    {
        var path = temp.File("a.bin", "лиса");
        using var guard = FileGuard.TryOpen(path)!;
        Assert.Equal(Lab.HashOf("лиса"), await guard.Hash());
        Assert.Equal("лиса", File.ReadAllText(path));
        Assert.Throws<IOException>(() => File.WriteAllText(path, "волк"));
        Assert.Throws<IOException>(() => File.Delete(path));
        Assert.Throws<IOException>(() => File.Move(path, path + "2"));
        // Так файл открывает TDLib: только чтение, остальным разрешено всё.
        using var library = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        Assert.Equal(8, library.Length);
    }

    [Fact]
    public void A_file_that_is_still_being_written_is_not_taken()
    {
        var path = temp.File("a.bin");
        using (new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.Read)) Assert.Null(FileGuard.TryOpen(path));
        using (var guard = FileGuard.TryOpen(path)) Assert.NotNull(guard);
        Assert.Null(FileGuard.TryOpen(temp["нет такого"]));
    }

    [Fact]
    public void Erases_exactly_the_file_that_was_sent()
    {
        var path = temp.File("a.bin");
        Assert.Equal(EraseResult.Done, Eraser.Erase(path, StampOf(path), toBin: false));
        Assert.False(File.Exists(path));
        Assert.Equal(EraseResult.AlreadyGone, Eraser.Erase(path, default, toBin: false));
        Assert.Equal(EraseResult.AlreadyGone, Eraser.Erase(temp[@"нет\папки"], default, toBin: false));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Never_erases_a_changed_or_replaced_file(bool toBin)
    {
        var path = temp.File("a.bin", "лиса");
        var stamp = StampOf(path);
        File.WriteAllText(path, "волк");
        Assert.Equal(EraseResult.Different, Eraser.Erase(path, stamp, toBin));

        // Другой файл с тем же именем, размером и датой.
        File.SetLastWriteTimeUtc(path, stamp.Changed);
        var other = temp.File("b.bin", "рысь");
        File.SetLastWriteTimeUtc(other, stamp.Changed);
        File.Delete(path);
        File.Move(other, path);
        Assert.Equal(EraseResult.Different, Eraser.Erase(path, stamp, toBin));
        Assert.Equal("рысь", File.ReadAllText(path));
    }

    [Fact]
    public void A_file_held_by_another_program_stays()
    {
        var path = temp.File("a.bin");
        var stamp = StampOf(path);
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)) Assert.Equal(EraseResult.Refused, Eraser.Erase(path, stamp, toBin: false));
        Assert.True(File.Exists(path));
        Assert.Equal(EraseResult.Done, Eraser.Erase(path, stamp, toBin: false));
    }

    [Fact]
    public void Erases_read_only_files_too()
    {
        var path = temp.File("a.bin");
        File.SetAttributes(path, FileAttributes.ReadOnly);
        Assert.Equal(EraseResult.Done, Eraser.Erase(path, StampOf(path), toBin: false));
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void Works_with_very_long_paths()
    {
        var folder = temp.Path;
        while (folder.Length < 300) folder = Path.Combine(folder, new string('д', 40));
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "лиса.bin");
        File.WriteAllText(path, "лиса");
        Assert.Equal(EraseResult.Done, Eraser.Erase(path, StampOf(path), toBin: false));
        Assert.False(File.Exists(path));
        Assert.NotNull(Native.FolderId(folder));
    }

    [Fact]
    public void A_folder_keeps_its_number_after_renaming()
    {
        var folder = Directory.CreateDirectory(temp["Коты"]).FullName;
        var number = Native.FolderId(folder);
        Directory.Move(folder, temp["Кошки"]);
        Assert.Equal(number, Native.FolderId(temp["Кошки"]));
        Assert.NotEqual(number, Native.FolderId(Directory.CreateDirectory(temp["Коты"]).FullName));
        Assert.Null(Native.FolderId(temp["нет такой"]));
    }

    [Fact]
    public void Finds_files_in_inner_folders_and_skips_service_ones()
    {
        temp.File("лиса.mp4");
        temp.File(@"Зима\лиса 2.mp4");
        foreach (var service in (string[])["desktop.ini", "Thumbs.db", "~$документ.docx", "фильм.mp4.crdownload", "фильм.part", "a.tmp"]) temp.File(service);
        File.SetAttributes(temp.File("скрытый.mp4"), FileAttributes.Hidden);
        Assert.Equal(["лиса 2.mp4", "лиса.mp4"], Scanner.Files(temp.Path, deep: true).Select(file => Path.GetFileName(file.Path)).Order());
        Assert.Equal(["лиса.mp4"], Scanner.Files(temp.Path, deep: false).Select(file => Path.GetFileName(file.Path)));
        Assert.Empty(Scanner.Files(temp["нет такой"], deep: true));
    }

    [Fact]
    public void Does_not_follow_links_to_other_places()
    {
        using var outside = new TempFolder();
        outside.File("чужое.txt");
        Directory.CreateDirectory(temp["Коты"]);
        // Соединение папок (junction) можно создать без прав администратора.
        using var made = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{temp["Ссылка"]}\" \"{outside.Path}\"") { CreateNoWindow = true, RedirectStandardOutput = true })!;
        made.WaitForExit();
        Assert.True(Directory.Exists(temp["Ссылка"]));
        Assert.Empty(Scanner.Files(temp.Path, deep: true));
        Assert.Equal(["Коты"], Scanner.Folders(temp.Path).Select(folder => folder.Name));
        Directory.Delete(temp["Ссылка"]);
    }

    [Theory]
    [InlineData("Лисы", "Лисы")]
    [InlineData("  Лисы   и  волки ", "Лисы и волки")]
    [InlineData("Фото: 2025/2026", "Фото - 2025-2026")]
    [InlineData("Что? Где? Когда?", "Что Где Когда")]
    [InlineData("Конец.", "Конец")]
    [InlineData("???", "Без названия")]
    [InlineData("con", "_con")]
    [InlineData("Котики 🐈", "Котики 🐈")]
    public void Makes_folder_names_windows_allows(string title, string folder)
    {
        Assert.Equal(folder, FolderNames.ForFolder(title));
        Directory.CreateDirectory(temp[folder]);
        Assert.Equal(folder, Scanner.Folders(temp.Path).Single().Name);
    }

    [Fact]
    public void Recognizes_the_same_name_and_unnamed_folders()
    {
        Assert.True(FolderNames.Same("Фото: 2025", "фото - 2025"));
        Assert.False(FolderNames.Same("Коты", "Кошки"));
        Assert.True(FolderNames.IsUnnamed("Новая папка"));
        Assert.True(FolderNames.IsUnnamed("Новая папка (3)"));
        Assert.False(FolderNames.IsUnnamed("Новая папка с котами"));
        Assert.Equal("Лисы (3)", FolderNames.Free("Лисы", name => name is "Лисы" or "Лисы (2)"));
        Assert.True(FolderNames.ForFolder(new string('ы', 79) + "🐈🐈").Length <= 80);
    }

    public void Dispose() => temp.Dispose();
}

public sealed class LedgerTests : IDisposable
{
    private readonly TempFolder temp = new();
    private readonly HandTime time = new();

    private Ledger Open() => new(temp["ledger.jsonl"], time);

    private static Delivery Fox(string id = "1", int topic = 5, string hash = "отпечаток") => new()
    {
        Id = id, ChatId = -100, TopicId = topic, Path = @"D:\Папка\Лисы\лиса.mp4", Hash = hash, Kind = ParcelKind.Video,
        Stamp = new FileStamp("диск:файл", 1234, new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc).AddTicks(1234567)),
        Group = "Животные", Category = "Лисы",
    };

    [Fact]
    public void Remembers_every_step_after_restart()
    {
        using (var ledger = Open()) ledger.Begin(Fox());
        using (var ledger = Open())
        {
            var begun = Assert.Single(ledger.Unfinished);
            Assert.Equal(Fox() with { Begun = time.GetUtcNow() }, begun);
            time.Pass(TimeSpan.FromMinutes(5));
            ledger.Sent("1", 777);
        }
        using (var ledger = Open())
        {
            Assert.Empty(ledger.Unfinished);
            var sent = Assert.Single(ledger.NotErased);
            Assert.Equal((777, time.GetUtcNow()), (sent.MessageId, sent.SentAt));
            ledger.Finish("1");
        }
        using (var ledger = Open())
        {
            Assert.Empty(ledger.NotErased);
            Assert.Equal("1", Assert.Single(ledger.Twins(-100, 5, "отпечаток", compressed: true)).Id);
        }
    }

    [Fact]
    public void A_twin_is_the_same_content_in_the_same_category()
    {
        using var ledger = Open();
        ledger.Begin(Fox());
        Assert.Empty(ledger.Twins(-100, 5, "отпечаток", compressed: true));
        ledger.Sent("1", 777);
        Assert.Single(ledger.Twins(-100, 5, "отпечаток", compressed: true));
        Assert.Empty(ledger.Twins(-100, 6, "отпечаток", compressed: true));
        Assert.Empty(ledger.Twins(-200, 5, "отпечаток", compressed: true));
        Assert.Empty(ledger.Twins(-100, 5, "другой", compressed: true));
        ledger.Forget("1");
        Assert.Empty(ledger.All);
    }

    [Fact]
    public void A_torn_last_line_harms_nothing()
    {
        using (var ledger = Open())
        {
            ledger.Begin(Fox("1"));
            ledger.Sent("1", 777);
        }
        File.AppendAllText(temp["ledger.jsonl"], """{"e":"begin","id":"2","chat":-1""");
        using (var ledger = Open())
        {
            Assert.Equal("1", Assert.Single(ledger.All).Id);
            ledger.Begin(Fox("3"));
        }
        using (var ledger = Open()) Assert.Equal(["1", "3"], ledger.All.Select(item => item.Id));
    }

    [Fact]
    public void Follows_a_group_that_changed_its_number()
    {
        using (var ledger = Open())
        {
            ledger.Begin(Fox());
            ledger.Sent("1", 777);
            ledger.MoveChat(-100, -200);
        }
        using (var ledger = Open()) Assert.Single(ledger.Twins(-200, 5, "отпечаток", compressed: true));
    }

    [Fact]
    public void Shrinks_without_forgetting()
    {
        using (var ledger = Open())
        {
            for (var number = 0; number < 400; number++)
            {
                ledger.Begin(Fox($"{number}", hash: $"{number}"));
                if (number == 7) ledger.Sent("7", 777);
                else ledger.Drop($"{number}");
            }
            for (var number = 0; number < 300; number++) ledger.MoveChat(-1, -2);
        }
        var before = new FileInfo(temp["ledger.jsonl"]).Length;
        using (var ledger = Open()) Assert.Equal((777, DeliveryState.Sent), (ledger.All.Single().MessageId, ledger.All.Single().State));
        Assert.True(new FileInfo(temp["ledger.jsonl"]).Length < before / 100);
        using (var ledger = Open()) Assert.Equal(Fox("7", hash: "7") with { Begun = time.GetUtcNow(), SentAt = time.GetUtcNow(), MessageId = 777, State = DeliveryState.Sent }, ledger.All.Single());
    }

    public void Dispose() => temp.Dispose();
}
