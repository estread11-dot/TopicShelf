using System.Collections.ObjectModel;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TopicShelf.Files;
using TopicShelf.Papers;
using TopicShelf.Storage;
using TopicShelf.Telegram;

namespace TopicShelf.Ui;

public enum SetupStep { Loading, Keys, Phone, Code, Email, EmailCode, Password, OfficialApp, Group, Categories, Done }

/// <summary>Первый запуск: ключи, вход, группа, категории. Каждый шаг нужен один раз.</summary>
public sealed partial class SetupModel : DialogModel
{
    private readonly Engine engine;
    private readonly Themes themes;
    private readonly Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
    private GroupInfo? connected;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(Heading), nameof(Stage), nameof(HasSecrets))] private SetupStep step;
    [ObservableProperty] private string apiId = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HashCount))] private string apiHash = "";
    [ObservableProperty] private string phone = "+";
    [ObservableProperty] private string code = "";
    [ObservableProperty] private string email = "";
    [ObservableProperty] private string codeHint = "";
    [ObservableProperty] private string passwordHint = "";
    [ObservableProperty] private string officialAppText = "";
    [ObservableProperty] private string category = "";
    [ObservableProperty] private string note = "";
    [ObservableProperty] private PaperView? paper;

    public SetupModel(Engine engine, Themes themes)
    {
        (this.engine, this.themes) = (engine, themes);
        Picker = new GroupPickerModel(engine);
        Picker.Added += OnGroupAdded;
        engine.Account.State.Changed += OnState;
        Show(engine.Account.State.Value);
        Refresh();
    }

    /// <summary>Настройка закончена, можно открывать главное окно.</summary>
    public event Action? Finished;

    public GroupPickerModel Picker { get; }

    public ObservableCollection<string> Categories { get; } = [];

    public string Root => engine.Options.Current.Root;

    public string GroupTitle => connected?.Title ?? "";

    /// <summary>Какая из трёх полосок вверху сейчас в работе.</summary>
    public int Stage => Step switch
    {
        SetupStep.Loading or SetupStep.Keys => 1,
        SetupStep.Phone or SetupStep.Code or SetupStep.Email or SetupStep.EmailCode or SetupStep.Password or SetupStep.OfficialApp => 2,
        SetupStep.Done => 4,
        _ => 3,
    };

    public string Heading => Step switch
    {
        SetupStep.Loading => "Соединяюсь с Telegram",
        SetupStep.Keys => "Шаг 1 из 3. Ключи Telegram",
        SetupStep.Group => "Шаг 3 из 3. Группа",
        SetupStep.Categories => "Шаг 3 из 3. Категории",
        SetupStep.Done => "Всё готово",
        _ => "Шаг 2 из 3. Вход в аккаунт",
    };

    /// <summary>На этих шагах на экране ключи, код или пароль: снимать его нельзя.</summary>
    public bool HasSecrets => Step is SetupStep.Keys or SetupStep.Code or SetupStep.EmailCode or SetupStep.Password;

    public string HashCount => ApiHash.Length switch
    {
        0 => "Нужны 32 знака: цифры и буквы a, b, c, d, e, f.",
        Messages.HashLength => "Набраны все 32 знака. Сверьте их ещё раз.",
        var count => $"Набрано {count} из 32. Бывают только цифры и буквы a, b, c, d, e, f.",
    };

    /// <summary>До входа в аккаунт всегда стоит собственный фон, обои Telegram появляются после.</summary>
    public override void Refresh() =>
        Paper = engine.Account.State.Value is SignIn.Ready ? engine.Papers.Current(themes.IsDark) : new PaperView(Papers.Paper.Own(themes.IsDark));

    public void Dispose()
    {
        engine.Account.State.Changed -= OnState;
        Picker.Added -= OnGroupAdded;
    }

    private void OnState(SignIn state) => dispatcher.BeginInvoke(() => Show(state));

    private void Show(SignIn state)
    {
        Error = "";
        switch (state)
        {
            case SignIn.Loading:
                Step = SetupStep.Loading;
                break;
            case SignIn.NeedKeys keys:
                Step = SetupStep.Keys;
                if (keys.Refusal is { } refusal) Error = Messages.SignIn(refusal);
                break;
            case SignIn.NeedPhone:
                Step = SetupStep.Phone;
                break;
            case SignIn.NeedCode sent:
                Code = "";
                CodeHint = sent.SentTo switch
                {
                    CodeSentTo.TelegramApp => "Telegram прислал код в само приложение Telegram, в чат «Telegram». Откройте его на телефоне.",
                    CodeSentTo.Sms => "Код придёт по SMS.",
                    CodeSentTo.Call => "Telegram позвонит вам. Код продиктуют, или им будут последние цифры номера, с которого звонят.",
                    _ => "Telegram отправил вам код.",
                };
                Step = SetupStep.Code;
                break;
            case SignIn.NeedEmail:
                Step = SetupStep.Email;
                break;
            case SignIn.NeedEmailCode letter:
                Code = "";
                CodeHint = $"Код отправлен на почту {letter.Email}.";
                Step = SetupStep.EmailCode;
                break;
            case SignIn.NeedPassword secret:
                PasswordHint = secret.Hint.Length > 0 ? $"Ваша подсказка: {secret.Hint}" : "";
                Step = SetupStep.Password;
                break;
            case SignIn.NeedOfficialApp app:
                OfficialAppText = app.NotRegistered
                    ? "На этот номер ещё нет аккаунта Telegram. Сначала зарегистрируйтесь в приложении Telegram, а потом войдите здесь."
                    : "Для этого номера Telegram просит оформить подписку в своём приложении. Сделайте это там, а потом войдите здесь.";
                Step = SetupStep.OfficialApp;
                break;
            case SignIn.Ready when Step is not (SetupStep.Group or SetupStep.Categories or SetupStep.Done):
                (Code, ApiHash) = ("", "");
                if (engine.Options.Current.Groups.IsEmpty)
                {
                    Step = SetupStep.Group;
                    Picker.Load().Watch("Список групп");
                }
                else Finished?.Invoke();
                break;
        }
    }

    /// <summary>Вставлен текст со страницы my.telegram.org: сами находим в нём ключи.</summary>
    public bool TryPaste(string text)
    {
        var (id, hash) = Messages.FindKeys(text);
        if (hash is null) return false;
        ApiHash = hash;
        if (id is not null) ApiId = id;
        return true;
    }

    [RelayCommand]
    private async Task UseKeys()
    {
        var digits = new string([.. ApiId.Where(char.IsAsciiDigit)]);
        if (!int.TryParse(digits, out var number) || number <= 0) Error = "api_id — это несколько цифр. Проверьте его.";
        else if (ApiHash.Length != Messages.HashLength) Error = $"В api_hash должно быть {Messages.HashLength} знака, а набрано {ApiHash.Length}.";
        else await SignInStep(() => engine.Account.UseKeys(number, ApiHash));
    }

    [RelayCommand]
    private async Task ChangeKeys()
    {
        var known = engine.Secrets.Current;
        (ApiId, ApiHash) = (known.ApiId == 0 ? "" : known.ApiId.ToString(), "");
        Error = "";
        Step = SetupStep.Keys;
        await Task.CompletedTask;
    }

    [RelayCommand]
    private Task SendPhone()
    {
        var number = "+" + new string([.. Phone.Where(char.IsAsciiDigit)]);
        return number.Length < 8 ? Complain("Напишите номер целиком, с кодом страны.") : SignInStep(() => engine.Account.SendPhone(number));
    }

    [RelayCommand]
    private Task SendCode() => Code.Trim().Length == 0 ? Complain("Введите код.")
        : SignInStep(() => Step == SetupStep.EmailCode ? engine.Account.SendEmailCode(Code.Trim()) : engine.Account.SendCode(Code.Trim()));

    [RelayCommand]
    private Task Resend() => SignInStep(engine.Account.ResendCode);

    [RelayCommand]
    private Task SendEmail() => SignInStep(() => engine.Account.SendEmail(Email.Trim()));

    public Task SendPassword(string password) => password.Length == 0 ? Complain("Введите пароль.") : SignInStep(() => engine.Account.SendPassword(password));

    [RelayCommand]
    private Task OtherNumber() => SignInStep(engine.Account.SignOut);

    [RelayCommand]
    private void OpenKeysSite() => Links.Site("https://my.telegram.org/apps");

    private Task Complain(string text)
    {
        Error = text;
        return Task.CompletedTask;
    }

    private async Task SignInStep(Func<Task> work)
    {
        if (IsBusy) return;
        IsBusy = true;
        Error = "";
        try
        {
            await work();
        }
        catch (TdError e)
        {
            Error = Messages.SignIn(e);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void OnGroupAdded(GroupInfo info)
    {
        connected = info;
        OnPropertyChanged(nameof(GroupTitle));
        Categories.Clear();
        foreach (var topic in Link?.Topics.Where(topic => topic.Folder.Length > 0) ?? []) Categories.Add(topic.Name);
        Step = info is { HasTopics: true, CanCreateTopics: true } ? SetupStep.Categories : SetupStep.Done;
    }

    private GroupLink? Link => engine.Options.Current.Groups.FirstOrDefault(group => group.ChatId == connected?.Id);

    [RelayCommand]
    private async Task AddCategory()
    {
        var name = Category.Trim();
        if (name.Length == 0 || connected is null) return;
        if (name.Length > FolderNames.MaxTopicLength)
        {
            Error = $"Название длиннее {FolderNames.MaxTopicLength} знаков.";
            return;
        }
        if (Categories.Any(known => FolderNames.Same(known, name)))
        {
            Error = $"Категория «{name}» уже есть.";
            return;
        }
        if (!await Try(() => engine.Librarian.AddCategory(connected.Id, name))) return;
        Categories.Add(name);
        Category = "";
    }

    [RelayCommand]
    private void FinishCategories()
    {
        Error = "";
        Step = SetupStep.Done;
    }

    [RelayCommand]
    private void OpenFolder() => Links.Folder(Link is { } group ? Path.Combine(Root, group.Folder) : Root);

    [RelayCommand]
    private void Finish() => Finished?.Invoke();
}
