using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TopicShelf.Files;
using TopicShelf.Storage;
using TopicShelf.Telegram;

namespace TopicShelf.Ui;

/// <summary>Окошко поверх главного. Закрывается кнопкой, клавишей Esc или когда дело сделано.</summary>
public abstract partial class DialogModel : ObservableObject
{
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsFree))] private bool isBusy;
    [ObservableProperty] private string error = "";

    public bool IsFree => !IsBusy;

    public event Action? Closed;

    /// <summary>Данные вокруг могли измениться, пока окошко открыто.</summary>
    public virtual void Refresh()
    {
    }

    [RelayCommand]
    public void Close() => Closed?.Invoke();

    /// <summary>Выполняет дело и показывает отказ словами. Правда, если всё получилось.</summary>
    protected async Task<bool> Try(Func<Task> work)
    {
        if (IsBusy) return false;
        IsBusy = true;
        Error = "";
        try
        {
            await work();
            return true;
        }
        catch (TdError e)
        {
            Error = Messages.General(e);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Error = $"Не получилось: {e.Message}";
        }
        finally
        {
            IsBusy = false;
        }
        return false;
    }
}

/// <summary>Вопрос с двумя кнопками.</summary>
public sealed partial class QuestionModel(string title, string text, string accept, Func<Task> work, bool dangerous = false) : DialogModel
{
    public string Title { get; } = title;
    public string Text { get; } = text;
    public string Accept { get; } = accept;
    public bool IsDangerous { get; } = dangerous;
    public bool IsCalm => !IsDangerous;

    [RelayCommand]
    private async Task Agree()
    {
        if (await Try(work)) Close();
    }
}

/// <summary>Название новой категории.</summary>
public sealed partial class NewCategoryModel(string group, Func<string, Task> create) : DialogModel
{
    [ObservableProperty] private string name = "";

    public string Group { get; } = group;

    partial void OnNameChanged(string value)
    {
        Error = value.Trim().Length > FolderNames.MaxTopicLength ? $"Название длиннее {FolderNames.MaxTopicLength} знаков." : "";
    }

    [RelayCommand]
    private async Task Create()
    {
        if (Name.Trim().Length is 0 or > FolderNames.MaxTopicLength) return;
        if (await Try(() => create(Name.Trim()))) Close();
    }
}

/// <summary>Делает закрытую группу открытой: по адресу её сможет найти и прочитать кто угодно.</summary>
public sealed partial class OpenGroupModel : DialogModel
{
    private readonly IGroups groups;
    private readonly long chatId;
    private CancellationTokenSource? checking;

    [ObservableProperty] private string address = "";
    [ObservableProperty] private string verdict = "";
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(OpenCommand))] private bool agreed;
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(OpenCommand))] private bool isAddressFree;

    public OpenGroupModel(IGroups groups, long chatId, string title, int uploaded)
    {
        this.groups = groups;
        this.chatId = chatId;
        Title = title;
        Warning = uploaded > 0
            ? $"Все файлы группы, и новые, и уже загруженные ({Words.Files(uploaded)} из этой программы), сможет увидеть и скачать любой человек, даже без вашего ведома."
            : "Всё, что есть в группе и появится в ней потом, сможет увидеть и скачать любой человек, даже без вашего ведома.";
    }

    public string Title { get; }
    public string Warning { get; }

    partial void OnAddressChanged(string value) => Check(value).Watch("Проверка адреса");

    private async Task Check(string value)
    {
        checking?.Cancel();
        var turn = checking = new CancellationTokenSource();
        IsAddressFree = false;
        Error = "";
        var wanted = Clean(value);
        if (wanted.Length == 0)
        {
            Verdict = "";
            return;
        }
        if (wanted.Length < 5 || !char.IsAsciiLetter(wanted[0]) || wanted.Any(letter => !char.IsAsciiLetterOrDigit(letter) && letter != '_'))
        {
            Verdict = "Нужно не меньше 5 знаков: латинские буквы, цифры и подчёркивание. Первой должна стоять буква.";
            return;
        }
        Verdict = "Проверяю…";
        try
        {
            await Task.Delay(500, turn.Token);
            var answer = await groups.CheckAddress(chatId, wanted);
            if (turn.IsCancellationRequested) return;
            IsAddressFree = answer == AddressCheck.Free;
            Verdict = answer switch
            {
                AddressCheck.Free => $"Адрес свободен: t.me/{wanted}",
                AddressCheck.Taken => "Этот адрес уже занят.",
                AddressCheck.ForSale => "Этот адрес продаётся на аукционе. Придумайте другой.",
                AddressCheck.TooMany => "У вас слишком много открытых групп. Сначала закройте одну из них.",
                AddressCheck.Unavailable => "Сейчас вы не можете создавать открытые группы.",
                _ => "Такой адрес не подходит.",
            };
        }
        catch (OperationCanceledException)
        {
        }
        catch (TdError e)
        {
            Verdict = Messages.General(e);
        }
    }

    private bool CanOpen => Agreed && IsAddressFree;

    [RelayCommand(CanExecute = nameof(CanOpen))]
    private async Task Open()
    {
        if (await Try(() => groups.SetAddress(chatId, Clean(Address)))) Close();
    }

    /// <summary>Принимает адрес и целиком, со ссылкой или собачкой.</summary>
    private static string Clean(string typed)
    {
        var text = typed.Trim().TrimEnd('/');
        return text[(text.LastIndexOf('/') + 1)..].TrimStart('@');
    }
}
