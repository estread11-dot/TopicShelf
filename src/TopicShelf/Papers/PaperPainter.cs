using System.Numerics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using TopicShelf.Storage;

namespace TopicShelf.Papers;

/// <summary>Нарисованный фон и его средний цвет: к нему подбираются плашки с датой.</summary>
public sealed record Painted(BitmapSource Picture, Color Tone);

/// <summary>
/// Рисует фон готовой картинкой точно под размер ленты. Работает в своём потоке, поэтому окно не замирает,
/// а при прокрутке рисовать уже нечего.
/// </summary>
public static class PaperPainter
{
    /// <summary>Сторона плитки собственного узора. Если размер листа задан, она вдвое меньше его.</summary>
    private const double OwnTile = 300;

    /// <summary>Перелив считается в узлах редкой сетки, между ними цвет меняется плавно.</summary>
    private const int Cells = 48;

    /// <summary>Где на листе лежат цвета свободного перелива. Как в Telegram, чтобы обои выглядели привычно.</summary>
    private static readonly Vector2[] Spots = [new(0.80f, 0.10f), new(0.35f, 0.25f), new(0.20f, 0.90f), new(0.65f, 0.75f)];

    /// <summary>Лёгкая рябь меньше одного оттенка: без неё на плавном переливе видны полосы.</summary>
    private const int NoiseSide = 64;
    private static readonly float[] Noise = [.. Enumerable.Range(0, NoiseSide * NoiseSide).Select(i => Part(52.9829189f * Part(0.06711056f * (i % NoiseSide) + 0.00583715f * (i / NoiseSide))))];

    private static readonly Lazy<Dispatcher> Studio = new(Open);

    // С этими запасами работает только поток художника.
    private static (string File, PatternDrawing Pattern)? lastPattern;
    private static (string File, bool Blur, BitmapSource Photo)? lastPhoto;
    private static (PatternDrawing Pattern, int Width, int Height, float[] Ink)? lastTile;
    private static PatternDrawing? doodles;

    /// <param name="view">Что рисовать.</param>
    /// <param name="width">Ширина в точках экрана.</param>
    /// <param name="height">Высота в точках экрана.</param>
    /// <param name="scale">Масштаб экрана: 1 или 1,5 и так далее.</param>
    /// <param name="patternHeight">Высота одного листа узора в точках экрана. Ноль — во всю высоту, как в Telegram.</param>
    public static Task<Painted> Paint(PaperView view, int width, int height, double scale = 1, int patternHeight = 0) =>
        Studio.Value.InvokeAsync(() => PaintNow(view, width, height, scale, patternHeight)).Task;

    /// <summary>Читается ли файл с рисунком. Проверяется до того, как программа ему доверится.</summary>
    public static Task<bool> CanRead(PaperView view) =>
        Studio.Value.InvokeAsync(() => view.Paper.Kind == PaperKind.Image ? PhotoFrom(view.File!, blur: false) is not null : PatternFrom(view.File!) is not null).Task;

    private static Dispatcher Open()
    {
        var ready = new TaskCompletionSource<Dispatcher>();
        var studio = new Thread(() =>
        {
            ready.SetResult(Dispatcher.CurrentDispatcher);
            Dispatcher.Run();
        }) { IsBackground = true, Name = "papers" };
        studio.SetApartmentState(ApartmentState.STA);
        studio.Start();
        return ready.Task.Result;
    }

    private static Painted PaintNow(PaperView view, int width, int height, double scale, int patternHeight)
    {
        var pixels = view.Paper.Kind == PaperKind.Image ? Photo(view, width, height) : null;
        // Картинку могли испортить или стереть. Пустой ленты быть не должно.
        if (view.Paper.Kind == PaperKind.Image && pixels is null) view = new PaperView(Paper.Own(view.Paper.IsDark));
        pixels ??= Drawn(view, width, height, scale, patternHeight);
        var picture = BitmapSource.Create(width, height, 96 * scale, 96 * scale, PixelFormats.Bgr32, null, pixels, width * 4);
        picture.Freeze();
        return new Painted(picture, ToneOf(pixels));
    }

    private static int[] Drawn(PaperView view, int width, int height, double scale, int patternHeight)
    {
        var paper = view.Paper;
        var fill = Fill(paper);
        var own = paper.Kind == PaperKind.Own;
        var pattern = own ? doodles ??= Doodles() : paper.Kind == PaperKind.Pattern && view.File is { } file ? PatternFrom(file) : null;
        var (tileWidth, tileHeight) = (0, 0);
        float[]? ink = null;
        if (pattern is not null)
        {
            tileHeight = Math.Max(1, own ? patternHeight > 0 ? patternHeight / 2 : (int)Math.Round(OwnTile * scale) : patternHeight > 0 ? patternHeight : height);
            tileWidth = Math.Max(1, (int)Math.Round(tileHeight * pattern.Page.Width / pattern.Page.Height));
            ink = Tile(pattern, tileWidth, tileHeight);
        }
        // Свой узор начинается от угла, а листы Telegram расходятся от середины.
        var shift = own || tileWidth == 0 ? 0 : tileWidth - Mod((width - tileWidth) / 2, tileWidth);
        var strength = Math.Clamp(paper.Intensity, 0, 100) / 100f;
        var pixels = new int[width * height];
        Parallel.For(0, height, y =>
        {
            Span<Vector3> nodes = stackalloc Vector3[Cells + 1];
            var down = (y + 0.5f) / height * Cells;
            var above = Math.Min((int)down, Cells - 1);
            for (var i = 0; i <= Cells; i++) nodes[i] = Vector3.Lerp(fill[above * (Cells + 1) + i], fill[(above + 1) * (Cells + 1) + i], down - above);

            var line = pixels.AsSpan(y * width, width);
            var row = tileHeight == 0 ? 0 : y % tileHeight * tileWidth;
            var noise = y % NoiseSide * NoiseSide;
            for (var x = 0; x < width; x++)
            {
                var right = (x + 0.5f) / width * Cells;
                var before = Math.Min((int)right, Cells - 1);
                var color = Vector3.Lerp(nodes[before], nodes[before + 1], right - before);
                if (ink is not null)
                {
                    var touch = ink[row + (x + shift) % tileWidth] * strength;
                    color = paper.Ink switch
                    {
                        Ink.Darker => color - color * (Vector3.One - color) * touch,
                        Ink.Lighter => color + (Vector3.One - color) * touch,
                        _ => color * touch,
                    };
                }
                line[x] = Pack(color * 255 + new Vector3(Noise[noise + x % NoiseSide]));
            }
        });
        return pixels;
    }

    private static Vector3[] Fill(Paper paper)
    {
        var colors = paper.Palette.Select(color => new Vector3(color >> 16 & 255, color >> 8 & 255, color & 255) / 255).ToArray();
        if (colors.Length == 0) colors = [paper.IsDark ? new Vector3(0.12f) : Vector3.One];
        var fill = new Vector3[(Cells + 1) * (Cells + 1)];
        for (var y = 0; y <= Cells; y++)
            for (var x = 0; x <= Cells; x++)
            {
                var point = new Vector2(x, y) / Cells;
                fill[y * (Cells + 1) + x] = paper.Kind != PaperKind.Own && colors.Length > 2 ? Free(colors, point) : Straight(colors, point, paper.Angle);
            }
        return fill;
    }

    /// <summary>Переход вдоль прямой: сверху вниз и дальше по часовой стрелке через каждые 45 градусов.</summary>
    private static Vector3 Straight(Vector3[] colors, Vector2 point, int angle)
    {
        var (x, y) = (point.X, point.Y);
        var way = (Mod(angle, 360) / 45) switch
        {
            0 => y,
            1 => (1 - x + y) / 2,
            2 => 1 - x,
            3 => (2 - x - y) / 2,
            4 => 1 - y,
            5 => (1 + x - y) / 2,
            6 => x,
            _ => (x + y) / 2,
        } * (colors.Length - 1);
        var index = Math.Clamp((int)way, 0, Math.Max(0, colors.Length - 2));
        return colors.Length == 1 ? colors[0] : Vector3.Lerp(colors[index], colors[index + 1], way - index);
    }

    /// <summary>Свободный перелив: каждый цвет тем заметнее, чем ближе точка к его месту. К краям всё слегка закручено.</summary>
    private static Vector3 Free(Vector3[] colors, Vector2 point)
    {
        var middle = new Vector2(0.5f);
        var turn = Matrix3x2.CreateRotation(0.784f * Vector2.DistanceSquared(point, middle), middle);
        point = Vector2.Clamp(Vector2.Transform(point, turn), Vector2.Zero, Vector2.One);
        var (sum, weights) = (Vector3.Zero, 0f);
        for (var i = 0; i < Math.Min(colors.Length, Spots.Length); i++)
        {
            var weight = MathF.Pow(Math.Max(0, 0.9f - Vector2.Distance(point, Spots[i])), 4) + 1e-6f;
            sum += colors[i] * weight;
            weights += weight;
        }
        return sum / weights;
    }

    /// <summary>Лист узора: насколько плотно закрашена каждая точка, от нуля до единицы.</summary>
    private static float[] Tile(PatternDrawing pattern, int width, int height)
    {
        if (lastTile is { } known && known.Pattern == pattern && known.Width == width && known.Height == height) return known.Ink;
        var visual = new DrawingVisual();
        RenderOptions.SetBitmapScalingMode(visual, BitmapScalingMode.HighQuality);
        using (var drawing = visual.RenderOpen())
        {
            drawing.PushTransform(new MatrixTransform(width / pattern.Page.Width, 0, 0, height / pattern.Page.Height,
                -pattern.Page.X * width / pattern.Page.Width, -pattern.Page.Y * height / pattern.Page.Height));
            drawing.DrawDrawing(pattern.Drawing);
        }
        var raster = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        raster.Render(visual);
        var pixels = new int[width * height];
        raster.CopyPixels(pixels, width * 4, 0);
        // Узор рисуют чёрным. Чем светлее точка, тем слабее линия, а белое — это просвет.
        var ink = Array.ConvertAll(pixels, pixel =>
            Math.Clamp(((pixel >>> 24) - 0.299f * (pixel >> 16 & 255) - 0.587f * (pixel >> 8 & 255) - 0.114f * (pixel & 255)) / 255, 0, 1));
        lastTile = (pattern, width, height, ink);
        return ink;
    }

    private static PatternDrawing Doodles()
    {
        var figures = (Geometry)((ResourceDictionary)Application.LoadComponent(new Uri("/TopicShelf;component/Papers/Doodles.xaml", UriKind.Relative)))["Doodles"];
        var pen = new Pen(Brushes.Black, 1.7) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
        return new PatternDrawing(new GeometryDrawing(null, pen, figures), new Rect(0, 0, OwnTile, OwnTile));
    }

    private static PatternDrawing? PatternFrom(string file)
    {
        if (lastPattern is { } known && known.File == file) return known.Pattern;
        PatternDrawing? pattern = null;
        if (Read(file) is { } data)
        {
            if (Tgv.IsPacked(data)) pattern = Tgv.Read(data);
            else if (Decode(data) is { } picture)
            {
                var page = new Rect(0, 0, picture.PixelWidth, picture.PixelHeight);
                pattern = new PatternDrawing(new ImageDrawing(picture, page), page);
            }
        }
        // Неудачу не запоминаем: файл могут скачать заново.
        if (pattern is not null) lastPattern = (file, pattern);
        return pattern;
    }

    private static int[]? Photo(PaperView view, int width, int height)
    {
        if (view.File is null || PhotoFrom(view.File, view.Paper.Blur) is not { } photo) return null;
        // Картинка закрывает всю ленту, лишнее по краям обрезается поровну.
        var cover = Math.Max((width + 0.5) / photo.PixelWidth, (height + 0.5) / photo.PixelHeight);
        var scaled = new TransformedBitmap(photo, new ScaleTransform(cover, cover));
        var pixels = new int[width * height];
        var part = new Int32Rect((scaled.PixelWidth - width) / 2, (scaled.PixelHeight - height) / 2, width, height);
        scaled.CopyPixels(part, pixels, width * 4, 0);
        return pixels;
    }

    private static BitmapSource? PhotoFrom(string file, bool blur)
    {
        if (lastPhoto is { } known && known.File == file && known.Blur == blur) return known.Photo;
        var photo = Read(file) is { } data ? Decode(data) : null;
        if (photo is null) return null;
        photo = new FormatConvertedBitmap(photo, PixelFormats.Bgr32, null, 0);
        if (blur) photo = Blurred(photo);
        photo.Freeze();
        lastPhoto = (file, blur, photo);
        return photo;
    }

    /// <summary>Размытие по описанию Telegram: картинка уменьшается до 450 точек, каждая точка усредняется с соседними на 12 в каждую сторону.</summary>
    private static BitmapSource Blurred(BitmapSource photo)
    {
        const int side = 450, reach = 12;
        var shrink = Math.Min(1.0, (double)side / Math.Max(photo.PixelWidth, photo.PixelHeight));
        var small = new TransformedBitmap(photo, new ScaleTransform(shrink, shrink));
        var (width, height) = (small.PixelWidth, small.PixelHeight);
        var pixels = new int[width * height];
        small.CopyPixels(pixels, width * 4, 0);
        var source = Array.ConvertAll(pixels, pixel => new Vector3(pixel >> 16 & 255, pixel >> 8 & 255, pixel & 255));
        var across = new Vector3[source.Length];
        for (var y = 0; y < height; y++) Average(source, across, y * width, 1, width);
        for (var x = 0; x < width; x++) Average(across, source, x, width, height);
        return BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgr32, null, Array.ConvertAll(source, color => Pack(color + new Vector3(0.5f))), width * 4);

        static void Average(Vector3[] from, Vector3[] to, int start, int step, int count)
        {
            Vector3 At(int i) => from[start + Math.Clamp(i, 0, count - 1) * step];
            var sum = Vector3.Zero;
            for (var i = -reach; i <= reach; i++) sum += At(i);
            for (var i = 0; i < count; i++)
            {
                to[start + i * step] = sum / (2 * reach + 1);
                sum += At(i + reach + 1) - At(i - reach);
            }
        }
    }

    private static byte[]? Read(string file)
    {
        try
        {
            return File.ReadAllBytes(file);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            ErrorLog.Write("Фон", e);
            return null;
        }
    }

    private static BitmapSource? Decode(byte[] data)
    {
        try
        {
            return BitmapDecoder.Create(new MemoryStream(data), BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad).Frames[0];
        }
        catch (Exception e) when (e is NotSupportedException or FileFormatException or System.Runtime.InteropServices.COMException or ArgumentException or OverflowException or IOException)
        {
            return null;
        }
    }

    private static Color ToneOf(int[] pixels)
    {
        const int step = 97;
        var (red, green, blue, count) = (0L, 0L, 0L, 0);
        for (var i = 0; i < pixels.Length; i += step, count++)
        {
            red += pixels[i] >> 16 & 255;
            green += pixels[i] >> 8 & 255;
            blue += pixels[i] & 255;
        }
        return Color.FromRgb((byte)(red / count), (byte)(green / count), (byte)(blue / count));
    }

    private static int Pack(Vector3 color)
    {
        color = Vector3.Clamp(color, Vector3.Zero, new Vector3(255));
        return (int)color.X << 16 | (int)color.Y << 8 | (int)color.Z;
    }

    private static int Mod(int value, int by) => (value % by + by) % by;

    private static float Part(float value) => value - MathF.Floor(value);
}
