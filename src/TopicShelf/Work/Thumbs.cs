using System.Windows.Media.Imaging;
using TopicShelf.Storage;

namespace TopicShelf.Work;

/// <summary>
/// Маленькие картинки загруженных файлов для ленты: сами файлы уже стёрты, а видеть, что это было, хочется.
/// Хранятся только последние, каждая весит 10–15 КБ.
/// </summary>
public sealed class Thumbs(string folder)
{
    private const int Most = 2000;

    /// <summary>Лишнее убираем не каждый раз, а пачками.</summary>
    private const int Batch = 200;

    private int added;

    public void Keep(string deliveryId, string picture)
    {
        try
        {
            Directory.CreateDirectory(folder);
            File.Copy(picture, PathOf(deliveryId), overwrite: true);
            if (added++ % Batch == 0) Prune();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Без картинки лента обойдётся значком.
        }
    }

    public void Forget(string deliveryId)
    {
        try
        {
            File.Delete(PathOf(deliveryId));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>Картинка файла или null, если её нет.</summary>
    /// <param name="deliveryId">Номер доставки.</param>
    /// <param name="width">До какой ширины уменьшить при чтении. Ноль — не уменьшать.</param>
    public BitmapSource? Load(string deliveryId, int width = 0)
    {
        var path = PathOf(deliveryId);
        if (!File.Exists(path)) return null;
        try
        {
            var picture = new BitmapImage();
            picture.BeginInit();
            picture.CacheOption = BitmapCacheOption.OnLoad;
            picture.DecodePixelWidth = width;
            picture.StreamSource = new MemoryStream(File.ReadAllBytes(path));
            picture.EndInit();
            picture.Freeze();
            return picture;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or FileFormatException)
        {
            return null;
        }
    }

    private void Prune()
    {
        var files = new DirectoryInfo(folder).GetFiles("*.jpg");
        if (files.Length <= Most) return;
        foreach (var file in files.OrderBy(file => file.LastWriteTimeUtc).Take(files.Length - Most)) file.Delete();
    }

    private string PathOf(string deliveryId) => Path.Combine(folder, deliveryId + ".jpg");
}
