using System.Windows.Media;

namespace TopicShelf.Ui;

/// <summary>Значки по виду файла и цвета кружков.</summary>
public static class Glyphs
{
    /// <summary>Цвета кружков групп. Цвет закреплён за группой, как в Telegram.</summary>
    private static readonly (string From, string To)[] Circles =
        [("#FF9A7A", "#F4645C"), ("#FFC56E", "#F59A45"), ("#9BDB7C", "#4FBF67"), ("#5FE0D2", "#2BB8AB"), ("#74D3FB", "#2F9FEA")];

    public static string Of(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".mp4" or ".mov" or ".m4v" or ".mkv" or ".avi" or ".wmv" or ".webm" or ".mpg" or ".mpeg" or ".ts" or ".mts" or ".3gp" => "\uE714",
        ".jpg" or ".jpeg" or ".png" or ".heic" or ".webp" or ".bmp" or ".gif" or ".tif" or ".tiff" => "\uE91B",
        ".mp3" or ".m4a" or ".flac" or ".wav" or ".ogg" or ".opus" => "\uE8D6",
        ".zip" or ".rar" or ".7z" => "\uF012",
        ".exe" or ".msi" or ".apk" => "\uECAA",
        _ => "\uE8A5",
    };

    public static Brush Circle(long id)
    {
        var (from, to) = Circles[(int)(Math.Abs(id) % Circles.Length)];
        var brush = new LinearGradientBrush((Color)ColorConverter.ConvertFromString(from), (Color)ColorConverter.ConvertFromString(to), 90);
        brush.Freeze();
        return brush;
    }

    public static Brush Solid(int color)
    {
        var brush = new SolidColorBrush(Color.FromRgb((byte)(color >> 16), (byte)(color >> 8), (byte)color));
        brush.Freeze();
        return brush;
    }
}
