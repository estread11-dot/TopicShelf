using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TopicShelf.Storage;
using TopicShelf.Work;

namespace TopicShelf.Ui;

/// <summary>Что предложить, когда программа сама продолжить не может.</summary>
public enum StatusAction { None, Pause, Resume, RestoreRoot }

/// <summary>Полоска над лентой: чем программа занята. Стоит там, где в Telegram играет музыка.</summary>
public sealed partial class StatusModel(Engine engine) : ObservableObject
{
    [ObservableProperty] private bool isShown;
    [ObservableProperty] private string title = "";
    [ObservableProperty] private string text = "";
    [ObservableProperty] private double percent;
    [ObservableProperty] private bool isTrouble;
    [ObservableProperty] private StatusAction action;

    /// <summary>Надпись внизу списка, пока нет связи. Пустая, когда всё хорошо.</summary>
    [ObservableProperty] private string connection = "";

    public void Refresh()
    {
        var view = engine.Conveyor.View;
        var waiting = engine.Board.Items.Values.Where(item => !item.NeedsAttention).ToList();
        var bytes = waiting.Sum(item => item.Size);
        var rest = waiting.Count == 0 ? "" : $"{Words.Form(waiting.Count, "ждёт", "ждут", "ждут")} {Words.Files(waiting.Count)}, {Words.Size(bytes)}";

        (Title, Text, Action) = view.Phase switch
        {
            Phase.Working => ("Загружаю в Telegram", Progress(view, waiting.Count, bytes), StatusAction.Pause),
            Phase.Paused => ("Пауза", rest, StatusAction.Resume),
            Phase.Offline when waiting.Count > 0 => ("Нет связи", $"{rest}, загрузка продолжится сама с того же места", StatusAction.None),
            Phase.Busy => ("Telegram просит подождать", $"продолжу в {view.BusyUntil.ToLocalTime():HH:mm}, {rest}", StatusAction.None),
            Phase.NoRoot => ("Главной папки нет на месте", $"её удалили, переместили или диск отключён: {engine.Options.Current.Root}", StatusAction.RestoreRoot),
            Phase.Broken => ("Не получается записать данные на диск", $"проверьте, есть ли на нём место. {view.Error}", StatusAction.None),
            _ => ("", "", StatusAction.None),
        };
        IsTrouble = view.Phase is Phase.NoRoot or Phase.Broken;
        var total = view.RunBytes + bytes;
        Percent = total == 0 || view.Phase is not (Phase.Working or Phase.Paused or Phase.Offline or Phase.Busy) ? 0
            : 100.0 * (view.RunBytes + (view.Item?.State == FileState.Sending ? view.Done : 0)) / total;
        IsShown = Title.Length > 0;
        Connection = view.Phase switch
        {
            Phase.Starting => "Соединение…",
            Phase.Offline => "Нет связи. Проверьте интернет или VPN",
            _ => "",
        };
    }

    private static string Progress(ConveyorView view, int count, long bytes)
    {
        var all = view.RunFiles + count;
        var left = Math.Max(0, bytes - (view.Item?.State == FileState.Sending ? view.Done : 0));
        var text = all > 1 ? $"{Math.Min(all, view.RunFiles + 1)}-й из {all}, осталось {Words.Size(left)}" : $"осталось {Words.Size(left)}";
        return view.Speed > 1000 && left > 0 ? $"{text}, {Words.Left(TimeSpan.FromSeconds(left / view.Speed))}" : text;
    }

    [RelayCommand]
    private void Act()
    {
        switch (Action)
        {
            case StatusAction.Pause:
                engine.Conveyor.Pause();
                break;
            case StatusAction.Resume:
                engine.Conveyor.Resume();
                break;
            case StatusAction.RestoreRoot:
                try
                {
                    Directory.CreateDirectory(engine.Options.Current.Root);
                    engine.Look();
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    ErrorLog.Write("Главная папка", e);
                }
                break;
        }
        Refresh();
    }
}
