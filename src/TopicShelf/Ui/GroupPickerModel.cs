using System.Collections.ObjectModel;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TopicShelf.Telegram;

namespace TopicShelf.Ui;

/// <summary>Группа в списке выбора.</summary>
public sealed record GroupRow(GroupInfo Info)
{
    public string Title => Info.Title;
    public string Initial => Pictures.Initial(Info.Title);
    public BitmapSource? Photo { get; } = Pictures.FromBase64(Info.Photo);
    public System.Windows.Media.Brush Circle { get; } = Glyphs.Circle(Info.Id);

    public string About => string.Join(", ", new[]
    {
        Info.IsChannel ? "канал" : Info.Mine ? "ваша группа" : "чужая группа",
        Info.IsOpen ? "открытая" : "закрытая",
        Info.IsChannel ? Words.Count(Info.Members, "подписчик", "подписчика", "подписчиков") : Words.Members(Info.Members),
        Info.HasTopics ? "есть категории" : "без категорий",
    });
}

/// <summary>Создать новую группу или выбрать из тех, где пользователь уже состоит.</summary>
public sealed partial class GroupPickerModel(Engine engine) : DialogModel
{
    private IReadOnlyList<GroupRow> all = [];

    [ObservableProperty] private string newTitle = "";
    [ObservableProperty] private string search = "";
    [ObservableProperty] private bool isLoading;
    [ObservableProperty] private string empty = "";

    /// <summary>Своя группа без категорий: спрашиваем, включить ли их.</summary>
    [ObservableProperty] private GroupRow? asking;

    public ObservableCollection<GroupRow> Rows { get; } = [];

    /// <summary>Группа подключена, папки для неё созданы.</summary>
    public event Action<GroupInfo>? Added;

    partial void OnSearchChanged(string value) => Filter();

    public async Task Load()
    {
        IsLoading = true;
        Empty = "";
        try
        {
            var connected = engine.Options.Current.Groups.Select(group => group.ChatId).ToHashSet();
            all = [.. (await engine.Groups.List()).Where(group => !connected.Contains(group.Id)).Select(group => new GroupRow(group))];
            Filter();
        }
        catch (TdError e)
        {
            Error = Messages.General(e);
        }
        finally
        {
            IsLoading = false;
        }
    }

    private void Filter()
    {
        var wanted = Search.Trim();
        Rows.Become([.. all.Where(row => row.Title.Contains(wanted, StringComparison.CurrentCultureIgnoreCase))]);
        Empty = Rows.Count > 0 ? "" : all.Count == 0 ? "Других групп, куда вам можно отправлять файлы, нет." : "Такой группы в списке нет.";
    }

    [RelayCommand]
    private async Task Create()
    {
        var title = NewTitle.Trim();
        if (title.Length == 0)
        {
            Error = "Напишите название группы.";
            return;
        }
        await Try(async () => await Connect(await engine.Groups.Create(title)));
    }

    [RelayCommand]
    private async Task Pick(GroupRow row)
    {
        if (row.Info is { HasTopics: false, Mine: true, IsChannel: false }) Asking = row;
        else await Try(() => Connect(row.Info));
    }

    [RelayCommand]
    private async Task WithTopics()
    {
        if (Asking is { } row) await Try(async () => await Connect(await engine.Groups.EnableTopics(row.Info.Id)));
    }

    [RelayCommand]
    private async Task WithoutTopics()
    {
        if (Asking is { } row) await Try(() => Connect(row.Info));
    }

    [RelayCommand]
    private void Back() => Asking = null;

    private async Task Connect(GroupInfo info)
    {
        await engine.Librarian.AddGroup(info);
        engine.Look();
        Asking = null;
        Added?.Invoke(info);
    }
}

public static class Pictures
{
    public static string Initial(string title) =>
        title.FirstOrDefault(char.IsLetterOrDigit) is var letter && letter == default ? "#" : char.ToUpper(letter).ToString();

    /// <summary>Крошечная картинка, которую Telegram присылает вместе с описанием группы. Качать для неё ничего не надо.</summary>
    public static BitmapSource? FromBase64(string data)
    {
        if (data.Length == 0) return null;
        try
        {
            var picture = new BitmapImage();
            picture.BeginInit();
            picture.CacheOption = BitmapCacheOption.OnLoad;
            picture.StreamSource = new MemoryStream(Convert.FromBase64String(data));
            picture.EndInit();
            picture.Freeze();
            return picture;
        }
        catch (Exception e) when (e is NotSupportedException or FormatException or FileFormatException)
        {
            return null;
        }
    }
}
