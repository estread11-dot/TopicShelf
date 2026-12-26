using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using TopicShelf.Fakes;
using TopicShelf.Media;
using TopicShelf.Storage;
using TopicShelf.Telegram;

namespace TopicShelf.Tests;

/// <summary>Часы, которые идут во много раз быстрее настоящих: тест не ждёт минутами то, что программа ждёт минутами.</summary>
public sealed class FastTime(double factor = 30, TimeSpan ahead = default) : TimeProvider
{
    private readonly long start = Stopwatch.GetTimestamp();
    private readonly DateTimeOffset origin = DateTimeOffset.UtcNow + ahead;

    public override DateTimeOffset GetUtcNow() => origin + Stopwatch.GetElapsedTime(start) * factor;

    public override long GetTimestamp() => start + (long)((Stopwatch.GetTimestamp() - start) * factor);

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
        base.CreateTimer(callback, state, Scale(dueTime), Scale(period));

    private TimeSpan Scale(TimeSpan span) => span <= TimeSpan.Zero ? span : TimeSpan.FromMilliseconds(Math.Max(1, span.TotalMilliseconds / factor));
}

/// <summary>Часы, которые стоят, пока их не переведут.</summary>
public sealed class HandTime : TimeProvider
{
    private DateTimeOffset now = new(2026, 1, 10, 12, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() => now;

    public void Pass(TimeSpan span) => now += span;
}

/// <summary>Вместо шифрования переворачивает запись: видно, что открытым текстом ничего не пишется.</summary>
public sealed class ReversingCipher : ICipher
{
    public byte[] Protect(byte[] data) => [.. data.Reverse()];
    public byte[]? Unprotect(byte[] data) => [.. data.Reverse()];
}

public sealed class OfficialScheme : ISchemeCheck
{
    public void Request(JsonElement request) => TdScheme.CheckRequest(request);
    public void Update(JsonElement update) => TdScheme.CheckUpdate(update);
    public void Answer(string function, JsonElement answer) => TdScheme.CheckAnswer(function, answer);
}

/// <summary>Вместо средств Windows решает по расширению. Настоящее чтение проверяется отдельно.</summary>
public sealed class PlainMedia : IMediaReader
{
    public Task<MediaInfo> Read(string path, PhotoMode photos, string folder) => Task.FromResult(Path.GetExtension(path) switch
    {
        ".mp4" => new MediaInfo { Kind = ParcelKind.Video, Path = path, Width = 1920, Height = 1080, Seconds = 10 },
        ".jpg" when photos == PhotoMode.AsPhoto => new MediaInfo { Kind = ParcelKind.Photo, Path = path, Width = 1280, Height = 960 },
        ".mp3" => new MediaInfo { Kind = ParcelKind.Audio, Path = path, Seconds = 100, Title = "Песня", Performer = "Певец" },
        _ => new MediaInfo { Kind = ParcelKind.Document, Path = path },
    });
}

/// <summary>Временная папка, которая исчезает вместе с тестом.</summary>
public sealed class TempFolder : IDisposable
{
    public string Path { get; } = Directory.CreateDirectory(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "shelf-" + Guid.NewGuid().ToString("n")[..8])).FullName;

    public string File(string name, string content = "содержимое")
    {
        var path = System.IO.Path.Combine(Path, name);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        System.IO.File.WriteAllText(path, content);
        return path;
    }

    public string this[string name] => System.IO.Path.Combine(Path, name);

    public void Dispose()
    {
        for (var attempt = 0; attempt < 20; attempt++)
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(Path, "*", SearchOption.AllDirectories)) System.IO.File.SetAttributes(file, FileAttributes.Normal);
                Directory.Delete(Path, recursive: true);
                return;
            }
            catch (IOException)
            {
                Thread.Sleep(50);
            }
            catch (UnauthorizedAccessException)
            {
                Thread.Sleep(50);
            }
        }
    }
}

/// <summary>Программа целиком, без окна: настоящие папки на диске и поддельный Telegram.</summary>
public sealed class Lab : IAsyncDisposable
{
    private readonly TempFolder temp = new();
    private readonly FastTime time;
    private readonly List<FakeTdlib> started = [];

    /// <param name="clockError">На сколько спешат часы компьютера.</param>
    public Lab(TimeSpan clockError = default)
    {
        time = new FastTime(ahead: clockError);
        Server = new FakeServer(new FastTime()) { SignedIn = true };
        Directory.CreateDirectory(Root);
    }

    public FakeServer Server { get; }
    public FakeTdlib Td { get; private set; } = null!;
    public Engine Engine { get; private set; } = null!;
    public string Root => temp["Папка"];
    public AppPaths Paths => new(temp["Данные"]);

    /// <summary>Запускает программу с уже выполненным входом и дожидается, пока она подключится.</summary>
    public async Task Start(Func<Options, Options>? change = null)
    {
        Td = new FakeTdlib(Server, new OfficialScheme());
        started.Add(Td);
        Engine = new Engine(Paths, Td, new PlainMedia(), new ReversingCipher(), time);
        Engine.Secrets.Update(known => known with { ApiId = 1, ApiHash = "a" });
        Engine.Options.Update(known => (change ?? (it => it))(known with { Root = Root }));
        Engine.Start();
        await Engine.Account.State.When(state => state is SignIn.Ready).WaitAsync(TimeSpan.FromSeconds(10));
    }

    public async Task<FakeGroup> StartWithGroup(string title = "Животные", params string[] topics)
    {
        var group = Server.AddGroup(title, topics);
        await Start();
        await Connect(group);
        return group;
    }

    public async Task Connect(FakeGroup group) =>
        await Engine.Librarian.AddGroup((await Engine.Groups.Find(group.ChatId))!);

    /// <summary>Внезапная смерть программы: на диске остаётся ровно то, что было записано к этому мигу.</summary>
    public async Task Crash()
    {
        Td.Kill();
        await Engine.Vanish();
    }

    public string Put(string name, string content)
    {
        var path = Path.Combine(Root, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    public static string HashOf(string content) => Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(content)));

    public static async Task Until(Func<bool> ready, string what, int seconds = 15)
    {
        var clock = Stopwatch.StartNew();
        while (!ready())
        {
            if (clock.Elapsed > TimeSpan.FromSeconds(seconds)) Assert.Fail($"Не дождались: {what}");
            await Task.Delay(10);
        }
    }

    /// <summary>Ждёт, пока программа переделает все дела, и ещё немного, чтобы заметить лишние.</summary>
    public async Task Settle()
    {
        await Until(() => Engine.Conveyor.View.Phase == Work.Phase.Idle && Engine.Board.Items.Values.All(item =>
            item.State is not (Work.FileState.Settling or Work.FileState.Waiting or Work.FileState.Checking or Work.FileState.Sending)), "программа не закончила работу");
        await Task.Delay(300);
    }

    public Work.FileItem? Item(string path) => Engine.Board.Items.GetValueOrDefault(path);

    public async ValueTask DisposeAsync()
    {
        if (Engine is not null) await Engine.Vanish();
        temp.Dispose();
        foreach (var td in started) Assert.Null(td.Mismatch);
    }
}
