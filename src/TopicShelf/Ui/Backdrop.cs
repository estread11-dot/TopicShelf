using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using TopicShelf.Papers;
using TopicShelf.Storage;

namespace TopicShelf.Ui;

/// <summary>
/// Фон ленты или его маленький образец. Пока художник рисует, видна простая заливка или прежняя картинка,
/// растянутая до нового размера, поэтому ничего не мигает.
/// </summary>
public sealed class Backdrop : FrameworkElement
{
    private readonly record struct Order(PaperView View, int Width, int Height, double Scale);

    public static readonly DependencyProperty PaperProperty = DependencyProperty.Register(nameof(Paper), typeof(PaperView), typeof(Backdrop),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, (item, _) => ((Backdrop)item).Paint().Watch("Фон")));

    private Painted? shown;
    private Painted? leaving;
    private AnimationClock? fade;
    private Order done;
    private bool isPainting;

    public PaperView? Paper
    {
        get => (PaperView?)GetValue(PaperProperty);
        set => SetValue(PaperProperty, value);
    }

    /// <summary>Скругление углов у образцов.</summary>
    public double Corner { get; set; }

    /// <summary>Высота одного листа узора. Ноль — во всю высоту фона.</summary>
    public double PatternHeight { get; set; }

    /// <summary>Подбирать к фону цвет плашек, которые лежат рядом с ним.</summary>
    public bool TintsNotes { get; set; }

    private Order? Wanted
    {
        get
        {
            var scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
            var (width, height) = ((int)Math.Round(ActualWidth * scale), (int)Math.Round(ActualHeight * scale));
            return Paper is { } view && width > 0 && height > 0 ? new Order(view, width, height, scale) : null;
        }
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo change)
    {
        base.OnRenderSizeChanged(change);
        Paint().Watch("Фон");
    }

    protected override void OnDpiChanged(DpiScale before, DpiScale after)
    {
        base.OnDpiChanged(before, after);
        Paint().Watch("Фон");
    }

    /// <summary>Рисует, пока нарисованное не совпадёт с нужным. Промежуточные размеры и цвета пропускаются.</summary>
    private async Task Paint()
    {
        if (isPainting) return;
        isPainting = true;
        try
        {
            while (Wanted is { } order && order != done)
            {
                var painted = await PaperPainter.Paint(order.View, order.Width, order.Height, order.Scale, (int)Math.Round(PatternHeight * order.Scale));
                // Новый фон проявляется плавно. При смене размера или насыщенности картинка просто обновляется.
                if (shown is null || !order.View.Paper.Is(done.View.Paper) || order.View.File != done.View.File) StartFade();
                (shown, done) = (painted, order);
                if (TintsNotes) Tint(painted.Tone);
                InvalidateVisual();
            }
        }
        finally
        {
            isPainting = false;
        }
    }

    private void StartFade()
    {
        leaving = shown;
        fade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220)).CreateClock();
        var mine = fade;
        fade.Completed += (_, _) =>
        {
            if (fade != mine) return;
            (fade, leaving) = (null, null);
            InvalidateVisual();
        };
    }

    protected override void OnRender(DrawingContext drawing)
    {
        var place = new Rect(RenderSize);
        if (Corner > 0) drawing.PushClip(new RectangleGeometry(place, Corner, Corner));
        if (leaving is not null) drawing.DrawImage(leaving.Picture, place);
        else if ((shown is null || fade is not null) && Paper is { } view) drawing.DrawRectangle(Plain(view.Paper), null, place);
        if (shown is not null)
        {
            if (fade is not null) drawing.PushOpacity(1, fade);
            drawing.DrawImage(shown.Picture, place);
            if (fade is not null) drawing.Pop();
        }
        if (Corner > 0) drawing.Pop();
    }

    /// <summary>Заливка без узора: её видно первые доли секунды.</summary>
    private static LinearGradientBrush Plain(Paper paper)
    {
        var colors = paper.Palette.Select(color => Color.FromRgb((byte)(color >> 16), (byte)(color >> 8), (byte)color)).ToList();
        if (colors.Count == 0) colors.Add(paper.IsDark ? Color.FromRgb(0x20, 0x24, 0x27) : Color.FromRgb(0xE4, 0xE9, 0xEC));
        return new LinearGradientBrush([.. colors.Select((color, i) => new GradientStop(color, colors.Count == 1 ? 0 : (double)i / (colors.Count - 1)))], new Point(0, 0), new Point(1, 1));
    }

    /// <summary>Плашка с датой того же оттенка, что и фон, только темнее: белые буквы на ней видны на любых обоях.</summary>
    private void Tint(Color tone)
    {
        if (Parent is not FrameworkElement place) return;
        var (red, green, blue) = (tone.R / 255.0, tone.G / 255.0, tone.B / 255.0);
        var (most, least) = (Math.Max(red, Math.Max(green, blue)), Math.Min(red, Math.Min(green, blue)));
        var light = (most + least) / 2;
        var saturation = most - least < 0.01 ? 0 : (most - least) / (1 - Math.Abs(2 * light - 1));
        var target = Math.Clamp(light * 0.48, 0.07, 0.40);
        // Растягиваем разброс цветов до нужной насыщенности, а потом опускаем до нужной яркости.
        var spread = saturation < 0.01 ? 0 : Math.Clamp(saturation, 0.1, 0.36) * (1 - Math.Abs(2 * target - 1)) / (most - least);
        byte Shade(double part) => (byte)Math.Round(255 * Math.Clamp(target + (part - light) * spread, 0, 1));
        foreach (var (name, opacity) in new[] { ("Service", 0.55), ("ServiceOver", 0.68), ("ServicePressed", 0.8) })
        {
            var brush = new SolidColorBrush(Color.FromArgb((byte)(255 * opacity), Shade(red), Shade(green), Shade(blue)));
            brush.Freeze();
            place.Resources[name] = brush;
        }
    }
}
