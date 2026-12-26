using System.IO.Compression;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using TopicShelf.Fakes;
using TopicShelf.Papers;

namespace TopicShelf.Tests;

/// <summary>Чтение узоров Telegram и рисование фона.</summary>
public sealed class PapersTests : IDisposable
{
    private readonly TempFolder temp = new();

    public void Dispose() => temp.Dispose();

    private static string Svg(string inside, string head = "viewBox=\"0 0 100 100\"") => $"<svg xmlns=\"http://www.w3.org/2000/svg\" {head}>{inside}</svg>";

    /// <summary>Рисует узор 100 на 100 на ровном сером фоне и отвечает, какая точка потемнела.</summary>
    private async Task<Func<int, int, bool>> Marks(string inside)
    {
        File.WriteAllBytes(temp["узор"], FakePapers.Pack(Svg(inside)));
        var picture = await Pixels(new Paper { Id = "a", Kind = PaperKind.Pattern, Colors = "808080", Intensity = 100 }, 100, 100, temp["узор"]);
        return (x, y) => (picture[y * 100 + x] & 255) < 0x60;
    }

    private static async Task<int[]> Pixels(Paper paper, int width, int height, string? file = null)
    {
        var painted = await PaperPainter.Paint(new PaperView(paper, file), width, height);
        return PixelsOf(painted.Picture);
    }

    private static int[] PixelsOf(BitmapSource picture)
    {
        var pixels = new int[picture.PixelWidth * picture.PixelHeight];
        picture.CopyPixels(pixels, picture.PixelWidth * 4, 0);
        return pixels;
    }

    private static void Near(int expected, int actual, int tolerance = 2)
    {
        for (var shift = 0; shift <= 16; shift += 8)
            Assert.True(Math.Abs((expected >> shift & 255) - (actual >> shift & 255)) <= tolerance, $"ожидался цвет {expected & 0xFFFFFF:x6}, а вышел {actual & 0xFFFFFF:x6}");
    }

    [Theory]
    [InlineData("<rect x='10' y='10' width='20' height='20'/>")]
    [InlineData("<circle cx='20' cy='20' r='10'/>")]
    [InlineData("<ellipse cx='20' cy='20' rx='10' ry='8'/>")]
    [InlineData("<polygon points='10,10 30,10 30,30 10,30'/>")]
    [InlineData("<polyline points='10,20 30,20' style='fill:none;stroke:#000;stroke-width:6'/>")]
    [InlineData("<line x1='10' y1='20' x2='30' y2='20' stroke='black' stroke-width='6'/>")]
    [InlineData("<path d='M10 10h20v20H10z'/>")]
    [InlineData("<path d='m10,10l20,0,0,20-20,0z'/>")]
    [InlineData("<g transform='translate(10 10)'><g transform='scale(2)'><rect width='10' height='10'/></g></g>")]
    [InlineData("<g transform='translate(20,20) rotate(45)'><rect x='-8' y='-8' width='16' height='16'/></g>")]
    [InlineData("<g transform='matrix(1 0 0 1 10 10)'><rect width='20' height='20'/></g>")]
    [InlineData("<style>.a{fill:none;stroke:#000;stroke-width:8}</style><path class='a' d='M10 20H30'/>")]
    [InlineData("<g fill='none' stroke='rgb(0,0,0)' stroke-width='8'><path d='M10 20H30'/></g>")]
    public async Task Every_shape_of_a_pattern_is_drawn(string shape)
    {
        var marked = await Marks(shape.Replace('\'', '"'));
        Assert.True(marked(20, 20));
        Assert.False(marked(70, 70));
        Assert.False(marked(20, 60));
    }

    [Theory]
    [InlineData("<path fill-rule='evenodd' d='M0 0H40V40H0zM10 10H30V30H10z'/>")]
    [InlineData("<rect width='40' height='40' fill='none'/>")]
    [InlineData("<rect width='40' height='40' display='none'/>")]
    [InlineData("<rect width='40' height='40' opacity='0'/>")]
    [InlineData("<rect width='40' height='40'/><rect x='10' y='10' width='20' height='20' fill='#fff'/>")]
    [InlineData("<defs><rect width='40' height='40'/></defs>")]
    public async Task Holes_and_invisible_parts_stay_empty(string shape) => Assert.False((await Marks(shape.Replace('\'', '"')))(20, 20));

    [Fact]
    public void A_page_may_start_anywhere_and_may_be_given_by_its_size()
    {
        Assert.Equal(new System.Windows.Rect(-50, -20, 200, 300), Tgv.Read(FakePapers.Pack(Svg("<rect/>", "viewBox=\"-50 -20 200 300\"")))!.Page);
        Assert.Equal(new System.Windows.Rect(0, 0, 144, 296), Tgv.Read(FakePapers.Pack(Svg("<rect/>", "width=\"144px\" height=\"296\"")))!.Page);
    }

    [Fact]
    public void Broken_and_hostile_files_are_refused()
    {
        Assert.Null(Tgv.Read([1, 2, 3]));
        Assert.Null(Tgv.Read(FakePapers.Pack("это не рисунок")));
        Assert.Null(Tgv.Read(FakePapers.Pack(Svg("<rect/>", ""))));
        Assert.Null(Tgv.Read(FakePapers.Pack(Svg("<path d=\"M0 0 абв\"/>"))));
        Assert.Null(Tgv.Read(FakePapers.Pack("<!DOCTYPE svg [<!ENTITY a SYSTEM \"file:///c:/windows/win.ini\">]><svg viewBox=\"0 0 9 9\"><desc>&a;</desc></svg>")));

        using var bomb = new MemoryStream();
        using (var zip = new GZipStream(bomb, CompressionLevel.SmallestSize, leaveOpen: true))
            for (var i = 0; i < 40; i++) zip.Write(Encoding.ASCII.GetBytes(new string(' ', 1 << 20)));
        Assert.Null(Tgv.Read(bomb.ToArray()));
    }

    [Fact]
    public async Task One_and_two_colors_are_filled_the_way_telegram_describes()
    {
        Assert.All(await Pixels(new Paper { Id = "a", Kind = PaperKind.Fill, Colors = "336699" }, 40, 30), pixel => Near(0x336699, pixel, 1));

        // Поворот по часовой стрелке: первый цвет сверху, потом справа, снизу и слева.
        foreach (var (angle, first) in new[] { (0, (50, 0)), (90, (99, 50)), (180, (50, 99)), (270, (0, 50)), (45, (99, 0)), (135, (99, 99)), (225, (0, 99)), (315, (0, 0)) })
        {
            var pixels = await Pixels(new Paper { Id = "a", Kind = PaperKind.Fill, Colors = "ff0000~00ff00", Angle = angle }, 100, 100);
            Near(0xFF0000, pixels[first.Item2 * 100 + first.Item1], 6);
            Near(0x00FF00, pixels[(99 - first.Item2) * 100 + 99 - first.Item1], 6);
        }
    }

    [Fact]
    public async Task Four_colors_flow_into_each_other_from_their_places()
    {
        var pixels = await Pixels(new Paper { Id = "a", Kind = PaperKind.Fill, Colors = "ff0000~00ff00~0000ff~ffff00" }, 100, 100);
        int At(double x, double y) => pixels[(int)(y * 100) * 100 + (int)(x * 100)];
        Assert.True((At(0.95, 0.03) >> 16 & 255) > 200, "справа вверху первый цвет");
        Assert.True((At(0.15, 0.15) >> 8 & 255) > 180, "слева вверху второй");
        Assert.True((At(0.05, 0.97) & 255) > 200, "слева внизу третий");
        Assert.True((At(0.95, 0.95) >> 16 & 255) > 180 && (At(0.95, 0.95) >> 8 & 255) > 180, "справа внизу четвёртый");
    }

    [Fact]
    public async Task Lines_get_darker_lighter_or_glow_as_strongly_as_asked()
    {
        File.WriteAllBytes(temp["узор"], FakePapers.Pack(Svg("<rect width=\"50\" height=\"100\"/>")));
        async Task<(int Line, int Gap)> Draw(Ink ink, int intensity)
        {
            var pixels = await Pixels(new Paper { Id = "a", Kind = PaperKind.Pattern, Colors = "80c040", Ink = ink, Intensity = intensity }, 100, 100, temp["узор"]);
            return (pixels[20 * 100 + 20], pixels[20 * 100 + 80]);
        }

        var dark = await Draw(Ink.Darker, 100);
        Near(0x409010, dark.Line);
        Near(0x80C040, dark.Gap);
        Near(0x60A828, (await Draw(Ink.Darker, 50)).Line);
        Near(0x80C040, (await Draw(Ink.Darker, 0)).Line);
        Near(0xFFFFFF, (await Draw(Ink.Lighter, 100)).Line);
        var glow = await Draw(Ink.Glow, 50);
        Near(0x406020, glow.Line);
        Near(0x000000, glow.Gap);
    }

    [Fact]
    public async Task Sheets_of_a_pattern_go_side_by_side_from_the_middle()
    {
        // Лист вдвое уже ленты: одна метка посередине листа встречается на каждом из них.
        File.WriteAllBytes(temp["узор"], FakePapers.Pack(Svg("<rect x=\"20\" y=\"40\" width=\"10\" height=\"20\"/>", "viewBox=\"0 0 50 100\"")));
        var pixels = await Pixels(new Paper { Id = "a", Kind = PaperKind.Pattern, Colors = "808080", Intensity = 100 }, 150, 100, temp["узор"]);
        bool Marked(int x) => (pixels[50 * 150 + x] & 255) < 0x60;
        Assert.True(Marked(25) && Marked(75) && Marked(125));
        Assert.False(Marked(50) || Marked(100) || Marked(5));
    }

    [Fact]
    public async Task Own_background_has_the_sky_and_the_drawings()
    {
        var pixels = await Pixels(Paper.OwnLight, 600, 600);
        Near(0xA9D6F0, pixels[0], 3);
        Near(0xC8E6E2, pixels[^1], 3);
        var plain = await Pixels(Paper.OwnLight with { Intensity = 0 }, 600, 600);
        var drawn = pixels.Zip(plain).Count(pair => (pair.First >> 16 & 255) - (pair.Second >> 16 & 255) > 12);
        Assert.InRange(drawn, 600 * 600 / 100, 600 * 600 / 8);
        Assert.NotEqual(PixelsOf((await PaperPainter.Paint(new PaperView(Paper.OwnDark), 60, 60)).Picture)[0], pixels[0]);
    }

    private string Picture(string name, int width, int height, Action<DrawingContext> draw)
    {
        File.WriteAllBytes(temp[name], FakePapers.OnStage(() => FakePapers.Save(new PngBitmapEncoder(), width, height, draw)));
        return temp[name];
    }

    [Fact]
    public async Task A_picture_covers_the_whole_feed_and_is_cut_evenly()
    {
        // Полосы по краям длинной картинки обязаны уйти за края ленты.
        var file = Picture("полосы.png", 300, 100, stage =>
        {
            stage.DrawRectangle(Brushes.Red, null, new(0, 0, 300, 100));
            stage.DrawRectangle(Brushes.White, null, new(100, 0, 100, 100));
        });
        var pixels = await Pixels(new Paper { Id = "a", Kind = PaperKind.Image }, 80, 80, file);
        Near(0xFFFFFF, pixels[40 * 80 + 40]);
        Near(0xFFFFFF, pixels[40 * 80 + 4]);
        Near(0xFFFFFF, pixels[40 * 80 + 75]);
    }

    [Fact]
    public async Task Blurring_mixes_neighbours_and_keeps_the_rest()
    {
        var file = Picture("край.png", 400, 400, stage =>
        {
            stage.DrawRectangle(Brushes.Black, null, new(0, 0, 400, 400));
            stage.DrawRectangle(Brushes.White, null, new(200, 0, 200, 400));
        });
        var sharp = await Pixels(new Paper { Id = "a", Kind = PaperKind.Image }, 400, 400, file);
        var soft = await Pixels(new Paper { Id = "a", Kind = PaperKind.Image, Blur = true }, 400, 400, file);
        Near(0x000000, sharp[200 * 400 + 194]);
        Assert.InRange(soft[200 * 400 + 200] & 255, 100, 160);
        Near(0x000000, soft[200 * 400 + 100]);
        Near(0xFFFFFF, soft[200 * 400 + 300]);
    }

    [Fact]
    public async Task A_spoiled_file_never_leaves_the_feed_empty()
    {
        File.WriteAllText(temp["мусор"], "не картинка");
        Assert.Equal(await Pixels(Paper.OwnLight, 50, 50), await Pixels(new Paper { Id = "a", Kind = PaperKind.Image }, 50, 50, temp["мусор"]));
        Assert.Equal(await Pixels(Paper.OwnDark, 50, 50), await Pixels(new Paper { Id = "a", Kind = PaperKind.Image, IsDark = true }, 50, 50, temp["нет такого"]));
        Assert.All(await Pixels(new Paper { Id = "a", Kind = PaperKind.Pattern, Colors = "336699" }, 20, 20, temp["мусор"]), pixel => Near(0x336699, pixel, 1));
        Assert.False(await PaperPainter.CanRead(new PaperView(new Paper { Id = "a", Kind = PaperKind.Pattern }, temp["мусор"])));
        Assert.False(await PaperPainter.CanRead(new PaperView(new Paper { Id = "a", Kind = PaperKind.Image }, temp["мусор"])));

        // Тот же файл скачали заново, теперь целым.
        File.WriteAllBytes(temp["мусор"], FakePapers.Pack(Svg("<rect width=\"9\" height=\"9\"/>")));
        Assert.True(await PaperPainter.CanRead(new PaperView(new Paper { Id = "a", Kind = PaperKind.Pattern }, temp["мусор"])));
    }

    [Fact]
    public async Task The_average_color_is_known()
    {
        var tone = (await PaperPainter.Paint(new PaperView(new Paper { Id = "a", Kind = PaperKind.Fill, Colors = "336699" }), 64, 64)).Tone;
        Near(0x336699, tone.R << 16 | tone.G << 8 | tone.B, 1);
    }

    [Theory]
    [InlineData("", 0)]
    [InlineData("dbddbb~6ba587~d5d88d~88b884", 4)]
    [InlineData("ffffff", 1)]
    [InlineData("не цвет~112233", 1)]
    public void Colors_are_kept_the_way_telegram_links_write_them(string colors, int count) => Assert.Equal(count, new Paper { Id = "a", Colors = colors }.Palette.Count);

    [Fact]
    public void Tuning_does_not_make_it_another_background()
    {
        var paper = new Paper { Id = "a", Kind = PaperKind.Pattern, Colors = "112233" };
        Assert.True(paper.Is(paper with { Intensity = 10 }));
        Assert.True(paper.Is(paper with { Blur = true }));
        Assert.False(paper.Is(paper with { Colors = "332211" }));
        Assert.False(paper.Is(paper with { Id = "b" }));
        Assert.Equal("0a0b0c~ffffff", Paper.ColorsOf(0x0A0B0C, 0xFFFFFF));
    }
}
