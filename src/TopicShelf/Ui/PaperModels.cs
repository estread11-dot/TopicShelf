using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using TopicShelf.Papers;
using TopicShelf.Storage;
using TopicShelf.Telegram;

namespace TopicShelf.Ui;

/// <summary>Плитка в галерее фонов.</summary>
public sealed partial class PaperTile(PaperView view, string name) : ObservableObject
{
    [ObservableProperty] private PaperView view = view;
    [ObservableProperty] private bool isChosen;

    public Paper Paper => View.Paper;
    public string Name { get; } = name;

    public override string ToString() => Name;
}

/// <summary>Окошко «Фон чата»: плитки по три в ряд, как в Telegram Desktop.</summary>
public sealed partial class PaperGalleryModel : DialogModel
{
    /// <summary>По столько маленьких картинок скачивается сразу.</summary>
    private const int AtOnce = 4;

    private readonly Engine engine;
    private readonly bool dark;
    private readonly Action<DialogModel> ask;
    private (int Version, Paper? Chosen) seen = (-1, null);
    private bool isLoading;

    [ObservableProperty] private string note = "";

    public PaperGalleryModel(Engine engine, Themes themes, Action<DialogModel> ask)
    {
        (this.engine, dark, this.ask) = (engine, themes.IsDark, ask);
        Refresh();
        Update().Watch("Обои");
    }

    public string Title => dark ? "Фон для тёмной темы" : "Фон для светлой темы";

    public ObservableCollection<PaperTile> Tiles { get; } = [];

    public override void Refresh()
    {
        var ready = engine.Account.State.Value is SignIn.Ready;
        Note = ready && engine.Account.Online.Value ? "" : ready ? "Нет связи с Telegram. Видны только фоны, которые уже есть на компьютере." : "Обои Telegram появятся здесь после входа в аккаунт.";
        var current = engine.Papers.Current(dark).Paper;
        if (seen == (engine.Papers.Version, current)) return;
        seen = (engine.Papers.Version, current);
        var papers = engine.Papers.Gallery(dark).ToList();
        // Telegram мог убрать выбранные обои из списка. На диске они остались.
        if (!papers.Any(current.Is)) papers.Insert(1, current);
        var known = Tiles.ToDictionary(tile => tile.Paper);
        Tiles.Become([.. papers.Select((paper, i) => known.GetValueOrDefault(paper)
            ?? new PaperTile(engine.Papers.Sample(paper), paper.Mine ? "Моя картинка" : paper.Kind == PaperKind.Own ? "Фон программы" : $"Обои Telegram, {i}"))]);
        foreach (var tile in Tiles) tile.IsChosen = tile.Paper.Is(current);
        LoadSamples().Watch("Маленькие картинки обоев");
    }

    private async Task Update()
    {
        if (engine.Account.State.Value is not SignIn.Ready) return;
        await engine.Papers.Refresh();
        Refresh();
    }

    private async Task LoadSamples()
    {
        if (isLoading) return;
        isLoading = true;
        try
        {
            var left = new Queue<PaperTile>(Tiles.Where(tile => tile.View.File is null && tile.Paper.NeedsFile));
            await Task.WhenAll(Enumerable.Range(0, AtOnce).Select(async _ =>
            {
                while (left.TryDequeue(out var tile)) tile.View = await engine.Papers.LoadSample(tile.Paper);
            }));
        }
        catch (TdError)
        {
            // Сеанс закрылся. На плитках остаётся одна заливка, при следующем открытии картинки докачаются.
        }
        finally
        {
            isLoading = false;
        }
    }

    [RelayCommand]
    private void Open(PaperTile tile) => Preview(tile.Paper, isNew: false);

    [RelayCommand]
    private void Remove(PaperTile tile)
    {
        engine.Papers.Remove(tile.Paper);
        Refresh();
    }

    /// <summary>Вернуть фон, который стоял сначала.</summary>
    [RelayCommand]
    private void Reset()
    {
        engine.Papers.Choose(null, dark);
        Close();
    }

    [RelayCommand]
    private async Task ChooseFile()
    {
        var dialog = new OpenFileDialog { Title = "Какую картинку поставить фоном", Filter = "Картинки|*.jpg;*.jpeg;*.png;*.webp;*.heic;*.bmp|Все файлы|*.*" };
        if (dialog.ShowDialog() == true) await Bring(dialog.FileName);
    }

    /// <summary>Берёт картинку с компьютера и показывает, как она будет смотреться.</summary>
    public async Task Bring(string picture)
    {
        Paper? paper = null;
        if (!await Try(async () => paper = await engine.Papers.Add(picture))) return;
        if (paper is null) Error = "Эту картинку открыть не получилось. Попробуйте другую, лучше JPG или PNG.";
        else Preview(paper, isNew: true);
    }

    private void Preview(Paper paper, bool isNew)
    {
        var chosen = engine.Papers.Current(dark).Paper;
        var preview = new PaperPreviewModel(engine.Papers, paper.Is(chosen) ? chosen : paper, dark);
        preview.Closed += () =>
        {
            if (preview.IsApplied) Close();
            else if (isNew) engine.Papers.Remove(paper);
        };
        ask(preview);
        preview.Load().Watch("Обои");
    }
}

/// <summary>Окошко предпросмотра: здесь же настраивается насыщенность узора или размытие.</summary>
public sealed partial class PaperPreviewModel : DialogModel
{
    private readonly Wallpapers papers;
    private readonly bool dark;

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(ApplyCommand))] private bool isReady;
    [ObservableProperty] private PaperView view;

    public PaperPreviewModel(Wallpapers papers, Paper paper, bool dark)
    {
        (this.papers, this.dark) = (papers, dark);
        view = papers.Sample(paper);
        isReady = !paper.NeedsFile;
    }

    /// <summary>Пользователь поставил этот фон.</summary>
    public bool IsApplied { get; private set; }

    public bool HasPattern => View.Paper.Kind is PaperKind.Own or PaperKind.Pattern;
    public bool IsPicture => View.Paper.Kind == PaperKind.Image;

    public double Intensity
    {
        get => View.Paper.Intensity;
        set => Change(View.Paper with { Intensity = (int)Math.Round(value) });
    }

    public bool Blur
    {
        get => View.Paper.Blur;
        set => Change(View.Paper with { Blur = value });
    }

    private void Change(Paper paper)
    {
        View = View with { Paper = paper };
        OnPropertyChanged(nameof(Intensity));
        OnPropertyChanged(nameof(Blur));
    }

    /// <summary>Приносит рисунок в полном качестве.</summary>
    public Task Load() => IsReady ? Task.CompletedTask : Try(async () =>
    {
        // Пока рисунок скачивался, насыщенность могли подвинуть: берём от него только файл.
        if (await papers.Load(View.Paper) is { } full) (View, IsReady) = (View with { File = full.File }, true);
        else Error = "Telegram не отдал этот рисунок. Выберите другой или попробуйте позже.";
    });

    [RelayCommand(CanExecute = nameof(IsReady))]
    private void Apply()
    {
        papers.Choose(View.Paper, dark);
        IsApplied = true;
        Close();
    }
}
