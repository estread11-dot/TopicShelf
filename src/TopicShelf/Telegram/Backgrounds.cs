using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Text.Json;
using TopicShelf.Papers;

namespace TopicShelf.Telegram;

/// <summary>
/// Обои, которые Telegram предлагает этому аккаунту. Права на картинки принадлежат Telegram и их авторам,
/// поэтому вместе с программой они не распространяются: каждый получает их сам, через официальный API.
/// </summary>
public sealed class Backgrounds
{
    /// <summary>Под этим именем в Telegram лежит классический узор с животными и рисунками.</summary>
    public const string Classic = "fqv01SQemVIBAAAApND8LDRUhRU";

    private readonly TdClient td;
    private readonly Account account;
    private readonly ConcurrentDictionary<string, (int Full, int Small)> files = new();

    public Backgrounds(TdClient td, Account account)
    {
        (this.td, this.account) = (td, account);
        // Номера файлов живут до закрытия сеанса: в следующем под ними окажутся другие файлы.
        account.State.Changed += state =>
        {
            if (state is not SignIn.Ready) files.Clear();
        };
    }

    public async Task<ImmutableArray<Paper>> List()
    {
        var answer = await td.Call("getInstalledBackgrounds", ("for_dark_theme", false)).ConfigureAwait(false);
        return [.. answer.List("backgrounds").Select(Read).OfType<Paper>().Distinct()];
    }

    /// <summary>Обои по имени. Null, если таких нет.</summary>
    public async Task<Paper?> Find(string name)
    {
        try
        {
            return Read(await td.Call("searchBackground", ("name", name)).ConfigureAwait(false));
        }
        catch (TdError e) when (e.Code is 400 or 404)
        {
            return null;
        }
    }

    /// <summary>Скачивает рисунок обоев или его маленькую картинку. Null, если её у Telegram нет.</summary>
    public async Task<byte[]?> Download(Paper paper, bool small)
    {
        if (!files.TryGetValue(paper.Id, out var known) && (await Find(paper.Id).ConfigureAwait(false) is null || !files.TryGetValue(paper.Id, out known))) return null;
        var file = small ? known.Small : known.Full;
        return file == 0 ? null : await account.Download(file).ConfigureAwait(false);
    }

    private Paper? Read(JsonElement item)
    {
        var type = item.Obj("type") ?? default;
        var paper = new Paper { Id = item.Str("name"), IsDark = item.Bool("is_dark") };
        switch (type.Type())
        {
            case "backgroundTypeWallpaper":
                paper = paper with { Kind = PaperKind.Image, Blur = type.Bool("is_blurred") };
                break;
            case "backgroundTypePattern":
                paper = Filled(paper, type) with { Kind = PaperKind.Pattern, Ink = type.Bool("is_inverted") ? Ink.Glow : Ink.Darker, Intensity = Math.Abs(type.Int("intensity")) };
                break;
            case "backgroundTypeFill":
                return Filled(paper, type) with { Kind = PaperKind.Fill };
            default:
                return null;
        }
        if (paper.Id.Length == 0 || item.Obj("document") is not { } document || document.Obj("document") is not { } full) return null;
        files[paper.Id] = (full.Int("id"), document.Obj("thumbnail")?.Obj("file")?.Int("id") ?? 0);
        return paper;
    }

    private static Paper Filled(Paper paper, JsonElement type)
    {
        var fill = type.Obj("fill") ?? default;
        return fill.Type() switch
        {
            "backgroundFillSolid" => paper with { Colors = Paper.ColorsOf(fill.Int("color")) },
            "backgroundFillGradient" => paper with { Colors = Paper.ColorsOf(fill.Int("top_color"), fill.Int("bottom_color")), Angle = fill.Int("rotation_angle") },
            "backgroundFillFreeformGradient" => paper with { Colors = Paper.ColorsOf(fill.List("colors").Select(color => color.GetInt32())) },
            _ => paper,
        };
    }
}
