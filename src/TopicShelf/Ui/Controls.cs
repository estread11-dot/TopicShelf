using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace TopicShelf.Ui;

/// <summary>Кружок хода загрузки: дуга растёт и медленно вращается, как в Telegram.</summary>
public sealed class Ring : FrameworkElement
{
    public static readonly DependencyProperty FractionProperty = DependencyProperty.Register(nameof(Fraction), typeof(double), typeof(Ring),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty IsUnknownProperty = DependencyProperty.Register(nameof(IsUnknown), typeof(bool), typeof(Ring),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

    private readonly RotateTransform turn = new();

    public Ring()
    {
        RenderTransform = turn;
        RenderTransformOrigin = new Point(0.5, 0.5);
        IsVisibleChanged += (_, _) => turn.BeginAnimation(RotateTransform.AngleProperty,
            IsVisible ? new DoubleAnimation(0, 360, TimeSpan.FromSeconds(2.4)) { RepeatBehavior = RepeatBehavior.Forever } : null);
    }

    /// <summary>От нуля до единицы.</summary>
    public double Fraction
    {
        get => (double)GetValue(FractionProperty);
        set => SetValue(FractionProperty, value);
    }

    /// <summary>Сколько осталось, неизвестно: просто крутимся.</summary>
    public bool IsUnknown
    {
        get => (bool)GetValue(IsUnknownProperty);
        set => SetValue(IsUnknownProperty, value);
    }

    protected override void OnRender(DrawingContext drawing)
    {
        const double thickness = 2.6;
        var radius = Math.Min(ActualWidth, ActualHeight) / 2 - thickness / 2;
        if (radius <= 0) return;
        var pen = new Pen(Brushes.White, thickness) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        var center = new Point(ActualWidth / 2, ActualHeight / 2);
        var share = IsUnknown ? 0.25 : Math.Clamp(Fraction, 0.03, 1);
        if (share >= 0.999)
        {
            drawing.DrawEllipse(null, pen, center, radius, radius);
            return;
        }
        var angle = share * 2 * Math.PI;
        var geometry = new StreamGeometry();
        using (var path = geometry.Open())
        {
            path.BeginFigure(new Point(center.X, center.Y - radius), isFilled: false, isClosed: false);
            path.ArcTo(new Point(center.X + radius * Math.Sin(angle), center.Y - radius * Math.Cos(angle)), new Size(radius, radius), 0, share > 0.5, SweepDirection.Clockwise, isStroked: true, isSmoothJoin: true);
        }
        drawing.DrawGeometry(null, pen, geometry);
    }
}

public sealed class NotConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value is not true;
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => value is not true;
}
