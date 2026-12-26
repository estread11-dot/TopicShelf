using System.Collections.ObjectModel;
using TopicShelf.Telegram;
using TopicShelf.Ui;
using TopicShelf.Work;

namespace TopicShelf.Tests;

public sealed class WordsTests
{
    [Theory]
    [InlineData(1, "1 файл")]
    [InlineData(2, "2 файла")]
    [InlineData(5, "5 файлов")]
    [InlineData(11, "11 файлов")]
    [InlineData(12, "12 файлов")]
    [InlineData(21, "21 файл")]
    [InlineData(1284, "1 284 файла")]
    public void Endings_are_right(int number, string text) => Assert.Equal(text, Words.Files(number).Replace('\u00A0', ' '));

    [Theory]
    [InlineData(0, "0 Б")]
    [InlineData(1536, "2 КБ")]
    [InlineData(20_823_749, "19,9 МБ")]
    [InlineData(1_050_000_000, "1 ГБ")]
    [InlineData(4_194_304_000, "3,9 ГБ")]
    [InlineData(2_000_000_000_000, "1,8 ТБ")]
    public void Sizes_are_short(long bytes, string text) => Assert.Equal(text, Words.Size(bytes));

    [Fact]
    public void Time_is_told_without_false_precision()
    {
        Assert.Equal("меньше минуты", Words.Left(TimeSpan.FromSeconds(20)));
        Assert.Equal("примерно 1 мин", Words.Left(TimeSpan.FromSeconds(70)));
        Assert.Equal("примерно 1 ч 20 мин", Words.Left(TimeSpan.FromMinutes(83)));
        Assert.Equal("примерно 12 ч", Words.Left(TimeSpan.FromHours(12.5)));
        Assert.Equal("больше суток", Words.Left(TimeSpan.FromDays(3)));

        var now = new DateTimeOffset(2026, 12, 26, 18, 0, 0, TimeZoneInfo.Local.GetUtcOffset(new DateTime(2026, 12, 26)));
        Assert.Equal("сегодня, 14:05", Words.When(now.Date.AddHours(14).AddMinutes(5), now));
        Assert.Equal("вчера, 09:00", Words.When(now.Date.AddDays(-1).AddHours(9), now));
        Assert.Equal("3 декабря, 09:00", Words.When(new DateTime(2026, 12, 3, 9, 0, 0), now));
        Assert.Equal("3 декабря 2025", Words.When(new DateTime(2025, 12, 3, 9, 0, 0), now));
    }

    [Fact]
    public void Typing_mistakes_in_the_key_are_forgiven()
    {
        Assert.Equal("ace0011", Messages.CleanHash("АСЕ оo l-i! ж"));
        Assert.Equal("0123 4567 89", Messages.SplitHash("0123456789"));
        Assert.Equal(32, Messages.CleanHash(new string('a', 50)).Length);
    }

    [Fact]
    public void Keys_are_found_in_a_copied_page()
    {
        const string page = """
            App configuration
            App api_id:
            1234567
            App api_hash:
            0123456789ABCDEF0123456789abcdef
            App title: Полочки
            Test configuration: 149.154.167.40:443
            """;
        Assert.Equal(("1234567", "0123456789abcdef0123456789abcdef"), Messages.FindKeys(page));
        Assert.Equal((null, null), Messages.FindKeys("просто текст 12"));
    }

    [Theory]
    [InlineData(400, "API_ID_INVALID", "не подходят")]
    [InlineData(400, "PHONE_CODE_INVALID", "Код не подошёл")]
    [InlineData(400, "PASSWORD_HASH_INVALID", "Пароль не подошёл")]
    [InlineData(429, "Too Many Requests: retry after 7300", "подождать 3 ч")]
    [InlineData(400, "Can't lock file, because it is already in use", "уже запущена")]
    [InlineData(500, "Request aborted", "Нет связи")]
    [InlineData(400, "SOMETHING_NEW", "SOMETHING_NEW")]
    public void Refusals_are_explained(int code, string text, string part) => Assert.Contains(part, Messages.SignIn(new TdError(code, text)));

    [Fact]
    public void Some_folders_cannot_be_the_main_one()
    {
        Assert.NotNull(Places.Refusal(@"D:\"));
        Assert.NotNull(Places.Refusal(Environment.GetFolderPath(Environment.SpecialFolder.Windows)));
        Assert.NotNull(Places.Refusal(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Папка")));
        Assert.NotNull(Places.Refusal(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)));
        Assert.Null(Places.Refusal(Places.DefaultRoot));
        Assert.Null(Places.Refusal(@"D:\Видео"));
    }

    [Fact]
    public void A_list_changes_without_being_rebuilt()
    {
        var shown = new ObservableCollection<string> { "а", "б", "в", "г" };
        var resets = 0;
        shown.CollectionChanged += (_, change) => resets += change.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset ? 1 : 0;
        shown.Become(["в", "а", "д", "г", "е"]);
        Assert.Equal(["в", "а", "д", "г", "е"], shown);
        shown.Become([]);
        Assert.Empty(shown);
        Assert.Equal(0, resets);
    }
}

public sealed class AttentionTests
{
    private static long order;

    private static FileItem File(FileState state, string name = "лиса.mp4", FolderIssue issue = FolderIssue.None, Refusal? refusal = null, int attempts = 0) => new()
    {
        Path = $@"D:\Папка\Животные\Лисы\{name}", Size = 1 << 20, Changed = default, State = state, Issue = issue, Refusal = refusal, Attempts = attempts,
        Shelf = new Shelf(-100, 5, "Животные", "Лисы"), Order = ++order,
    };

    private static AttentionInfo Single(params FileItem[] items) => Assert.Single(Attention.Of(items, _ => (-100, "Животные", "Лисы")));

    [Fact]
    public void Similar_troubles_are_told_once()
    {
        var info = Single(File(FileState.Duplicate, "1.mp4"), File(FileState.Duplicate, "2.mp4"), File(FileState.Duplicate, "3.mp4"));
        Assert.Equal("3 файла уже есть в категории «Лисы»", info.Title);
        Assert.Equal(Remedy.EraseTwins | Remedy.SendAgain, info.Remedies);
        Assert.Equal("«лиса.mp4» уже есть в категории «Лисы»", Single(File(FileState.Duplicate)).Title);
        Assert.Equal(2, Attention.Of([File(FileState.Duplicate), File(FileState.Empty)], _ => (-100, "Животные", "Лисы")).Count);
    }

    [Fact]
    public void Every_trouble_has_words_and_a_way_out()
    {
        var troubles = new List<FileItem>
        {
            File(FileState.Duplicate), File(FileState.TooBig), File(FileState.Empty), File(FileState.Shortcut), File(FileState.Mismatch),
            File(FileState.Erasing, attempts: 3), File(FileState.Refused, refusal: new Refusal(RefusalReason.Rejected, "MEDIA_INVALID")),
            File(FileState.Blocked, refusal: new Refusal(RefusalReason.NoRights)), File(FileState.Blocked, refusal: new Refusal(RefusalReason.TopicClosed)),
        };
        troubles.AddRange(Enum.GetValues<FolderIssue>().Where(issue => issue is not (FolderIssue.None or FolderIssue.Pending)).Select(issue => File(FileState.NoShelf, issue: issue)));
        foreach (var trouble in troubles)
        {
            Assert.True(trouble.NeedsAttention);
            var info = Single(trouble);
            Assert.NotEqual(Remedy.None, info.Remedies);
            Assert.All((string[])[info.Title, info.Text], text =>
            {
                Assert.True(text.Length > 5, text);
                Assert.DoesNotContain("«»", text);
                Assert.DoesNotContain("  ", text);
            });
        }
        Assert.Contains("MEDIA_INVALID", Single(File(FileState.Refused, refusal: new Refusal(RefusalReason.Rejected, "MEDIA_INVALID"))).Text);
    }

    [Fact]
    public void Files_the_program_handles_itself_do_not_bother_the_user()
    {
        Assert.False(File(FileState.Waiting).NeedsAttention);
        Assert.False(File(FileState.Erasing, attempts: 1).NeedsAttention);
        Assert.False(File(FileState.NoShelf, issue: FolderIssue.Pending).NeedsAttention);
    }
}
