using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace TopicShelf.Ui;

public partial class ShellView
{
    private ScrollViewer? scroll;

    /// <summary>Лента стоит в самом низу и должна там оставаться, когда приходят новые сообщения.</summary>
    private bool isAtBottom = true;

    public ShellView()
    {
        InitializeComponent();
        Loaded += (_, _) => FollowFeed();
        DataContextChanged += (_, change) =>
        {
            if (change.OldValue is ShellModel old) Forget(old);
            if (change.NewValue is not ShellModel model) return;
            model.PropertyChanged += OnModelChanged;
            model.Chat.Revealed += OnRevealed;
        };
    }

    private ShellModel Model => (ShellModel)DataContext;

    private void Forget(ShellModel model)
    {
        model.PropertyChanged -= OnModelChanged;
        model.Chat.Revealed -= OnRevealed;
    }

    private void OnModelChanged(object? sender, PropertyChangedEventArgs change)
    {
        if (change.PropertyName == nameof(ShellModel.IsDrawerOpen)) MoveDrawer(Model.IsDrawerOpen);
        if (change.PropertyName == nameof(ShellModel.Category)) isAtBottom = true;
    }

    private void FollowFeed()
    {
        if (scroll is not null || Messages.Template.FindName("Scroll", Messages) is not ScrollViewer found) return;
        scroll = found;
        scroll.ScrollChanged += (_, change) =>
        {
            if (change is { ExtentHeightChange: 0, ViewportHeightChange: 0 }) isAtBottom = scroll.VerticalOffset >= scroll.ScrollableHeight - 2;
            else if (isAtBottom) scroll.ScrollToEnd();
        };
    }

    private void OnRevealed(FileBubble bubble)
    {
        isAtBottom = false;
        // Лента ещё строится: показываем найденное, когда она будет готова.
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () => Messages.ScrollIntoView(bubble));
    }

    private void MoveDrawer(bool open)
    {
        var time = TimeSpan.FromMilliseconds(170);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        if (open) DrawerLayer.Visibility = Visibility.Visible;
        var slide = new DoubleAnimation(open ? 0 : -Drawer.Width, time) { EasingFunction = ease };
        if (!open) slide.Completed += (_, _) =>
        {
            if (!Model.IsDrawerOpen) DrawerLayer.Visibility = Visibility.Collapsed;
        };
        ((TranslateTransform)Drawer.RenderTransform).BeginAnimation(TranslateTransform.XProperty, slide);
        DrawerVeil.BeginAnimation(OpacityProperty, new DoubleAnimation(open ? 1 : 0, time));
    }

    private void OnDrawerVeil(object sender, MouseButtonEventArgs e) => Model.IsDrawerOpen = false;

    private void OnMenu(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { ContextMenu: { } menu } button) return;
        menu.PlacementTarget = button;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private void OnShowInTelegram(object sender, RoutedEventArgs e) => Model.Chat.ShowInTelegramCommand.Execute(((FrameworkElement)sender).DataContext);

    private void OnForget(object sender, RoutedEventArgs e) => Model.Chat.ForgetCommand.Execute(((FrameworkElement)sender).DataContext);

    private void OnShowInFolder(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is FileBubble bubble) Links.File(bubble.Path);
    }

    private static string[] FilesOf(DragEventArgs e) => e.Data.GetData(DataFormats.FileDrop) as string[] ?? [];

    private void OnDragEnter(object sender, DragEventArgs e) => OnDragOver(sender, e);

    private void OnDragOver(object sender, DragEventArgs e)
    {
        var fits = Model.CanAttach && e.Data.GetDataPresent(DataFormats.FileDrop);
        e.Effects = fits ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
        DropHint.Visibility = fits ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnDragLeave(object sender, DragEventArgs e)
    {
        // Событие приходит и при переходе между частями ленты: подсказку убираем, только когда мышь правда ушла.
        var point = e.GetPosition(Feed);
        if (point.X <= 0 || point.Y <= 0 || point.X >= Feed.ActualWidth || point.Y >= Feed.ActualHeight) DropHint.Visibility = Visibility.Collapsed;
    }

    private void OnDrop(object sender, DragEventArgs e)
    {
        DropHint.Visibility = Visibility.Collapsed;
        Take(e, Model.CanAttach);
    }

    private void OnRowDragOver(object sender, DragEventArgs e)
    {
        var fits = RowUnder(e) is { State: CategoryState.Ready } && e.Data.GetDataPresent(DataFormats.FileDrop);
        e.Effects = fits ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    /// <summary>Файлы бросили на строку категории: открываем её и спрашиваем то же, что и над лентой.</summary>
    private void OnRowDrop(object sender, DragEventArgs e)
    {
        var row = RowUnder(e);
        var fits = row is { State: CategoryState.Ready };
        if (fits) Model.Category = row;
        Take(e, fits);
    }

    private CategoryItem? RowUnder(DragEventArgs e) =>
        (CategoryList.InputHitTest(e.GetPosition(CategoryList)) as FrameworkElement)?.DataContext as CategoryItem;

    private void Take(DragEventArgs e, bool fits)
    {
        // Проводнику всегда отвечаем «скопировано»: на ответ «перенесено» он сам стёр бы исходные файлы.
        e.Effects = fits ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
        if (!fits) return;
        var files = FilesOf(e);
        // Проводник ждёт, пока обработчик закончится. Диалог показываем уже после него.
        Dispatcher.BeginInvoke(() =>
        {
            Window.GetWindow(this)?.Activate();
            Model.Accept(files);
        });
    }

    /// <summary>Вставка файлов, скопированных в Проводнике.</summary>
    public bool TryPaste()
    {
        if (Keyboard.FocusedElement is TextBox || !Model.CanAttach || !Clipboard.ContainsFileDropList()) return false;
        Model.Accept([.. Clipboard.GetFileDropList().Cast<string>()]);
        return true;
    }
}
