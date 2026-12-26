using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TopicShelf.Telegram;
using TopicShelf.Work;

namespace TopicShelf.Ui;

/// <summary>Всё, что видно в окне: мастер первого запуска или главная часть, а поверх них — диалог.</summary>
public sealed partial class AppModel : ObservableObject
{
    private readonly Engine engine;
    private readonly Themes themes;
    private readonly TimeProvider time;
    private readonly DispatcherTimer timer;

    /// <summary>Окошки лежат стопкой: вопрос поверх настроек не закрывает сами настройки.</summary>
    private readonly List<DialogModel> dialogs = [];

    [ObservableProperty] private object? screen;
    [ObservableProperty] private DialogModel? dialog;

    public AppModel(Engine engine, Themes themes, TimeProvider time)
    {
        (this.engine, this.themes, this.time) = (engine, themes, time);
        timer = new DispatcherTimer(TimeSpan.FromMilliseconds(250), DispatcherPriority.Background, (_, _) => Tick(), Dispatcher.CurrentDispatcher);
        ShowScreen();
        timer.Start();
    }

    /// <summary>Окно на экране: без него незачем тратить силы на обновление картинки.</summary>
    public bool IsWatched { get; set; } = true;

    public ShellModel? Shell => Screen as ShellModel;

    private bool IsReady => engine.Account.State.Value is SignIn.Ready or SignIn.Loading && !engine.Options.Current.Groups.IsEmpty;

    private void ShowScreen()
    {
        if (IsReady) ShowShell();
        else ShowSetup();
    }

    private void ShowSetup()
    {
        var setup = new SetupModel(engine, themes);
        setup.Finished += () =>
        {
            setup.Dispose();
            ShowShell();
        };
        Screen = setup;
    }

    private void ShowShell()
    {
        Screen = new ShellModel(engine, themes, time, Ask);
        CloseAll();
    }

    private void Ask(DialogModel next)
    {
        next.Closed += () =>
        {
            dialogs.Remove(next);
            Dialog = dialogs.LastOrDefault();
            Dialog?.Refresh();
        };
        dialogs.Add(next);
        Dialog = next;
    }

    private void CloseAll()
    {
        dialogs.Clear();
        Dialog = null;
    }

    private void Tick()
    {
        if (Screen is SetupModel setup) setup.Refresh();
        if (Shell is not { } shell) return;
        if (engine.Conveyor.View.Phase == Phase.SignedOut)
        {
            // Без входа программа ничего не может. Показываем его сразу, файлы подождут на своих местах.
            CloseAll();
            ShowSetup();
            return;
        }
        if (!IsWatched) return;
        shell.Refresh();
        Dialog?.Refresh();
    }
}
