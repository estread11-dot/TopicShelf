using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace TopicShelf.Ui;

public partial class MainWindow
{
    private readonly AppModel model;
    private readonly Themes themes;
    private readonly bool hideSecrets;

    /// <param name="model">Содержимое окна.</param>
    /// <param name="themes">Светлая или тёмная тема.</param>
    /// <param name="hideSecrets">Не давать снимать экран, пока на нём ключи, код или пароль.</param>
    public MainWindow(AppModel model, Themes themes, bool hideSecrets)
    {
        (this.model, this.themes, this.hideSecrets) = (model, themes, hideSecrets);
        DataContext = model;
        InitializeComponent();
        model.PropertyChanged += OnModelChanged;
        SourceInitialized += (_, _) =>
        {
            PaintTitleBar();
            GuardSecrets();
        };
        themes.Changed += () => Dispatcher.BeginInvoke(DispatcherPriority.Background, PaintTitleBar);
        // Длинные окошки прокручиваются внутри себя, а заголовок и кнопки остаются на виду.
        SizeChanged += (_, _) => Resources["BoxHeight"] = Math.Clamp(((FrameworkElement)Content).ActualHeight - 40, 240, 664);
        IsVisibleChanged += (_, _) => Watch();
        StateChanged += (_, _) => Watch();
        PreviewKeyDown += (_, e) => e.Handled = OnKey(e.Key);
        OnScreenChanged();
    }

    private bool OnKey(Key key)
    {
        if (key == Key.V && Keyboard.Modifiers == ModifierKeys.Control && model.Dialog is null) return FindShell(Screen)?.TryPaste() == true;
        if (key != Key.Escape) return false;
        if (model.Dialog is { } dialog)
        {
            // Пока файлы копируются, Esc прерывает копирование. Остальные дела надо дождаться.
            if (!dialog.IsBusy || dialog is SendFilesModel) dialog.Close();
            return true;
        }
        if (model.Shell is not { } shell) return false;
        if (shell.IsDrawerOpen) shell.IsDrawerOpen = false;
        else if (shell.IsSearching) shell.Search = "";
        else return false;
        return true;
    }

    private static ShellView? FindShell(DependencyObject place)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(place); i++)
        {
            var child = VisualTreeHelper.GetChild(place, i);
            if ((child as ShellView ?? FindShell(child)) is { } found) return found;
        }
        return null;
    }

    /// <summary>Показывает окно, даже если оно свёрнуто или спрятано возле часов.</summary>
    public void Reveal()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    private void Watch()
    {
        model.IsWatched = IsVisible && WindowState != WindowState.Minimized;
        if (model.IsWatched) model.Shell?.Refresh();
    }

    private void OnModelChanged(object? sender, PropertyChangedEventArgs change)
    {
        if (change.PropertyName == nameof(AppModel.Dialog)) OnDialogChanged();
        if (change.PropertyName == nameof(AppModel.Screen)) OnScreenChanged();
    }

    private void OnScreenChanged()
    {
        if (model.Screen is SetupModel setup) setup.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName == nameof(SetupModel.HasSecrets)) GuardSecrets();
        };
        GuardSecrets();
    }

    private void OnDialogChanged()
    {
        if (model.Dialog is null)
        {
            Veil.Visibility = Visibility.Collapsed;
            return;
        }
        if (Veil.Visibility != Visibility.Visible) Veil.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(140)));
        Veil.Visibility = Visibility.Visible;
        // Поле ввода появится чуть позже самого диалога, тогда в него и ставим курсор.
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () => Box.MoveFocus(new TraversalRequest(FocusNavigationDirection.First)));
    }

    /// <summary>Нажатие мимо окошка закрывает его, как в Telegram.</summary>
    private void OnVeilClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource == Veil && model.Dialog is { IsBusy: false } dialog) dialog.Close();
    }

    /// <summary>Делает заголовок окна того же цвета, что и всё остальное. Работает в Windows 11.</summary>
    private void PaintTitleBar()
    {
        const int darkMode = 20, captionColor = 35, textColor = 36;
        var handle = new WindowInteropHelper(this).Handle;
        if (handle == 0) return;
        DwmSetWindowAttribute(handle, darkMode, themes.IsDark ? 1 : 0, sizeof(int));
        DwmSetWindowAttribute(handle, captionColor, ColorOf("Back"), sizeof(int));
        DwmSetWindowAttribute(handle, textColor, ColorOf("Ink"), sizeof(int));

        // Windows ждёт цвет задом наперёд: синий, зелёный, красный.
        int ColorOf(string name) => FindResource(name) is SolidColorBrush { Color: var color } ? color.B << 16 | color.G << 8 | color.R : 0;
    }

    /// <summary>Пока на экране ключи, код или пароль, снимок окна получится пустым.</summary>
    private void GuardSecrets()
    {
        const uint visible = 0, excluded = 0x11;
        var handle = new WindowInteropHelper(this).Handle;
        if (handle == 0) return;
        var secret = hideSecrets && model.Screen is SetupModel { HasSecrets: true };
        SetWindowDisplayAffinity(handle, secret ? excluded : visible);
    }

    [LibraryImport("dwmapi")]
    private static partial int DwmSetWindowAttribute(nint window, int attribute, in int value, int size);

    [LibraryImport("user32")]
    private static partial int SetWindowDisplayAffinity(nint window, uint affinity);
}
