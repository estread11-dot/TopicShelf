using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TopicShelf.Files;
using TopicShelf.Media;
using TopicShelf.Storage;
using TopicShelf.Telegram;
using TopicShelf.Work;

namespace TopicShelf.Ui;

public enum BubbleState
{
    /// <summary>В очереди: часики.</summary>
    Waiting,

    /// <summary>Загружается: кружок хода.</summary>
    Sending,

    /// <summary>В Telegram, но с компьютера ещё не стёрт: одна галочка.</summary>
    Sent,

    /// <summary>В Telegram и стёрт с компьютера: две галочки.</summary>
    Done,
}

/// <summary>Сообщение с файлом в ленте.</summary>
public sealed partial class FileBubble(string path) : ObservableObject
{
    private const double Widest = 330, Highest = 330, Narrowest = 180;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsWaiting), nameof(IsSending), nameof(IsSent), nameof(IsDone), nameof(Hint))] private BubbleState state;
    [ObservableProperty] private string detail = "";
    [ObservableProperty] private string time = "";
    [ObservableProperty] private string length = "";
    [ObservableProperty] private double fraction;
    [ObservableProperty] private bool isUnknown;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasPicture), nameof(IsWide), nameof(PictureWidth), nameof(PictureHeight))] private BitmapSource? picture;

    /// <summary>В Telegram такое сообщение показывается крупной картинкой: это видео или фото.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsWide))] private bool looksWide;

    /// <summary>Сообщение только что нашли поиском.</summary>
    [ObservableProperty] private bool isFound;

    public string Path { get; } = path;
    public string Name { get; } = System.IO.Path.GetFileName(path);
    public string Glyph { get; } = Glyphs.Of(path);
    public string? DeliveryId { get; set; }

    /// <summary>Размер и время изменения: по ним видно, что в Telegram попал именно этот файл, а не прежний с таким же именем.</summary>
    public (long Size, DateTime Changed) Stamp { get; set; }

    /// <summary>Так сообщение назовёт программа чтения с экрана.</summary>
    public override string ToString() => $"{Name}, {Hint}";

    /// <summary>Чёткую картинку уже попросили у Windows.</summary>
    public bool IsPictureAsked { get; set; }

    public bool IsWaiting => State == BubbleState.Waiting;
    public bool IsSending => State == BubbleState.Sending;
    public bool IsSent => State == BubbleState.Sent;
    public bool IsDone => State == BubbleState.Done;
    public bool HasPicture => Picture is not null;
    public bool IsWide => LooksWide && HasPicture;

    public string Hint => State switch
    {
        BubbleState.Waiting => "Ждёт очереди",
        BubbleState.Sending => "Загружается",
        BubbleState.Sent => "В Telegram, но с компьютера ещё не стёрт",
        _ => "В Telegram, с компьютера стёрт",
    };

    public double PictureWidth => Fit().Width;
    public double PictureHeight => Fit().Height;

    private (double Width, double Height) Fit()
    {
        if (Picture is not { PixelWidth: > 0, PixelHeight: > 0 } source) return (Widest, Widest * 0.6);
        var scale = Math.Min(Widest / source.PixelWidth, Highest / source.PixelHeight);
        return (Math.Max(Narrowest, source.PixelWidth * scale), Math.Max(100, source.PixelHeight * scale));
    }
}

/// <summary>Дата или другая служебная надпись посреди ленты.</summary>
public sealed record ServiceNote(string Text)
{
    public override string ToString() => Text;
}

/// <summary>Кнопка в начале ленты: показать то, что раньше.</summary>
public sealed record EarlierNote(string Text)
{
    public override string ToString() => Text;
}

/// <summary>Сообщение от самой программы: файлам нужна помощь. Под ним кнопки, как у ботов.</summary>
public sealed partial class NoticeBubble(string key) : ObservableObject
{
    [ObservableProperty] private string title = "";
    [ObservableProperty] private string text = "";
    [ObservableProperty] private string names = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsFree))] private bool isBusy;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanOpenFolder), nameof(CanApprove), nameof(CanCreateTopic), nameof(CanRetry), nameof(CanEraseTwins), nameof(CanSendAgain), nameof(CanShow))]
    private Remedy remedies;

    public string Key { get; } = key;
    public override string ToString() => Title;
    public AttentionInfo Info { get; private set; } = null!;
    public bool IsFree => !IsBusy;

    public bool CanOpenFolder => Remedies.HasFlag(Remedy.OpenFolder);
    public bool CanApprove => Remedies.HasFlag(Remedy.Approve);
    public bool CanCreateTopic => Remedies.HasFlag(Remedy.CreateTopic);
    public bool CanRetry => Remedies.HasFlag(Remedy.Retry);
    public bool CanEraseTwins => Remedies.HasFlag(Remedy.EraseTwins);
    public bool CanSendAgain => Remedies.HasFlag(Remedy.SendAgain);
    public bool CanShow => Remedies.HasFlag(Remedy.ShowInTelegram);

    public void Update(AttentionInfo info)
    {
        Info = info;
        (Title, Text, Remedies) = (info.Title, info.Text, info.Remedies);
        // Одно имя уже есть в заголовке.
        Names = info.Files.Count > 1 ? Words.Some([.. info.Files.Take(200).Select(file => file.Name)]) : "";
    }
}

/// <summary>Лента выбранной категории: что уже в Telegram, что загружается, что ждёт и чему нужна помощь.</summary>
public sealed partial class ChatModel(Engine engine, Action<DialogModel> ask) : ObservableObject
{
    private const int Portion = 100;

    private readonly Dictionary<string, FileBubble> byDelivery = [];
    private readonly Dictionary<string, FileBubble> byPath = new(StringComparer.OrdinalIgnoreCase);
    private (int Board, int Ledger, CategoryKey Key, int Limit) seen;
    private int limit = Portion;

    [ObservableProperty] private string empty = "";

    public CategoryItem? Category { get; private set; }

    public ObservableCollection<object> Items { get; } = [];

    /// <summary>Это сообщение надо показать на экране.</summary>
    public event Action<FileBubble>? Revealed;

    public void Open(CategoryItem? category)
    {
        if (Category?.Key == category?.Key)
        {
            Category = category;
            return;
        }
        Category = category;
        limit = Portion;
        Items.Clear();
        byDelivery.Clear();
        byPath.Clear();
        seen = default;
        Refresh();
    }

    /// <summary>Находит в ленте загруженный файл и подсвечивает его.</summary>
    public void Reveal(string deliveryId)
    {
        var place = Sent().FindIndex(item => item.Id == deliveryId);
        if (place < 0) return;
        limit = Math.Max(limit, Sent().Length - place + 20);
        Refresh();
        if (!byDelivery.TryGetValue(deliveryId, out var bubble)) return;
        foreach (var other in byDelivery.Values) other.IsFound = other == bubble;
        Revealed?.Invoke(bubble);
    }

    public void Refresh()
    {
        if (Category is not { } category) return;
        var now = (engine.Board.Version, engine.Ledger.Version, category.Key, limit);
        if (seen != now)
        {
            seen = now;
            Rebuild(category);
        }
        ShowProgress();
    }

    private ImmutableArray<Delivery> Sent() => Category is not { } category ? []
        : [.. engine.Ledger.All.Where(item => item.IsInGroup && category.Owns(item)).OrderBy(item => item.SentAt)];

    private void Rebuild(CategoryItem category)
    {
        var items = new List<object>();
        var sent = Sent();
        if (sent.Length > limit) items.Add(new EarlierNote($"Показать более ранние: {sent.Length - limit}"));
        DateTime day = default;
        foreach (var delivery in sent.TakeLast(limit))
        {
            var moment = delivery.SentAt.ToLocalTime();
            if (moment.Date != day) items.Add(new ServiceNote(Words.Day(day = moment.Date)));
            items.Add(Describe(delivery));
        }

        var mine = engine.Board.Items.Values.Where(category.Owns).ToList();
        var waiting = mine.Where(item => !item.NeedsAttention && item.State != FileState.Erasing).OrderBy(item => item.Order).ToList();
        items.AddRange(waiting.Take(Portion).Select(Describe));
        if (waiting.Count > Portion) items.Add(new ServiceNote($"и ещё {Words.Files(waiting.Count - Portion)} в очереди"));

        var known = Items.OfType<NoticeBubble>().ToDictionary(notice => notice.Key);
        // Согласие загрузить старые файлы даётся сразу на всю группу, поэтому и вопрос виден в каждой её категории.
        var unapproved = engine.Board.Items.Values.Where(item => item is { NeedsAttention: true, Issue: FolderIssue.NotApproved } && Whereabouts(item).ChatId == category.Key.ChatId);
        foreach (var info in Attention.Of(mine.Where(item => item.NeedsAttention && item.Issue != FolderIssue.NotApproved).Concat(unapproved), Whereabouts))
        {
            var notice = known.GetValueOrDefault(info.Key) ?? new NoticeBubble(info.Key);
            notice.Update(info);
            items.Add(notice);
        }
        Items.Become(items);
        Empty = items.Count > 0 ? "" : category.EmptyText;
    }

    private FileBubble Describe(Delivery delivery)
    {
        if (!byDelivery.TryGetValue(delivery.Id, out var bubble))
        {
            // Файл только что загрузился: сообщение остаётся тем же самым, вместе с картинкой.
            bubble = byPath.GetValueOrDefault(delivery.Path) is { } known && known.Stamp == (delivery.Stamp.Size, delivery.Stamp.Changed) ? known : new FileBubble(delivery.Path);
            bubble.DeliveryId = delivery.Id;
            byDelivery[delivery.Id] = bubble;
            byPath.Remove(delivery.Path);
            if (!bubble.IsPictureAsked) LoadThumb(bubble, delivery.Id);
        }
        bubble.LooksWide = delivery.Kind is ParcelKind.Video or ParcelKind.Photo;
        bubble.Length = delivery.Seconds > 0 ? Words.Length(delivery.Seconds) : "";
        bubble.Time = delivery.SentAt.ToLocalTime().ToString("HH:mm");
        bubble.Detail = Words.Size(delivery.Stamp.Size);
        bubble.State = delivery.State == DeliveryState.Finished ? BubbleState.Done : BubbleState.Sent;
        return bubble;
    }

    private FileBubble Describe(FileItem item)
    {
        if (!byPath.TryGetValue(item.Path, out var bubble)) byPath[item.Path] = bubble = new FileBubble(item.Path);
        (bubble.DeliveryId, bubble.Stamp) = (item.DeliveryId, (item.Size, item.Changed));
        bubble.State = item.InHands ? BubbleState.Sending : BubbleState.Waiting;
        if (!item.InHands) bubble.Detail = item.State == FileState.Settling ? $"{Words.Size(item.Size)}, готовится" : $"{Words.Size(item.Size)}, ждёт очереди";
        bubble.LooksWide = bubble.Glyph == "\uE714";
        if (!bubble.IsPictureAsked) LoadPicture(bubble);
        return bubble;
    }

    private async void LoadThumb(FileBubble bubble, string deliveryId)
    {
        bubble.IsPictureAsked = true;
        bubble.Picture = await Task.Run(() => engine.Thumbs.Load(deliveryId));
    }

    private async void LoadPicture(FileBubble bubble)
    {
        bubble.IsPictureAsked = true;
        bubble.Picture = await MediaReader.Preview(bubble.Path, side: 330);
    }

    private void ShowProgress()
    {
        var view = engine.Conveyor.View;
        if (view.Item is not { } item || !byPath.TryGetValue(item.Path, out var bubble)) return;
        var checking = item.State == FileState.Checking;
        var uploaded = !checking && item.Size > 0 && view.Done >= item.Size;
        bubble.IsUnknown = checking || uploaded;
        bubble.Fraction = checking || item.Size == 0 ? 0 : Math.Min(1, (double)view.Done / item.Size);
        bubble.Detail = checking ? "Проверяю, не загружался ли раньше"
            : uploaded ? "Жду подтверждения Telegram"
            : $"{Words.Size(view.Done)} из {Words.Size(item.Size)}" + (view.Speed > 1000 ? $", {Words.Speed(view.Speed)}" : "");
    }

    /// <summary>Группа и папка файла: берём с диска, потому что категории у него может ещё не быть.</summary>
    private (long ChatId, string Group, string Folder) Whereabouts(FileItem item)
    {
        var options = engine.Options.Current;
        var parts = Path.GetRelativePath(options.Root, item.Path).Split(Path.DirectorySeparatorChar);
        var group = options.Groups.FirstOrDefault(link => string.Equals(link.Folder, parts[0], StringComparison.OrdinalIgnoreCase));
        return (group?.ChatId ?? 0, group?.Title ?? parts[0], item.Issue is FolderIssue.NotApproved or FolderIssue.GroupGone || parts.Length < 3 ? "" : parts[1]);
    }

    [RelayCommand]
    private void ShowEarlier()
    {
        limit += Portion;
        Refresh();
    }

    /// <summary>Нажатие на сообщение: загруженное открывается в Telegram, остальное — в папке.</summary>
    [RelayCommand]
    private void OpenBubble(FileBubble bubble)
    {
        if (bubble.State is BubbleState.Sent or BubbleState.Done) ShowInTelegram(bubble);
        else Links.File(bubble.Path);
    }

    [RelayCommand]
    private void ShowInTelegram(FileBubble bubble)
    {
        if (Find(bubble.DeliveryId) is { } delivery) Links.Message(delivery.ChatId, delivery.TopicId, delivery.MessageId);
    }

    [RelayCommand]
    private void Forget(FileBubble bubble) => ask(new QuestionModel("Забыть этот файл?",
        $"«{bubble.Name}» останется в Telegram. Но если такой же файл снова появится в папке, программа загрузит его ещё раз.", "Забыть", () =>
        {
            if (Find(bubble.DeliveryId) is not { } delivery) return Task.CompletedTask;
            engine.Ledger.Forget(delivery.Id);
            engine.Thumbs.Forget(delivery.Id);
            return Task.CompletedTask;
        }));

    private Delivery? Find(string? deliveryId) => engine.Ledger.All.FirstOrDefault(item => item.Id == deliveryId);

    [RelayCommand]
    private void OpenNoticeFolder(NoticeBubble notice)
    {
        if (notice.Info.Files is [var only]) Links.File(only.Path);
        else if (notice.Info.Files.Count > 0) Links.Folder(Path.GetDirectoryName(notice.Info.Files[0].Path)!);
    }

    [RelayCommand]
    private void Approve(NoticeBubble notice)
    {
        var bin = engine.Options.Current.Erase == EraseMode.ToBin;
        ask(new QuestionModel($"Загрузить {Words.Files(notice.Info.Files.Count)}?",
            $"Они появятся в группе Telegram, а с компьютера {(bin ? "уйдут в Корзину" : "сотрутся насовсем, минуя Корзину")}. Если какие-то файлы нужны вам на компьютере, сначала скопируйте их в другое место.",
            "Загрузить и стереть", () =>
            {
                engine.Librarian.Approve(notice.Info.ChatId);
                engine.Look();
                return Task.CompletedTask;
            }));
    }

    [RelayCommand]
    private Task CreateTopic(NoticeBubble notice) => With(notice, async () =>
    {
        await engine.Librarian.CreateTopicFor(notice.Info.ChatId, notice.Info.Folder);
        engine.Look();
    });

    [RelayCommand]
    private void Retry(NoticeBubble notice)
    {
        var paths = notice.Info.Files.Select(file => file.Path).ToHashSet();
        engine.Conveyor.Retry(item => paths.Contains(item.Path));
    }

    [RelayCommand]
    private Task EraseTwins(NoticeBubble notice) => With(notice, async () =>
    {
        foreach (var file in notice.Info.Files) await engine.Conveyor.EraseDuplicate(file.Path);
    });

    [RelayCommand]
    private void SendAgain(NoticeBubble notice)
    {
        foreach (var file in notice.Info.Files) engine.Conveyor.Force(file.Path);
    }

    [RelayCommand]
    private void ShowTwin(NoticeBubble notice)
    {
        if (Find(notice.Info.Files[0].DeliveryId) is { } twin) Reveal(twin.Id);
    }

    private static async Task With(NoticeBubble notice, Func<Task> work)
    {
        if (notice.IsBusy) return;
        notice.IsBusy = true;
        try
        {
            await work();
        }
        catch (TdError e)
        {
            notice.Text = Messages.General(e);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            notice.Text = $"Не получилось: {e.Message}";
        }
        finally
        {
            notice.IsBusy = false;
        }
    }
}
