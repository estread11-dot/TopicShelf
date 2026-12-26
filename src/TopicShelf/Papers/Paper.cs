using System.Globalization;
using System.Text.Json.Serialization;

namespace TopicShelf.Papers;

public enum PaperKind
{
    /// <summary>Собственный узор программы.</summary>
    Own,

    /// <summary>Узор Telegram поверх заливки.</summary>
    Pattern,

    /// <summary>Картинка: из Telegram или с компьютера.</summary>
    Image,

    /// <summary>Только заливка.</summary>
    Fill,
}

/// <summary>Как линии узора ложатся на заливку.</summary>
public enum Ink
{
    /// <summary>Темнее заливки. Так рисуются светлые обои Telegram.</summary>
    Darker,

    /// <summary>Светлее заливки.</summary>
    Lighter,

    /// <summary>Фон чёрный, а заливка видна только в самих линиях. Так устроены многие тёмные обои Telegram.</summary>
    Glow,
}

/// <summary>Фон ленты: всё, что нужно, чтобы его нарисовать, кроме самого рисунка. Рисунок лежит рядом, в файле.</summary>
public sealed record Paper
{
    /// <summary>Имя обоев в Telegram, а у своей картинки имя её копии.</summary>
    public required string Id { get; init; }

    public PaperKind Kind { get; init; }

    /// <summary>Картинку принёс сам пользователь.</summary>
    public bool Mine { get; init; }

    /// <summary>Подходит к тёмной теме.</summary>
    public bool IsDark { get; init; }

    /// <summary>
    /// От одного до четырёх цветов в той же записи, что и в ссылках Telegram: «dbddbb~6ba587~d5d88d~88b884».
    /// Один цвет — ровный фон, два — переход, три и четыре — свободный перелив.
    /// </summary>
    public string Colors { get; init; } = "";

    /// <summary>Поворот перехода из двух цветов по часовой стрелке. Ноль — сверху вниз.</summary>
    public int Angle { get; init; }

    public Ink Ink { get; init; }

    /// <summary>Насыщенность узора, от 0 до 100.</summary>
    public int Intensity { get; init; } = 50;

    /// <summary>Картинку надо размыть.</summary>
    public bool Blur { get; init; }

    [JsonIgnore]
    public bool NeedsFile => Kind is PaperKind.Pattern or PaperKind.Image;

    [JsonIgnore]
    public IReadOnlyList<int> Palette => [.. Colors.Split('~').Select(color => int.TryParse(color, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var value) ? value & 0xFFFFFF : -1).Where(color => color >= 0)];

    /// <summary>Небо и рисунки по теме программы.</summary>
    public static Paper OwnLight { get; } = new() { Id = "own", Colors = "a9d6f0~bfe1f3~c8e6e2", Angle = 315, Ink = Ink.Lighter, Intensity = 45 };

    /// <summary>Те же рисунки на графите для тёмной темы.</summary>
    public static Paper OwnDark { get; } = new() { Id = "own", IsDark = true, Colors = "15181a~1a1e20~202427", Angle = 315, Ink = Ink.Lighter, Intensity = 8 };

    public static Paper Own(bool dark) => dark ? OwnDark : OwnLight;

    public static string ColorsOf(params IEnumerable<int> colors) => string.Join('~', colors.Select(color => (color & 0xFFFFFF).ToString("x6", CultureInfo.InvariantCulture)));

    /// <summary>Тот же фон, даже если пользователь подкрутил насыщенность или размытие.</summary>
    public bool Is(Paper other) => this with { Intensity = other.Intensity, Blur = other.Blur } == other;
}

/// <summary>Фон и файл с его рисунком. Файла может ещё не быть, тогда видна только заливка.</summary>
public sealed record PaperView(Paper Paper, string? File = null);
