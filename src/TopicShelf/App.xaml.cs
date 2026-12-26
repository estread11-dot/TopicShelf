using System.Globalization;
using System.Windows;
using System.Windows.Markup;
using System.Windows.Threading;
using Microsoft.Win32;
using TopicShelf.Media;
using TopicShelf.Storage;
using TopicShelf.Telegram;
using TopicShelf.Ui;
using TopicShelf.Work;

namespace TopicShelf;

/// <summary>Чем запуск отличается от обычного. Учебный режим подставляет сюда поддельный Telegram.</summary>
public sealed record Launch
{
    public AppPaths Paths { get; init; } = AppPaths.Default;
    public Func<ITdTransport> Telegram { get; init; } = () => new TdLibrary();
    public string? Root { get; init; }

    /// <summary>Начать возле часов, не открывая окно.</summary>
    public bool InTray { get; init; }

    /// <summary>Запрещать снимки экрана с ключами и паролем.</summary>
    public bool HideSecrets { get; init; } = true;

    /// <summary>Подготовить окно до показа: учебный режим может поставить его в нужное место.</summary>
    public Action<Window> Prepare { get; init; } = _ => { };
}

public partial class App
{
    private readonly Launch launch;
    private readonly TimeProvider time = TimeProvider.System;
    private Engine engine = null!;
    private Themes themes = null!;
    private AppModel model = null!;
    private MainWindow window = null!;
    private TrayIcon? tray;
    private bool leaving;

    public App(Launch launch)
    {
        this.launch = launch;
        InitializeComponent();
        var russian = CultureInfo.GetCultureInfo("ru-RU");
        (CultureInfo.DefaultThreadCurrentCulture, CultureInfo.DefaultThreadCurrentUICulture) = (russian, russian);
        (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture) = (russian, russian);
        FrameworkElement.LanguageProperty.OverrideMetadata(typeof(FrameworkElement), new FrameworkPropertyMetadata(XmlLanguage.GetLanguage("ru-RU")));

        DispatcherUnhandledException += (_, e) =>
        {
            ErrorLog.Write("Окно", e.Exception);
            e.Handled = true;
            // Сбой в окне не должен останавливать загрузку. Но если окна ещё нет, прятать беду нельзя.
            if (tray is null) Fail(e.Exception);
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) => ErrorLog.Write("Программа", e.ExceptionObject as Exception ?? new InvalidOperationException());
        SessionEnding += (_, _) => Task.Run(engine.Stop).Wait(TimeSpan.FromSeconds(4));
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        engine = new Engine(launch.Paths, launch.Telegram(), new MediaReader(), new WindowsCipher(), time);
        if (engine.Options.Current.Root.Length == 0) PrepareRoot();
        engine.Start();
        engine.Conveyor.Finished += files => Dispatcher.BeginInvoke(() => OnFinished(files));

        themes = new Themes(engine.Options);
        PutOnTheme();
        themes.Changed += () => Dispatcher.BeginInvoke(PutOnTheme);
        model = new AppModel(engine, themes, time);
        window = new MainWindow(model, themes, launch.HideSecrets);
        launch.Prepare(window);
        window.Closing += (_, closing) =>
        {
            if (leaving) return;
            closing.Cancel = true;
            OnWindowClosed();
        };
        tray = new TrayIcon(window.Reveal, () => Links.Folder(engine.Options.Current.Root), TogglePause, Leave);
        new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) => DescribeTray(), Dispatcher).Start();

        // Пока программа не настроена, прятаться незачем: пользователь должен её увидеть.
        if (launch.InTray && model.Shell is not null) model.IsWatched = false;
        else window.Show();
    }

    /// <summary>Подменяет палитру: она в списке первая. Всё, что красится из неё, перекрасится само.</summary>
    private void PutOnTheme() =>
        Resources.MergedDictionaries[0] = new ResourceDictionary { Source = new Uri($"/TopicShelf;component/Ui/{(themes.IsDark ? "Dark" : "Light")}.xaml", UriKind.Relative) };

    private void Fail(Exception error)
    {
        MessageBox.Show($"Программа не смогла запуститься.\n\n{error.Message}\n\nПодробности записаны в файл {launch.Paths.Errors}", AppInfo.Name, MessageBoxButton.OK, MessageBoxImage.Error);
        Shutdown(1);
    }

    /// <summary>Вторая попытка запуска просто показывает уже открытую программу.</summary>
    public void Reveal() => Dispatcher.BeginInvoke(() => window.Reveal());

    public void Leave() => Dispatcher.BeginInvoke(LeaveNow);

    private async void LeaveNow()
    {
        if (leaving) return;
        leaving = true;
        window.Close();
        tray?.Dispose();
        await Task.Run(engine.Stop);
        Shutdown();
    }

    private void OnWindowClosed()
    {
        if (!engine.Options.Current.StayInTray || model.Shell is null)
        {
            Leave();
            return;
        }
        window.Hide();
        if (engine.Options.Current.TrayExplained) return;
        engine.Options.Update(options => options with { TrayExplained = true });
        tray?.Notify("Программа продолжает работать", "Она следит за папками отсюда, возле часов. Чтобы закрыть её совсем, нажмите на значок правой кнопкой мыши и выберите «Выход».");
    }

    private void OnFinished(int files)
    {
        if (window.IsVisible && window.IsActive) return;
        tray?.Notify("Всё загружено", $"{Words.Files(files)} в Telegram.");
    }

    private void TogglePause()
    {
        if (engine.Options.Current.Paused) engine.Conveyor.Resume();
        else engine.Conveyor.Pause();
    }

    private void DescribeTray()
    {
        if (leaving) return;
        var view = engine.Conveyor.View;
        var waiting = engine.Board.Items.Values.Count(item => !item.NeedsAttention);
        var text = view.Phase switch
        {
            Phase.Working => $"загружаю, осталось {Words.Files(waiting)}",
            Phase.Paused => "пауза",
            Phase.Offline => "нет связи с Telegram",
            Phase.SignedOut => "нужно войти в Telegram",
            Phase.Idle => "всё загружено",
            Phase.Busy => "Telegram просит подождать",
            Phase.NoRoot => "главной папки нет на месте",
            _ => "",
        };
        tray?.Describe(text.Length > 0 ? $"{AppInfo.Name}: {text}" : AppInfo.Name, view.Phase == Phase.Paused);
    }

    /// <summary>Главную папку выбирают при установке. Если программу запустили без установки, берём место по умолчанию.</summary>
    private void PrepareRoot()
    {
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\TopicShelf");
        var root = launch.Root ?? (key?.GetValue("Root") as string is { Length: > 0 } chosen && Places.Refusal(chosen) is null ? chosen : Places.DefaultRoot);
        engine.Options.Update(options => options with { Root = root });
        try
        {
            Directory.CreateDirectory(root);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Диска может не быть. Окно само покажет, что папки нет на месте, и предложит выбрать другую.
            ErrorLog.Write("Главная папка", e);
        }
    }
}
