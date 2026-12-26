using System.Collections.Concurrent;
using TopicShelf.Storage;
using TopicShelf.Telegram;

namespace TopicShelf.Papers;

/// <summary>Фон ленты: какой выбран, какие есть ещё и где их взять.</summary>
public sealed class Wallpapers(OptionsStore options, PaperStore store, Backgrounds telegram)
{
    private readonly ConcurrentDictionary<(string Id, bool Small), Task<string?>> loading = new();
    private int version;

    /// <summary>Растёт, когда на диске появились новые фоны или исчезли старые.</summary>
    public int Version => Volatile.Read(ref version);

    /// <summary>
    /// Что показывать сейчас. Если пользователь ничего не выбирал, это классический узор Telegram.
    /// Пока его нет, а также когда выбранный файл пропал, вместо него собственный фон программы.
    /// </summary>
    public PaperView Current(bool dark) => (dark ? options.Current.DarkPaper : options.Current.LightPaper) is { } chosen && Saved(chosen) is { } view ? view : Usual(dark);

    /// <summary>Фон, который стоит, пока пользователь не выбрал другой.</summary>
    public PaperView Usual(bool dark)
    {
        if (store.Catalog.Classic is not { } classic || Saved(classic) is not { } view) return new PaperView(Paper.Own(dark));
        // В тёмной теме те же рисунки, но на графите.
        return dark ? view with { Paper = Paper.OwnDark with { Id = classic.Id, Kind = classic.Kind } } : view;
    }

    /// <summary>Галерея: сначала свой фон и картинки пользователя, потом обои Telegram. Подходящие к теме идут раньше.</summary>
    public IReadOnlyList<Paper> Gallery(bool dark) =>
        [.. new[] { Paper.Own(dark), Usual(dark).Paper }.Concat(store.Mine).Concat(store.Catalog.Papers.OrderBy(paper => paper.IsDark != dark)).Distinct()];

    /// <summary>Ставит фон для светлой или тёмной темы. Null возвращает обычный.</summary>
    public void Choose(Paper? paper, bool dark) => options.Update(known => dark ? known with { DarkPaper = paper } : known with { LightPaper = paper });

    /// <summary>Спрашивает у Telegram, какие есть обои, и приносит классический узор и выбранные, если их ещё нет на диске.</summary>
    public async Task Refresh(CancellationToken stop = default)
    {
        var offered = await telegram.List().WaitAsync(stop).ConfigureAwait(false);
        var classic = offered.FirstOrDefault(paper => paper is { Id: Backgrounds.Classic, IsDark: false })
            ?? await telegram.Find(Backgrounds.Classic).WaitAsync(stop).ConfigureAwait(false)
            ?? offered.FirstOrDefault(paper => paper is { Kind: PaperKind.Pattern, IsDark: false });
        store.Remember(new Catalog { Classic = classic, Papers = offered });
        Interlocked.Increment(ref version);
        foreach (var needed in new[] { classic, options.Current.LightPaper, options.Current.DarkPaper }.OfType<Paper>().Where(paper => !paper.Mine))
            await Load(needed).WaitAsync(stop).ConfigureAwait(false);
    }

    /// <summary>Фон с рисунком в полном качестве: с диска или из Telegram. Null, если получить его не удалось.</summary>
    public async Task<PaperView?> Load(Paper paper) => Saved(paper) ?? (await Fetch(paper, small: false).ConfigureAwait(false) is { } file ? new PaperView(paper, file) : null);

    /// <summary>То, чего хватит для маленькой плитки. Без рисунка видна хотя бы заливка.</summary>
    public PaperView Sample(Paper paper) => new(paper, store.FileOf(paper, small: true) ?? store.FileOf(paper));

    public async Task<PaperView> LoadSample(Paper paper) => Sample(paper) is var ready && (ready.File is not null || !paper.NeedsFile)
        ? ready : new PaperView(paper, await Fetch(paper, small: true).ConfigureAwait(false));

    /// <summary>Картинка пользователя. Null, если файл открыть нельзя.</summary>
    public Task<Paper?> Add(string picture) => Task.Run(() =>
    {
        var paper = store.Add(picture);
        Interlocked.Increment(ref version);
        return paper;
    });

    /// <summary>Убирает копию картинки пользователя. Исходный файл остаётся на месте.</summary>
    public void Remove(Paper paper)
    {
        store.Drop(paper);
        options.Update(known => known with { LightPaper = Without(known.LightPaper), DarkPaper = Without(known.DarkPaper) });
        Interlocked.Increment(ref version);

        Paper? Without(Paper? chosen) => chosen is { Mine: true } && chosen.Id == paper.Id ? null : chosen;
    }

    private PaperView? Saved(Paper paper) => !paper.NeedsFile ? new PaperView(paper) : store.FileOf(paper) is { } file ? new PaperView(paper, file) : null;

    private async Task<string?> Fetch(Paper paper, bool small)
    {
        var key = (paper.Id, small);
        try
        {
            return await loading.GetOrAdd(key, _ => FetchNow(paper, small)).ConfigureAwait(false);
        }
        finally
        {
            loading.TryRemove(key, out _);
        }
    }

    private async Task<string?> FetchNow(Paper paper, bool small)
    {
        if (paper.Mine || await telegram.Download(paper, small).ConfigureAwait(false) is not { } content) return null;
        var file = store.Keep(paper, content, small);
        // Маленькая картинка всегда простая, а в рисунке может оказаться то, чего программа не понимает.
        if (!small && !await PaperPainter.CanRead(new PaperView(paper, file)).ConfigureAwait(false))
        {
            ErrorLog.Write("Обои", new InvalidDataException($"Рисунок «{paper.Id}» не читается"));
            store.Drop(paper);
            return null;
        }
        Interlocked.Increment(ref version);
        return file;
    }
}
