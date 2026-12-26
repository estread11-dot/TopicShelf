using System.Windows.Media;
using System.Windows.Media.Imaging;
using TopicShelf.Media;
using TopicShelf.Storage;
using TopicShelf.Telegram;

namespace TopicShelf.Tests;

/// <summary>Настоящее чтение файлов средствами Windows.</summary>
public sealed class MediaTests : IDisposable
{
    private readonly TempFolder temp = new();
    private readonly MediaReader reader = new();

    private Task<MediaInfo> Read(string path, PhotoMode photos = PhotoMode.AsFile) => reader.Read(path, photos, temp["обложки"]);

    private static string Sample(string name) => Path.Combine(AppContext.BaseDirectory, "samples", name);

    private string Picture(string name, int width, int height, ushort orientation = 1)
    {
        var frame = BitmapFrame.Create(new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgr24, null), null, new BitmapMetadata("jpg"), null);
        ((BitmapMetadata)frame.Metadata).SetQuery("System.Photo.Orientation", orientation);
        var encoder = new JpegBitmapEncoder();
        encoder.Frames.Add(frame);
        var path = temp[name];
        using var file = File.Create(path);
        encoder.Save(file);
        return path;
    }

    [Fact]
    public async Task Knows_the_size_length_and_cover_of_a_video()
    {
        var info = await Read(Sample("landscape.mp4"));
        Assert.Equal((ParcelKind.Video, 160, 90, 1), (info.Kind, info.Width, info.Height, info.Seconds));
        Assert.True(info.Cover is { Width: > 0, Height: > 0 } && File.Exists(info.Cover.Path));
        Assert.True(info.Cover.Width > info.Cover.Height);
        Assert.True(new FileInfo(info.Cover.Path).Length < 200 * 1024);
    }

    [Fact]
    public async Task A_video_shot_upright_is_upright()
    {
        var info = await Read(Sample("portrait.mp4"));
        Assert.Equal((90, 160), (info.Width, info.Height));
        Assert.True(info.Cover!.Width < info.Cover.Height);
    }

    [Fact]
    public async Task Knows_the_title_of_a_song()
    {
        var info = await Read(Sample("song.mp3"));
        Assert.Equal((ParcelKind.Audio, "Песня лисы", "Лесной хор"), (info.Kind, info.Title, info.Performer));
        Assert.True(info.Seconds >= 1);
    }

    [Theory]
    [InlineData("испорченное.mp4")]
    [InlineData("испорченная.jpg")]
    [InlineData("программа.exe")]
    [InlineData("документ.pdf")]
    public async Task What_windows_cannot_read_goes_as_a_plain_file(string name)
    {
        var path = temp.File(name, "это не то, чем кажется");
        Assert.Equal(new MediaInfo { Kind = ParcelKind.Document, Path = path }, await Read(path, PhotoMode.AsPhoto));
    }

    [Fact]
    public async Task By_default_a_picture_is_sent_untouched()
    {
        var path = Picture("лиса.jpg", 3000, 2000);
        var info = await Read(path);
        Assert.Equal((ParcelKind.Document, path), (info.Kind, info.Path));
        Assert.NotNull(info.Cover);
    }

    [Theory]
    [InlineData(3000, 2000, 1, 2560, 1707)]
    [InlineData(3000, 2000, 6, 1707, 2560)]
    [InlineData(3000, 2000, 8, 1707, 2560)]
    [InlineData(800, 600, 3, 800, 600)]
    public async Task As_a_photo_a_picture_is_shrunk_and_turned_upright(int width, int height, int orientation, int newWidth, int newHeight)
    {
        var path = Picture("лиса.jpg", width, height, (ushort)orientation);
        var info = await Read(path, PhotoMode.AsPhoto);
        Assert.Equal((ParcelKind.Photo, newWidth, newHeight), (info.Kind, info.Width, info.Height));
        Assert.NotEqual(path, info.Path);
        Assert.True(File.Exists(path));
    }

    [Fact]
    public async Task A_very_long_picture_goes_as_a_file()
    {
        // Такие Telegram как фото не принимает.
        Assert.Equal(ParcelKind.Document, (await Read(Picture("лента.jpg", 2500, 100), PhotoMode.AsPhoto)).Kind);
    }

    [Fact]
    public async Task A_file_being_sent_can_still_be_read()
    {
        var path = Picture("лиса.jpg", 640, 480);
        using var guard = Files.FileGuard.TryOpen(path)!;
        Assert.NotNull((await Read(path)).Cover);
        Assert.Equal(ParcelKind.Photo, (await Read(path, PhotoMode.AsPhoto)).Kind);
    }

    public void Dispose() => temp.Dispose();
}
