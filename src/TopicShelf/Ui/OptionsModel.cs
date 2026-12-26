using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using TopicShelf.Papers;
using TopicShelf.Storage;

namespace TopicShelf.Ui;

/// <summary>Запуск вместе с Windows. Пользователь видит и может выключить его и в Диспетчере задач.</summary>
public static class Autostart
{
    public const string TrayFlag = "--tray";
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string Name = "TopicShelf";

    public static bool IsOn
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(Name) is string;
        }
        set
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (value) key.SetValue(Name, $"\"{Environment.ProcessPath}\" {TrayFlag}");
            else key.DeleteValue(Name, throwOnMissingValue: false);
        }
    }
}

/// <summary>Окошко «Настройки».</summary>
public sealed partial class OptionsModel : DialogModel
{
    private readonly Engine engine;
    private readonly Themes themes;
    private readonly Action<DialogModel> ask;
    private Options? seen;

    [ObservableProperty] private string root = "";
    [ObservableProperty] private string rootWarning = "";
    [ObservableProperty] private string account = "";
    [ObservableProperty] private string initial = "";
    [ObservableProperty] private string limit = "";
    [ObservableProperty] private string problem = "";
    [ObservableProperty] private PaperView? paper;

    public OptionsModel(Engine engine, Themes themes, Action<DialogModel> ask)
    {
        (this.engine, this.themes, this.ask) = (engine, themes, ask);
        Refresh();
    }

    public string Version { get; } = $"Версия {AppInfo.Version}. Это неофициальная программа, она не связана с Telegram.";

    public ThemeChoice Theme
    {
        get => engine.Options.Current.Theme;
        set => Save(options => options with { Theme = value });
    }

    public PhotoMode Photos
    {
        get => engine.Options.Current.Photos;
        set => Save(options => options with { Photos = value });
    }

    public EraseMode Erase
    {
        get => engine.Options.Current.Erase;
        set => Save(options => options with { Erase = value });
    }

    public bool Captions
    {
        get => engine.Options.Current.Captions;
        set => Save(options => options with { Captions = value });
    }

    public bool StayInTray
    {
        get => engine.Options.Current.StayInTray;
        set => Save(options => options with { StayInTray = value });
    }

    public bool KeepAwake
    {
        get => engine.Options.Current.KeepAwake;
        set => Save(options => options with { KeepAwake = value });
    }

    public bool StartWithWindows
    {
        get => Autostart.IsOn;
        set
        {
            Autostart.IsOn = value;
            OnPropertyChanged();
        }
    }

    public override void Refresh()
    {
        var ready = engine.Account.State.Value as Telegram.SignIn.Ready;
        Account = ready is null ? "Вход не выполнен" : ready.Name.Length > 0 ? ready.Name : "Вход выполнен";
        Initial = Pictures.Initial(ready?.Name ?? "");
        Limit = ready is null ? "" : ready.Premium ? "Telegram Premium: файлы до 4 ГБ" : "Файлы до 2 ГБ. С Telegram Premium будет до 4 ГБ";
        Paper = engine.Papers.Current(themes.IsDark);
        if (seen == engine.Options.Current) return;
        seen = engine.Options.Current;
        Root = seen.Root;
        RootWarning = Places.IsInOneDrive(Root)
            ? "Папка лежит в OneDrive. Файлы сначала закачаются в облако, а когда программа сотрёт их с компьютера, исчезнут и оттуда. Лучше выбрать другую папку." : "";
        OnPropertyChanged(string.Empty);
    }

    private void Save(Func<Options, Options> change)
    {
        engine.Options.Update(change);
        Refresh();
    }

    [RelayCommand]
    private void OpenGallery() => ask(new PaperGalleryModel(engine, themes, ask));

    /// <summary>Сразу к выбору картинки на компьютере, минуя галерею.</summary>
    [RelayCommand]
    private async Task ChoosePicture()
    {
        var gallery = new PaperGalleryModel(engine, themes, ask);
        await gallery.ChooseFileCommand.ExecuteAsync(null);
        Problem = gallery.Error;
    }

    [RelayCommand]
    private void OpenRoot() => Links.Folder(Root);

    [RelayCommand]
    private void ChangeRoot()
    {
        var dialog = new OpenFolderDialog { Title = "Где будет главная папка", InitialDirectory = Directory.Exists(Root) ? Root : null };
        if (dialog.ShowDialog() != true || string.Equals(dialog.FolderName, Root, StringComparison.OrdinalIgnoreCase)) return;
        MoveTo(dialog.FolderName);
    }

    /// <summary>Спрашивает и переносит работу в другую папку.</summary>
    public void MoveTo(string folder)
    {
        if (Places.Refusal(folder) is { } refusal)
        {
            Problem = refusal;
            return;
        }
        Problem = "";
        ask(new QuestionModel("Сменить главную папку?",
            $"Программа создаст папки групп и категорий здесь: {folder}\n\nПрежняя папка останется на месте, но файлы из неё больше загружаться не будут. Если там что-то ждёт загрузки, переложите это в новую.",
            "Сменить", async () =>
            {
                await engine.Librarian.MoveRoot(folder);
                engine.Board.Clear();
                engine.Look();
                Refresh();
            }));
    }

    [RelayCommand]
    private void SignOut() => ask(new QuestionModel("Выйти из аккаунта?",
        "Программа перестанет загружать файлы, пока вы не войдёте снова. Ключи, группы и память о загруженном останутся.", "Выйти",
        () => engine.Account.SignOut(), dangerous: true));

    [RelayCommand]
    private void OpenSite() => Links.Site(AppInfo.Repository);
}

/// <summary>Подходит ли папка на роль главной.</summary>
public static class Places
{
    public static string DefaultRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), AppInfo.Name);

    public static bool IsInOneDrive(string folder) =>
        new[] { "OneDrive", "OneDriveConsumer", "OneDriveCommercial" }.Select(Environment.GetEnvironmentVariable)
            .Any(cloud => !string.IsNullOrEmpty(cloud) && IsInside(folder, cloud));

    /// <summary>Почему папку выбирать нельзя. Null, если можно.</summary>
    public static string? Refusal(string folder)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        if (Path.GetPathRoot(full) == full + Path.DirectorySeparatorChar || Path.GetPathRoot(full) == full)
            return "Весь диск выбрать нельзя. Создайте на нём отдельную папку.";
        var forbidden = new[] { Environment.SpecialFolder.Windows, Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.ApplicationData, Environment.SpecialFolder.LocalApplicationData }
            .Select(Environment.GetFolderPath).Where(place => place.Length > 0);
        if (forbidden.Any(place => IsInside(full, place))) return "Это папка Windows или программ. Выберите другую.";
        if (string.Equals(full, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), StringComparison.OrdinalIgnoreCase))
            return "Это ваша личная папка целиком. Создайте внутри неё отдельную.";
        return null;
    }

    private static bool IsInside(string folder, string place) =>
        (Path.TrimEndingDirectorySeparator(folder) + "\\").StartsWith(Path.TrimEndingDirectorySeparator(place) + "\\", StringComparison.OrdinalIgnoreCase);
}
