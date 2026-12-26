using System.Windows.Media;
using System.Windows.Media.Imaging;
using TopicShelf.Fakes;
using TopicShelf.Papers;
using TopicShelf.Storage;
using TopicShelf.Telegram;
using TopicShelf.Ui;

namespace TopicShelf.Tests;

/// <summary>Фон ленты: свой до входа, обои Telegram после, выбор пользователя и работа без интернета.</summary>
public sealed class WallpapersTests : LabTests
{
    private static readonly byte[] Tgv = FakePapers.Pack("<svg viewBox=\"0 0 50 100\"><rect width=\"9\" height=\"9\"/></svg>");
    private static readonly byte[] Jpeg = FakePapers.OnStage(() => FakePapers.Save(new JpegBitmapEncoder(), 40, 60, stage => stage.DrawRectangle(Brushes.Orange, null, new(0, 0, 40, 60))));

    private static readonly FakePaper Classic = new() { Name = Backgrounds.Classic, IsPattern = true, Content = Tgv, Small = Tgv, Colors = [0xDBDDBB, 0x6BA587, 0xD5D88D, 0x88B884] };
    private static readonly FakePaper Hills = new() { Name = "hills", Content = Jpeg, Small = Jpeg, Blurred = true };
    private static readonly FakePaper Lights = new() { Name = "lights", IsPattern = true, Content = Tgv, Small = Tgv, Colors = [0x112233, 0x445566], Angle = 45, Intensity = 30, Dark = true, Inverted = true };
    private static readonly FakePaper Plain = new() { Name = "c0ffee", Colors = [0xC0FFEE] };

    private Wallpapers Papers => lab.Engine.Papers;

    private void Offer(params FakePaper[] papers) => lab.Server.Papers.AddRange(papers);

    private Task Arrived() => Lab.Until(() => Papers.Current(dark: false).Paper.Id == Backgrounds.Classic, "классический узор Telegram");

    private string Photo(string name, int width = 60, int height = 40)
    {
        var path = lab.Put(name, "");
        File.WriteAllBytes(path, FakePapers.OnStage(() => FakePapers.Save(new PngBitmapEncoder(), width, height, stage => stage.DrawRectangle(Brushes.SkyBlue, null, new(0, 0, width, height)))));
        return path;
    }

    [Fact]
    public void Until_the_sign_in_the_program_shows_its_own_background()
    {
        lab.Server.SignedIn = false;
        Offer(Classic);
        using var temp = new TempFolder();
        var papers = new Engine(new AppPaths(temp.Path), new FakeTdlib(lab.Server), new PlainMedia(), new ReversingCipher(), TimeProvider.System).Papers;
        Assert.Equal(new PaperView(Paper.OwnLight), papers.Current(dark: false));
        Assert.Equal(new PaperView(Paper.OwnDark), papers.Current(dark: true));
        Assert.Equal([Paper.OwnLight], papers.Gallery(dark: false));
    }

    [Fact]
    public async Task After_the_sign_in_comes_the_classic_pattern_of_telegram()
    {
        Offer(Hills, Classic, Lights);
        await lab.Start();
        await Arrived();
        var light = Papers.Current(dark: false);
        Assert.Equal((PaperKind.Pattern, "dbddbb~6ba587~d5d88d~88b884", Ink.Darker, 50), (light.Paper.Kind, light.Paper.Colors, light.Paper.Ink, light.Paper.Intensity));
        Assert.Equal(Tgv, File.ReadAllBytes(light.File!));

        // В тёмной теме те же рисунки, но фон тёмный.
        var dark = Papers.Current(dark: true);
        Assert.Equal(light.File, dark.File);
        Assert.Equal((Paper.OwnDark.Colors, Ink.Lighter), (dark.Paper.Colors, dark.Paper.Ink));
        // Лишних следов в рабочей папке библиотеки не осталось.
        Assert.Empty(Directory.EnumerateFiles(lab.Paths.Account, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Everything_telegram_says_about_a_wallpaper_is_understood()
    {
        Offer(Classic, Hills, Lights, Plain);
        await lab.Start();
        await Arrived();
        var gallery = Papers.Gallery(dark: false).ToDictionary(paper => paper.Id);
        Assert.Equal(new Paper { Id = "hills", Kind = PaperKind.Image, Blur = true }, gallery["hills"]);
        Assert.Equal(new Paper { Id = "lights", Kind = PaperKind.Pattern, IsDark = true, Colors = "112233~445566", Angle = 45, Ink = Ink.Glow, Intensity = 30 }, gallery["lights"]);
        Assert.Equal(new Paper { Id = "c0ffee", Kind = PaperKind.Fill, Colors = "c0ffee" }, gallery["c0ffee"]);
        Assert.Equal(["own", Backgrounds.Classic, "hills", "c0ffee", "lights"], Papers.Gallery(dark: false).Select(paper => paper.Id));
        Assert.Equal(["own", Backgrounds.Classic, "lights", Backgrounds.Classic, "hills", "c0ffee"], Papers.Gallery(dark: true).Select(paper => paper.Id));
    }

    [Fact]
    public async Task When_the_classic_is_not_in_the_list_it_is_asked_by_name()
    {
        Offer(Lights, Hills, Classic with { Listed = false });
        await lab.Start();
        await Arrived();
        Assert.Contains("searchBackground", lab.Td.Asked);
        Assert.Equal(["own", Backgrounds.Classic, "hills", "lights"], Papers.Gallery(dark: false).Select(paper => paper.Id));
    }

    [Fact]
    public async Task Without_a_light_pattern_the_own_background_stays()
    {
        Offer(Lights, Hills);
        await lab.Start();
        await Lab.Until(() => Papers.Gallery(dark: false).Count == 3, "список обоев");
        Assert.Equal(Paper.OwnLight, Papers.Current(dark: false).Paper);
    }

    [Fact]
    public async Task An_unreadable_pattern_is_not_used()
    {
        Offer(Classic with { Content = [1, 2, 3] });
        await lab.Start();
        await Lab.Until(() => Papers.Gallery(false).Count == 2 && lab.Td.Asked.Contains("deleteFile"), "узор скачался");
        await Task.Delay(200);
        Assert.Equal(Paper.OwnLight, Papers.Current(dark: false).Paper);
        Assert.Null(await Papers.Load(Papers.Gallery(false)[1]));
    }

    [Fact]
    public async Task The_chosen_background_is_there_after_a_restart_without_internet()
    {
        Offer(Classic, Lights);
        await lab.Start();
        await Arrived();
        var lights = Papers.Gallery(dark: true).First(paper => paper.Id == "lights") with { Intensity = 80 };
        Assert.NotNull(await Papers.Load(lights));
        Papers.Choose(lights, dark: true);
        Assert.Equal(lights, Papers.Current(dark: true).Paper);
        await lab.Crash();

        lab.Server.Papers.Clear();
        lab.Server.Online = false;
        await lab.Start();
        Assert.Equal(lights, Papers.Current(dark: true).Paper);
        Assert.Equal(Tgv, File.ReadAllBytes(Papers.Current(dark: true).File!));
        Assert.Equal(Backgrounds.Classic, Papers.Current(dark: false).Paper.Id);
        Assert.Equal(4, Papers.Gallery(dark: true).Count);

        // Файл стёрли с диска: вместо пустоты обычный фон.
        File.Delete(Papers.Current(dark: true).File!);
        Assert.Equal(Paper.OwnDark.Colors, Papers.Current(dark: true).Paper.Colors);
        Papers.Choose(null, dark: true);
        Assert.Null(lab.Engine.Options.Current.DarkPaper);
    }

    [Fact]
    public async Task A_missing_file_of_the_chosen_background_is_fetched_again()
    {
        Offer(Classic, Hills);
        await lab.Start();
        await Arrived();
        var hills = Papers.Gallery(dark: false).First(paper => paper.Id == "hills");
        var file = (await Papers.Load(hills))!.File!;
        Papers.Choose(hills, dark: false);
        await lab.Crash();
        File.Delete(file);
        await lab.Start();
        await Lab.Until(() => Papers.Current(dark: false).Paper == hills, "выбранные обои скачались снова");
    }

    [Fact]
    public async Task Own_picture_is_copied_so_the_original_may_disappear()
    {
        await lab.Start();
        var source = Photo("Лес.png");
        var mine = (await Papers.Add(source))!;
        File.Delete(source);
        Papers.Choose(mine with { Blur = true }, dark: false);
        Assert.True(File.Exists(Papers.Current(dark: false).File));
        Assert.Equal(["own", mine.Id], Papers.Gallery(dark: false).Select(paper => paper.Id));
        await lab.Crash();
        await lab.Start();
        Assert.Equal(mine with { Blur = true }, Papers.Current(dark: false).Paper);

        Papers.Remove(mine);
        Assert.Equal(Paper.OwnLight, Papers.Current(dark: false).Paper);
        Assert.Null(lab.Engine.Options.Current.LightPaper);
        Assert.Null(await Papers.Add(lab.Put("письмо.txt", "это не картинка")));
        Assert.Single(Papers.Gallery(dark: false));
    }

    [Fact]
    public async Task Strange_names_never_leave_the_folder_of_the_program()
    {
        Offer(Classic, Hills with { Name = @"..\..\..\чужое" });
        await lab.Start();
        await Arrived();
        var strange = Papers.Gallery(dark: false).First(paper => paper.Kind == PaperKind.Image);
        Assert.StartsWith(lab.Paths.Papers + Path.DirectorySeparatorChar, (await Papers.Load(strange))!.File);
    }

    [Fact]
    public async Task Cleaning_after_an_upload_does_not_spoil_a_download()
    {
        await lab.Start();
        var file = Path.Combine(lab.Paths.Account, "files", "след");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "обои");
        using var arrived = new SemaphoreSlim(0);
        lab.Td.Override = request =>
        {
            if (request.Type() != "downloadFile") return null;
            lab.Engine.Account.EraseCache();
            return Td.Make("file", ("id", 1), ("size", 4), ("local", Td.Make("localFile", ("path", file), ("is_downloading_completed", true)))).Text();
        };
        Assert.Equal("обои", System.Text.Encoding.UTF8.GetString(await lab.Engine.Account.Download(1)));
        lab.Engine.Account.EraseCache();
        Assert.False(File.Exists(file));
    }

    [Fact]
    public async Task Theme_follows_the_choice_or_windows()
    {
        await lab.Start();
        var windows = false;
        var themes = new Themes(lab.Engine.Options, () => windows);
        var changes = 0;
        themes.Changed += () => changes++;
        Assert.False(themes.IsDark);
        lab.Engine.Options.Update(options => options with { Theme = ThemeChoice.Dark });
        Assert.True(themes.IsDark);
        lab.Engine.Options.Update(options => options with { Captions = true });
        Assert.Equal(1, changes);
        windows = true;
        lab.Engine.Options.Update(options => options with { Theme = ThemeChoice.System });
        Assert.True(themes.IsDark);
        Assert.Equal(1, changes);
        lab.Engine.Options.Update(options => options with { Theme = ThemeChoice.Light });
        Assert.Equal((false, 2), (themes.IsDark, changes));
    }

    private sealed class Desk
    {
        public List<DialogModel> Open { get; } = [];

        public void Ask(DialogModel dialog)
        {
            Open.Add(dialog);
            dialog.Closed += () => Open.Remove(dialog);
        }

        public T Top<T>() where T : DialogModel => Assert.IsType<T>(Open.Last());
    }

    [Fact]
    public async Task Gallery_shows_samples_and_applies_the_choice()
    {
        Offer(Classic, Hills, Lights);
        await lab.Start();
        await Arrived();
        var (desk, themes) = (new Desk(), new Themes(lab.Engine.Options, () => false));
        var gallery = new PaperGalleryModel(lab.Engine, themes, desk.Ask);
        desk.Ask(gallery);
        Assert.Equal(["Фон программы", "Обои Telegram, 1", "Обои Telegram, 2", "Обои Telegram, 3"], gallery.Tiles.Select(tile => tile.Name));
        Assert.Equal(Backgrounds.Classic, gallery.Tiles.Single(tile => tile.IsChosen).Paper.Id);
        await Lab.Until(() => gallery.Tiles.All(tile => tile.View.File is not null || !tile.Paper.NeedsFile), "маленькие картинки");
        Assert.Equal("", gallery.Note);

        gallery.OpenCommand.Execute(gallery.Tiles.Single(tile => tile.Paper.Id == "lights"));
        var preview = desk.Top<PaperPreviewModel>();
        await Lab.Until(() => preview.IsReady, "рисунок в полном качестве");
        Assert.True(preview is { HasPattern: true, IsPicture: false, Intensity: 30 });
        preview.Intensity = 64.4;
        Assert.Equal(64, preview.View.Paper.Intensity);
        preview.CloseCommand.Execute(null);
        Assert.Null(lab.Engine.Options.Current.LightPaper);

        gallery.OpenCommand.Execute(gallery.Tiles.Single(tile => tile.Paper.Id == "lights"));
        preview = desk.Top<PaperPreviewModel>();
        await Lab.Until(() => preview.IsReady, "рисунок в полном качестве");
        preview.Intensity = 80;
        preview.ApplyCommand.Execute(null);
        Assert.Empty(desk.Open);
        Assert.Equal(("lights", 80), (Papers.Current(dark: false).Paper.Id, Papers.Current(dark: false).Paper.Intensity));
        Assert.Equal(Backgrounds.Classic, Papers.Current(dark: true).Paper.Id);

        // Открывая выбранный фон снова, видим его с той же насыщенностью.
        var again = new PaperGalleryModel(lab.Engine, themes, desk.Ask);
        again.OpenCommand.Execute(again.Tiles.Single(tile => tile.IsChosen));
        Assert.Equal(80, desk.Top<PaperPreviewModel>().Intensity);
        again.ResetCommand.Execute(null);
        Assert.Equal(Backgrounds.Classic, Papers.Current(dark: false).Paper.Id);
    }

    [Fact]
    public async Task Own_picture_stays_only_when_it_is_applied()
    {
        await lab.Start();
        var (desk, themes) = (new Desk(), new Themes(lab.Engine.Options, () => false));
        var gallery = new PaperGalleryModel(lab.Engine, themes, desk.Ask);
        await gallery.Bring(Photo("Лес.png"));
        desk.Top<PaperPreviewModel>().CloseCommand.Execute(null);
        Assert.Single(Papers.Gallery(dark: false));

        await gallery.Bring(Photo("Лес.png"));
        var preview = desk.Top<PaperPreviewModel>();
        await Lab.Until(() => preview.IsReady, "картинка готова");
        Assert.True(preview is { HasPattern: false, IsPicture: true });
        preview.Blur = true;
        preview.ApplyCommand.Execute(null);
        Assert.True(Papers.Current(dark: false).Paper is { Mine: true, Blur: true });

        gallery.Refresh();
        gallery.RemoveCommand.Execute(gallery.Tiles.Single(tile => tile.Paper.Mine));
        Assert.Equal(["Фон программы"], gallery.Tiles.Select(tile => tile.Name));
        await gallery.Bring(lab.Put("письмо.txt", "это не картинка"));
        Assert.Contains("не получилось", gallery.Error);
    }
}
