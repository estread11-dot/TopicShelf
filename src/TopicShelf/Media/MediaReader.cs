using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using TopicShelf.Storage;
using TopicShelf.Telegram;

namespace TopicShelf.Media;

/// <summary>Чем станет файл в Telegram и что о нём надо рассказать.</summary>
public sealed record MediaInfo
{
    public required ParcelKind Kind { get; init; }

    /// <summary>Что отправлять: сам файл или уменьшенную картинку, если фото отправляются как фото.</summary>
    public required string Path { get; init; }

    public int Width { get; init; }
    public int Height { get; init; }
    public int Seconds { get; init; }
    public string Title { get; init; } = "";
    public string Performer { get; init; } = "";
    public Cover? Cover { get; init; }
}

public interface IMediaReader
{
    /// <param name="folder">Сюда складываются обложки и уменьшенные картинки. После отправки их надо стереть.</param>
    Task<MediaInfo> Read(string path, PhotoMode photos, string folder);
}

/// <summary>Узнаёт размеры, длительность и обложку средствами самой Windows.</summary>
public sealed class MediaReader : IMediaReader
{
    private const int CoverSide = 320;

    /// <summary>Крупнее Telegram обычные фото не хранит.</summary>
    private const int PhotoSide = 2560;

    /// <summary>Испорченный файл может подвесить просмотрщик Windows. Дольше этого не ждём.</summary>
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    private static readonly HashSet<string> Videos = Kinds(".mp4", ".m4v", ".mov");
    private static readonly HashSet<string> OtherVideos = Kinds(".mkv", ".avi", ".wmv", ".webm", ".mpg", ".mpeg", ".m2ts", ".mts", ".ts", ".3gp", ".flv", ".vob");
    private static readonly HashSet<string> Music = Kinds(".mp3", ".m4a", ".flac");
    private static readonly HashSet<string> Photos = Kinds(".jpg", ".jpeg", ".png", ".heic", ".heif", ".webp", ".bmp");
    private static readonly HashSet<string> OtherPictures = Kinds(".gif", ".tif", ".tiff", ".dng", ".cr2", ".cr3", ".nef", ".arw");

    public Task<MediaInfo> Read(string path, PhotoMode photos, string folder) =>
        InShell(() => ReadNow(path, photos, folder), AsDocument(path));

    /// <summary>Маленькая картинка файла для окна. Null, если у Windows её нет.</summary>
    public static Task<BitmapSource?> Preview(string path, int side) => InShell(() => ShellFacts.Thumbnail(path, side), null);

    /// <summary>Просмотрщикам Windows нужен отдельный поток особого вида (STA).</summary>
    private static async Task<T> InShell<T>(Func<T> work, T otherwise)
    {
        var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = new Thread(() =>
        {
            try
            {
                result.TrySetResult(work());
            }
            catch (Exception e)
            {
                ErrorLog.Write("Чтение сведений о файле", e);
                result.TrySetResult(otherwise);
            }
        }) { IsBackground = true, Name = "media" };
        worker.SetApartmentState(ApartmentState.STA);
        worker.Start();
        return await Task.WhenAny(result.Task, Task.Delay(Patience)).ConfigureAwait(false) == result.Task
            ? await result.Task.ConfigureAwait(false) : otherwise;
    }

    private static MediaInfo AsDocument(string path) => new() { Kind = ParcelKind.Document, Path = path };

    private static MediaInfo ReadNow(string path, PhotoMode photos, string folder)
    {
        var kind = Path.GetExtension(path);
        if (photos == PhotoMode.AsPhoto && Photos.Contains(kind) && PhotoMaker.Shrink(path, folder, PhotoSide) is { } photo)
            return new MediaInfo { Kind = ParcelKind.Photo, Path = photo.Path, Width = photo.Width, Height = photo.Height, Cover = MakeCover(path, folder) };

        if (Videos.Contains(kind))
        {
            var about = ShellFacts.Read(path);
            var cover = MakeCover(path, folder);
            // Без размеров и длительности Telegram покажет видео криво, лучше отправить его файлом.
            return about is { Width: > 0, Height: > 0, Seconds: > 0 }
                ? new MediaInfo { Kind = ParcelKind.Video, Path = path, Width = about.Width, Height = about.Height, Seconds = about.Seconds, Cover = cover }
                : AsDocument(path) with { Cover = cover };
        }
        if (Music.Contains(kind))
        {
            var about = ShellFacts.Read(path);
            return about.Seconds > 0
                ? new MediaInfo { Kind = ParcelKind.Audio, Path = path, Seconds = about.Seconds, Title = Cut(about.Title), Performer = Cut(about.Performer), Cover = MakeCover(path, folder) }
                : AsDocument(path);
        }
        var hasPicture = Photos.Contains(kind) || OtherPictures.Contains(kind) || OtherVideos.Contains(kind);
        return hasPicture ? AsDocument(path) with { Cover = MakeCover(path, folder) } : AsDocument(path);
    }

    private static string Cut(string text) => text.Length <= 64 ? text : text[..64];

    private static Cover? MakeCover(string path, string folder)
    {
        try
        {
            if (ShellFacts.Thumbnail(path, CoverSide) is not { } picture) return null;
            var file = PhotoMaker.Save(picture, folder, quality: 85);
            return new Cover(file, picture.PixelWidth, picture.PixelHeight);
        }
        catch (Exception e) when (e is COMException or IOException or NotSupportedException or ArgumentException)
        {
            return null;
        }
    }

    private static HashSet<string> Kinds(params string[] kinds) => new(kinds, StringComparer.OrdinalIgnoreCase);
}

/// <summary>Готовит уменьшенные картинки.</summary>
public static class PhotoMaker
{
    /// <summary>Уменьшает фото до <paramref name="side"/> точек по длинной стороне. Null, если Windows не умеет его открыть.</summary>
    public static Cover? Shrink(string path, string folder, int side)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var frame = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad).Frames[0];
            var scale = Math.Min(1.0, (double)side / Math.Max(frame.PixelWidth, frame.PixelHeight));
            var turned = new TransformedBitmap(frame, new TransformGroup { Children = { new ScaleTransform(scale, scale), Turn(frame) } });
            // Слишком вытянутые картинки Telegram как фото не принимает.
            var (width, height) = (turned.PixelWidth, turned.PixelHeight);
            if (Math.Max(width, height) > 20 * Math.Min(width, height)) return null;
            return new Cover(Save(turned, folder, quality: 92), width, height);
        }
        catch (Exception e) when (e is NotSupportedException or FileFormatException or COMException or ArgumentException or OverflowException or IOException)
        {
            return null;
        }
    }

    public static string Save(BitmapSource picture, string folder, int quality)
    {
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, $"{Guid.NewGuid():n}.jpg");
        var encoder = new JpegBitmapEncoder { QualityLevel = quality };
        encoder.Frames.Add(BitmapFrame.Create(new FormatConvertedBitmap(picture, PixelFormats.Bgr24, null, 0)));
        using var file = new FileStream(path, FileMode.Create, FileAccess.Write);
        encoder.Save(file);
        return path;
    }

    /// <summary>Телефон снимает «лёжа», а как повернуть картинку, пишет рядом. Поворачиваем сами.</summary>
    private static Transform Turn(BitmapFrame frame)
    {
        ushort orientation = 1;
        try
        {
            if (frame.Metadata is BitmapMetadata about && about.GetQuery("System.Photo.Orientation") is ushort written) orientation = written;
        }
        catch (Exception e) when (e is NotSupportedException or ArgumentException or InvalidOperationException or COMException)
        {
            // У этого вида картинок такой пометки не бывает.
        }
        return orientation switch
        {
            2 => new ScaleTransform(-1, 1),
            3 => new RotateTransform(180),
            4 => new ScaleTransform(1, -1),
            5 => Both(new RotateTransform(90), new ScaleTransform(-1, 1)),
            6 => new RotateTransform(90),
            7 => Both(new RotateTransform(270), new ScaleTransform(-1, 1)),
            8 => new RotateTransform(270),
            _ => Transform.Identity,
        };
    }

    private static TransformGroup Both(Transform one, Transform other) => new() { Children = { one, other } };
}

/// <summary>Сведения о файле, которые Проводник показывает на вкладке «Подробно».</summary>
internal static partial class ShellFacts
{
    public sealed record Facts(int Width, int Height, int Seconds, string Title, string Performer);

    private static readonly PropertyKey FrameWidth = Key("System.Video.FrameWidth");
    private static readonly PropertyKey FrameHeight = Key("System.Video.FrameHeight");
    private static readonly PropertyKey Orientation = Key("System.Video.Orientation");
    private static readonly PropertyKey Duration = Key("System.Media.Duration");
    private static readonly PropertyKey TitleKey = Key("System.Title");
    private static readonly PropertyKey Artist = Key("System.Music.Artist");

    public static Facts Read(string path)
    {
        if (SHGetPropertyStoreFromParsingName(path, 0, 0, typeof(IPropertyStore).GUID, out var store) != 0 || store is null)
            return new Facts(0, 0, 0, "", "");
        try
        {
            var (width, height) = ((int)Number(store, FrameWidth), (int)Number(store, FrameHeight));
            // Видео с телефона, снятое стоя, записано «лёжа» с пометкой о повороте.
            if (Number(store, Orientation) is 90 or 270) (width, height) = (height, width);
            var seconds = (int)Math.Round(Number(store, Duration) / 1e7);
            return new Facts(width, height, seconds, Words(store, TitleKey), Words(store, Artist));
        }
        finally
        {
            Marshal.ReleaseComObject(store);
        }
    }

    /// <summary>Картинка, которую Проводник показывает вместо значка. Null, если для файла её нет.</summary>
    public static BitmapSource? Thumbnail(string path, int side)
    {
        if (SHCreateItemFromParsingName(path, 0, typeof(IShellItemImageFactory).GUID, out var item) != 0 || item is null) return null;
        try
        {
            const int thumbnailOnly = 8;
            if (item.GetImage(new Size { Width = side, Height = side }, thumbnailOnly, out var bitmap) != 0) return null;
            try
            {
                var picture = Imaging.CreateBitmapSourceFromHBitmap(bitmap, 0, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                picture.Freeze();
                return picture;
            }
            finally
            {
                DeleteObject(bitmap);
            }
        }
        finally
        {
            Marshal.ReleaseComObject(item);
        }
    }

    private static PropertyKey Key(string name) => PSGetPropertyKeyFromName(name, out var key) == 0 ? key : default;

    private static ulong Number(IPropertyStore store, PropertyKey key)
    {
        if (store.GetValue(key, out var value) != 0) return 0;
        try
        {
            return PropVariantToUInt64(value, out var number) == 0 ? number : 0;
        }
        finally
        {
            PropVariantClear(ref value);
        }
    }

    private static string Words(IPropertyStore store, PropertyKey key)
    {
        if (store.GetValue(key, out var value) != 0) return "";
        try
        {
            if (value.Kind == 0 || PropVariantToStringAlloc(value, out var text) != 0) return "";
            var words = Marshal.PtrToStringUni(text) ?? "";
            Marshal.FreeCoTaskMem(text);
            return words;
        }
        finally
        {
            PropVariantClear(ref value);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct PropertyKey(Guid Group, int Id);

    [StructLayout(LayoutKind.Sequential)]
    private struct PropVariant
    {
        public ushort Kind;
        private readonly ushort reserved1, reserved2, reserved3;
        private readonly nint first, second;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Size
    {
        public int Width, Height;
    }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out int count);
        [PreserveSig] int GetAt(int index, out PropertyKey key);
        [PreserveSig] int GetValue(in PropertyKey key, out PropVariant value);
        [PreserveSig] int SetValue(in PropertyKey key, in PropVariant value);
        [PreserveSig] int Commit();
    }

    [ComImport, Guid("BCC18B79-BA16-442F-80C4-8A59C30C463B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemImageFactory
    {
        [PreserveSig] int GetImage(Size size, int flags, out nint bitmap);
    }

    [DllImport("shell32", CharSet = CharSet.Unicode)]
    private static extern int SHGetPropertyStoreFromParsingName(string path, nint context, int flags, in Guid type, out IPropertyStore? store);

    [DllImport("shell32", CharSet = CharSet.Unicode)]
    private static extern int SHCreateItemFromParsingName(string path, nint context, in Guid type, out IShellItemImageFactory? item);

    [DllImport("propsys", CharSet = CharSet.Unicode)]
    private static extern int PSGetPropertyKeyFromName(string name, out PropertyKey key);

    [DllImport("propsys")]
    private static extern int PropVariantToUInt64(in PropVariant value, out ulong number);

    [DllImport("propsys")]
    private static extern int PropVariantToStringAlloc(in PropVariant value, out nint text);

    [DllImport("ole32")]
    private static extern int PropVariantClear(ref PropVariant value);

    [DllImport("gdi32")]
    private static extern int DeleteObject(nint item);
}
