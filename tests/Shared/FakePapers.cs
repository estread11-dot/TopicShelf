using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using TopicShelf.Papers;
using TopicShelf.Telegram;

namespace TopicShelf.Fakes;

/// <summary>Обои на поддельном сервере.</summary>
public sealed record FakePaper
{
    public required string Name { get; init; }

    /// <summary>Рисунок. Пустой у обоев из одной заливки.</summary>
    public byte[] Content { get; init; } = [];

    public byte[] Small { get; init; } = [];
    public bool IsPattern { get; init; }
    public bool Default { get; init; } = true;

    /// <summary>Ложь, если в общем списке их нет, а найти можно только по имени.</summary>
    public bool Listed { get; init; } = true;

    public bool Dark { get; init; }
    public bool Inverted { get; init; }
    public bool Blurred { get; init; }
    public int[] Colors { get; init; } = [];
    public int Angle { get; init; }
    public int Intensity { get; init; } = 50;
}

/// <summary>
/// Обои для учебного режима. Настоящие обои Telegram сюда класть нельзя, поэтому все узоры и картинки
/// нарисованы здесь же, кодом. Устроены они так же, как настоящие.
/// </summary>
public static class FakePapers
{
    private const int PageWidth = 1440, PageHeight = 2960;

    private static readonly string[] Animals =
    [
        "M-26-8L-22-30-8-20H8L22-30 26-8C28 14 14 26 0 26S-28 14-26-8ZM-11-2h.1M11-2h.1M-4 8l4 4 4-4M-34 4l-12-3M-34 10l-12 2M34 4l12-3M34 10l12 2",
        "M-30 0C-16-18 10-18 24 0 10 18-16 18-30 0ZM24 0L40-12V12ZM-16-3h.1M-4-10C2-4 2 4-4 10",
        "M-28 6C-20-14 4-18 16-6L28-8 18 4C14 20-10 24-28 6ZM10-4h.1M-12 4C-4 12 6 10 8 2",
        "M-20-6C-32-20-42-6-30 0-42 6-32 20-20 6H20C32 20 42 6 30 0 42-6 32-20 20-6Z",
        "M-10 6c6-7 14-7 20 0 5 6 1 13-5 12-4-1-6-1-10 0-6 1-10-6-5-12zM-14-4a4 5 0 11.1 0zM-5-12a4 5 0 11.1 0zM6-12a4 5 0 11.1 0zM15-4a4 5 0 11.1 0z",
        "M-30 22H24C32 22 34 10 30 2M30 2l6-10M26 4l-2-12M-14 22C-34 14-26-16-4-14 16-12 14 14-2 12-14 10-12-4-3-3",
        "M0-6C-10-28-36-22-30-4-26 8-10 6 0-2M0-6C10-28 36-22 30-4 26 8 10 6 0-2M-2 2C-16 4-20 20-8 22-2 22 0 12 0 2M2 2C16 4 20 20 8 22M0-8V20M0-8l-6-12M0-8l6-12",
    ];

    private static readonly string[] Forest =
    [
        "M-28 2C-28-30 28-30 28 2ZM-10 2C-8 14-12 24-12 28H12C12 24 8 14 10 2M-10-12h.1M8-14h.1",
        "M-16-6C-16 16-6 24 0 30 6 24 16 16 16-6M-20-6C-20-22 20-22 20-6ZM0-18V-28",
        "M-20 24C-28-8 4-30 26-26 30-2 10 26-20 24ZM-28 34C-16 10 0-4 14-14",
        "M0-34L16-10H8L22 10H10L26 28H-26L-10 10H-22L-8-10H-16ZM0 28V38",
        "M0-24C10-8 18 0 18 10A18 18 0 11-18 10C-18 0-10-8 0-24Z",
        "M0 30C-4 10-4-10 0-30M0 14C10 14 20 6 22-4 10-4 2 4 0 14M0 2C-10 2-20-6-22-16-10-16-2-8 0 2M0-10C8-10 14-16 16-24 8-24 2-18 0-10",
    ];

    private static readonly string[] Sky =
    [
        "M0-18A18 18 0 11-.1-18ZM-16 8C-40 22-34 28-4 14 28-2 46-20 16-8",
        "M8-26A26 26 0 1024 14 20 20 0 018-26Z",
        "M0-34C14-20 14 0 10 16H-10C-14 0-14-20 0-34ZM-12 2L-22 18-10 16M12 2L22 18 10 16M0-14A5 5 0 11-.1-14ZM-5 22V30M5 22V30M0 22V34",
        "M0-24L7-8 24-7 11 4 15 21 0 12-15 21-11 4-24-7-7-8Z",
        "M-22 14a12 12 0 012-24 17 17 0 0133 4 10 10 0 01.6 20z",
        "M-6-10L-34 18M-10-2L-26 14M0-12A8 8 0 11-.1-12Z",
    ];

    private static readonly Lazy<IReadOnlyList<FakePaper>> Drawn = new(() => OnStage(Draw));

    public static IReadOnlyList<FakePaper> All => Drawn.Value;

    private static IReadOnlyList<FakePaper> Draw() =>
    [
        Pattern(Backgrounds.Classic, Animals, [0xDBDDBB, 0x6BA587, 0xD5D88D, 0x88B884]),
        Pattern("forest", Forest, [0xF6E2B8, 0xE9B98C, 0xFBEFD0, 0xF0C49A], intensity: 40),
        Pattern("space", Sky, [0xA5DCEF, 0x7FC4E6, 0xC9ECF4, 0x8FD3E3], intensity: 45),
        Pattern("roses", Animals, [0xF9D5CB, 0xF2B3AA], intensity: 45) with { Angle = 45 },
        new() { Name = "a8e0d0-f6efb8?rotation=45", Colors = [0xA8E0D0, 0xF6EFB8], Angle = 45 },
        new() { Name = "fbe3c2~c8e7df~f7c7b4~b7dcec", Colors = [0xFBE3C2, 0xC8E7DF, 0xF7C7B4, 0xB7DCEC] },
        Picture("hills", night: false),
        Picture("mist", night: false) with { Blurred = true },
        Pattern("lights", Animals, [0x7FD6C2, 0xE8C37A, 0xF0917A, 0x6FB6E0], intensity: 45) with { Dark = true, Inverted = true },
        Pattern("fern", Forest, [0x2C3F36, 0x1C2A24, 0x33483D, 0x18231E], intensity: 60) with { Dark = true },
        Picture("night", night: true) with { Dark = true },
        new() { Name = "202427", Colors = [0x202427], Dark = true },
    ];

    /// <summary>Рисованию в Windows нужен поток особого вида (STA).</summary>
    public static T OnStage<T>(Func<T> work)
    {
        var (result, failure) = (default(T), default(Exception));
        var stage = new Thread(() =>
        {
            try
            {
                result = work();
            }
            catch (Exception e)
            {
                failure = e;
            }
        });
        stage.SetApartmentState(ApartmentState.STA);
        stage.Start();
        stage.Join();
        return failure is null ? result! : throw new InvalidOperationException("Рисование", failure);
    }

    public static byte[] Pack(string svg)
    {
        using var packed = new MemoryStream();
        using (var zip = new GZipStream(packed, CompressionLevel.Fastest)) zip.Write(Encoding.UTF8.GetBytes(svg));
        return packed.ToArray();
    }

    private static FakePaper Pattern(string name, string[] figures, int[] colors, int intensity = 50)
    {
        var random = new Random(name.Length * 7 + figures.Length);
        var svg = new StringBuilder($"<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 {PageWidth} {PageHeight}\"><style>.a{{fill:none;stroke:#000;stroke-width:3.4;stroke-linecap:round;stroke-linejoin:round}}</style><g class=\"a\">");
        const int across = 8, down = 16;
        for (var row = 0; row < down; row++)
            for (var column = 0; column < across; column++)
            {
                var x = (column + 0.5) * PageWidth / across + random.Next(-14, 14);
                var y = (row + 0.5 + (column % 2 == 0 ? 0.18 : -0.18)) * PageHeight / down + random.Next(-12, 12);
                var figure = figures[(row * 3 + column * 2 + random.Next(2)) % figures.Length];
                svg.Append(CultureInfo.InvariantCulture, $"<g transform=\"translate({x:0.#} {y:0.#})rotate({random.Next(-28, 28)})scale({1.45 + random.NextDouble() * 0.35:0.##})\"><path d=\"{figure}\"/></g>");
                svg.Append(CultureInfo.InvariantCulture, $"<circle cx=\"{x + 92:0.#}\" cy=\"{y + 70:0.#}\" r=\"{random.Next(3, 9)}\"/>");
            }
        var content = Pack(svg.Append("</g></svg>").ToString());
        var drawing = Tgv.Read(content)!;
        return new FakePaper { Name = name, IsPattern = true, Content = content, Colors = colors, Intensity = intensity, Small = Save(new PngBitmapEncoder(), 155, 320, stage =>
        {
            stage.PushTransform(new ScaleTransform(155 / drawing.Page.Width, 320 / drawing.Page.Height));
            stage.DrawDrawing(drawing.Drawing);
        }) };
    }

    private static FakePaper Picture(string name, bool night) => new()
    {
        Name = name, Content = Landscape(1080, 1920, night), Small = Landscape(180, 320, night),
    };

    /// <summary>Холмы, ёлки и солнце или луна.</summary>
    private static byte[] Landscape(int width, int height, bool night) => Save(new JpegBitmapEncoder { QualityLevel = 90 }, width, height, stage =>
    {
        stage.PushTransform(new ScaleTransform(width / 1080.0, height / 1920.0));
        Brush Of(string color) => new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
        var sky = night ? ("#1C2A2E", "#4B6A68") : ("#A9DCF0", "#FCE9C6");
        stage.DrawRectangle(new LinearGradientBrush((Color)ColorConverter.ConvertFromString(sky.Item1), (Color)ColorConverter.ConvertFromString(sky.Item2), 90), null, new Rect(0, 0, 1080, 1920));
        stage.DrawEllipse(Of(night ? "#E9EDD6" : "#FFF6D8"), null, new Point(760, 620), 92, 92);
        string[] colors = night ? ["#3E5A57", "#2F4846", "#223634", "#172523"] : ["#A9D3BE", "#84BE9C", "#5FA47E", "#3F8463"];
        for (var layer = 0; layer < colors.Length; layer++)
        {
            double Ground(double x) => 960 + layer * 190 + 70 * Math.Sin(x / (170 + layer * 40) + layer * 1.7) + 30 * Math.Sin(x / 71 + layer);
            var hill = new StreamGeometry();
            using (var line = hill.Open())
            {
                line.BeginFigure(new Point(0, 1920), true, true);
                for (var x = 0; x <= 1080; x += 12) line.LineTo(new Point(x, Ground(x)), true, false);
                line.LineTo(new Point(1080, 1920), true, false);
            }
            stage.DrawGeometry(Of(colors[layer]), null, hill);
            for (var tree = 0; tree < 7; tree++)
            {
                var (x, size) = (60 + tree * 160 + layer * 47 % 130, 46 + layer * 16 + tree * 13 % 30);
                var fir = Geometry.Parse(string.Create(CultureInfo.InvariantCulture, $"M{x},{Ground(x) - size * 1.7} l{size * 0.5},{size * 0.7} h{-size * 0.2} l{size * 0.32},{size * 0.7} h{-size * 1.24} l{size * 0.32},{-size * 0.7} h{-size * 0.2} z"));
                stage.DrawGeometry(Of(colors[Math.Min(layer + 1, colors.Length - 1)]), null, fir);
            }
        }
    });

    public static byte[] Save(BitmapEncoder encoder, int width, int height, Action<DrawingContext> draw)
    {
        var visual = new DrawingVisual();
        using (var stage = visual.RenderOpen()) draw(stage);
        var raster = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        raster.Render(visual);
        encoder.Frames.Add(BitmapFrame.Create(raster));
        using var file = new MemoryStream();
        encoder.Save(file);
        return file.ToArray();
    }
}
