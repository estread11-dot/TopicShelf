using System.Collections;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;

namespace TopicShelf.Ui;

/// <summary>Дополнительные свойства для кнопок и полей: значок, подпись, подсказка.</summary>
public static class Look
{
    public static readonly DependencyProperty GlyphProperty = Make("Glyph", "");
    public static readonly DependencyProperty GlyphSizeProperty = Make("GlyphSize", 16.0);
    public static readonly DependencyProperty BadgeProperty = Make("Badge", "");
    public static readonly DependencyProperty LabelProperty = Make("Label", "");
    public static readonly DependencyProperty HintProperty = Make("Hint", "");
    public static readonly DependencyProperty RadiusProperty = Make("Radius", new CornerRadius(12));
    public static readonly DependencyProperty HoverProperty = Make<Brush?>("Hover", null);
    public static readonly DependencyProperty PressedProperty = Make<Brush?>("Pressed", null);
    public static readonly DependencyProperty IsBlankProperty = Make("IsBlank", true);

    public static readonly DependencyProperty WatchBlankProperty =
        DependencyProperty.RegisterAttached("WatchBlank", typeof(bool), typeof(Look), new PropertyMetadata(false, OnWatchBlank));

    public static string GetGlyph(DependencyObject item) => (string)item.GetValue(GlyphProperty);
    public static void SetGlyph(DependencyObject item, string value) => item.SetValue(GlyphProperty, value);
    public static double GetGlyphSize(DependencyObject item) => (double)item.GetValue(GlyphSizeProperty);
    public static void SetGlyphSize(DependencyObject item, double value) => item.SetValue(GlyphSizeProperty, value);
    public static string GetBadge(DependencyObject item) => (string)item.GetValue(BadgeProperty);
    public static void SetBadge(DependencyObject item, string value) => item.SetValue(BadgeProperty, value);
    public static string GetLabel(DependencyObject item) => (string)item.GetValue(LabelProperty);
    public static void SetLabel(DependencyObject item, string value) => item.SetValue(LabelProperty, value);
    public static string GetHint(DependencyObject item) => (string)item.GetValue(HintProperty);
    public static void SetHint(DependencyObject item, string value) => item.SetValue(HintProperty, value);
    public static CornerRadius GetRadius(DependencyObject item) => (CornerRadius)item.GetValue(RadiusProperty);
    public static void SetRadius(DependencyObject item, CornerRadius value) => item.SetValue(RadiusProperty, value);
    public static Brush? GetHover(DependencyObject item) => (Brush?)item.GetValue(HoverProperty);
    public static void SetHover(DependencyObject item, Brush? value) => item.SetValue(HoverProperty, value);
    public static Brush? GetPressed(DependencyObject item) => (Brush?)item.GetValue(PressedProperty);
    public static void SetPressed(DependencyObject item, Brush? value) => item.SetValue(PressedProperty, value);
    public static bool GetIsBlank(DependencyObject item) => (bool)item.GetValue(IsBlankProperty);
    public static void SetIsBlank(DependencyObject item, bool value) => item.SetValue(IsBlankProperty, value);
    public static bool GetWatchBlank(DependencyObject item) => (bool)item.GetValue(WatchBlankProperty);
    public static void SetWatchBlank(DependencyObject item, bool value) => item.SetValue(WatchBlankProperty, value);

    private static DependencyProperty Make<T>(string name, T initial) =>
        DependencyProperty.RegisterAttached(name, typeof(T), typeof(Look), new PropertyMetadata(initial));

    private static void OnWatchBlank(DependencyObject item, DependencyPropertyChangedEventArgs change)
    {
        switch (item)
        {
            case TextBox text:
                text.TextChanged += (_, _) => SetIsBlank(text, text.Text.Length == 0);
                SetIsBlank(text, text.Text.Length == 0);
                break;
            case PasswordBox secret:
                secret.PasswordChanged += (_, _) => SetIsBlank(secret, secret.SecurePassword.Length == 0);
                break;
        }
    }
}

/// <summary>Показывает элемент, когда значение «есть»: правда, непустая строка, непустой список, не null.</summary>
public sealed class VisibleWhen : IValueConverter
{
    public bool Invert { get; set; }

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var present = parameter is not null ? string.Equals(value?.ToString(), parameter.ToString(), StringComparison.Ordinal) : value switch
        {
            null => false,
            bool flag => flag,
            string text => text.Length > 0,
            int number => number != 0,
            ICollection items => items.Count > 0,
            _ => true,
        };
        return present != Invert ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>Связывает вариант выбора с переключателем: параметр — это вариант.</summary>
public sealed class Equal : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => Equals(value, parameter);

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => value is true ? parameter : Binding.DoNothing;
}
