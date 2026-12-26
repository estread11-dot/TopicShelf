using TopicShelf.Fakes;
using TopicShelf.Storage;
using TopicShelf.Telegram;

namespace TopicShelf.Tests;

public sealed class AccountTests : IDisposable
{
    private readonly TempFolder temp = new();
    private readonly FakeServer server = new(TimeProvider.System) { CloudPassword = "секрет" };
    private readonly FakeTdlib td;
    private readonly SecretStore secrets;
    private readonly Account account;

    public AccountTests()
    {
        td = new FakeTdlib(server, new OfficialScheme());
        secrets = new SecretStore(temp["secrets.bin"], new ReversingCipher());
        account = new Account(new TdClient(td), secrets, temp["account"], new DeviceInfo("Windows 11", "", "1.0"));
    }

    private string Session => temp.File(@"account\db\td.binlog");

    private Task<SignIn> Until<T>() where T : SignIn => account.State.When(state => state is T).WaitAsync(TimeSpan.FromSeconds(5));

    [Fact]
    public async Task Without_keys_asks_for_them()
    {
        account.Start();
        Assert.Null(Assert.IsType<SignIn.NeedKeys>(await Until<SignIn.NeedKeys>()).Refusal);
        Assert.Equal(0, td.Opened);
    }

    [Fact]
    public async Task Goes_through_the_whole_sign_in()
    {
        account.Start();
        await Until<SignIn.NeedKeys>();
        await account.UseKeys(12345, "0123456789abcdef0123456789abcdef");
        await Until<SignIn.NeedPhone>();
        await account.SendPhone("+79990000000");
        Assert.Equal(new SignIn.NeedCode("+79990000000", CodeSentTo.TelegramApp), await Until<SignIn.NeedCode>());
        Assert.Equal("PHONE_CODE_INVALID", (await Assert.ThrowsAsync<TdError>(() => account.SendCode("00000"))).Message);
        await account.SendCode("12345");
        Assert.Equal(new SignIn.NeedPassword("любимый город"), await Until<SignIn.NeedPassword>());
        await Assert.ThrowsAsync<TdError>(() => account.SendPassword("не тот"));
        await account.SendPassword("секрет");
        Assert.Equal(new SignIn.Ready("Иван Петров", Premium: true), await Until<SignIn.Ready>());
        Assert.True(account.Online.Value);
    }

    [Fact]
    public async Task Remembers_the_sign_in_after_restart()
    {
        server.SignedIn = true;
        secrets.Update(known => known with { ApiId = 1, ApiHash = "a" });
        account.Start();
        await Until<SignIn.Ready>();
        Assert.DoesNotContain("setAuthenticationPhoneNumber", td.Asked);
    }

    [Fact]
    public async Task Pressing_enter_twice_opens_the_library_once()
    {
        account.Start();
        await Until<SignIn.NeedKeys>();
        await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => account.UseKeys(1, "a")));
        await Until<SignIn.NeedPhone>();
        await Task.Delay(100);
        Assert.Equal(1, td.Opened);
        Assert.Single(td.Asked, "setTdlibParameters");
    }

    [Theory]
    [InlineData(400, "Can't lock file \"td.binlog\", because it is already in use; check for another program instance running")]
    [InlineData(400, "There is not enough disk space")]
    [InlineData(400, "Valid api_id must be provided. Can be obtained at https://my.telegram.org")]
    public async Task A_failure_to_start_is_explained_and_the_session_stays(int code, string text)
    {
        var session = Session;
        td.Override = request => request.Type() == "setTdlibParameters" ? Td.Make("error", ("code", code), ("message", text)).Text() : null;
        account.Start();
        await Until<SignIn.NeedKeys>();
        await account.UseKeys(1, "a");
        await account.State.When(state => state is SignIn.NeedKeys { Refusal.Message: var why } && why == text).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(File.Exists(session));

        // Помеха исчезла: те же ключи срабатывают без перезапуска программы.
        td.Override = _ => null;
        await account.UseKeys(1, "a");
        await Until<SignIn.NeedPhone>();
    }

    [Fact]
    public async Task A_session_with_a_lost_key_is_started_anew()
    {
        var session = Session;
        td.Override = request => request.Type() == "setTdlibParameters" && File.Exists(session)
            ? """{"@type":"error","code":401,"message":"Wrong database encryption key"}""" : null;
        secrets.Update(known => known with { ApiId = 1, ApiHash = "a" });
        account.Start();
        await Until<SignIn.NeedPhone>();
        Assert.False(File.Exists(session));
    }

    [Fact]
    public async Task Other_keys_close_the_old_session()
    {
        account.Start();
        await Until<SignIn.NeedKeys>();
        await account.UseKeys(1, "a");
        await Until<SignIn.NeedPhone>();
        await account.UseKeys(2, "b");
        await Lab.Until(() => td.Opened == 2 && account.State.Value is SignIn.NeedPhone, "новый сеанс с новыми ключами");
        Assert.Contains("destroy", td.Asked);
    }

    [Fact]
    public async Task Signing_out_keeps_the_keys()
    {
        server.SignedIn = true;
        secrets.Update(known => known with { ApiId = 1, ApiHash = "a" });
        account.Start();
        await Until<SignIn.Ready>();
        await account.SignOut();
        await Until<SignIn.NeedPhone>();
        Assert.True(secrets.Current.HasKeys);
    }

    [Fact]
    public async Task Closing_waits_for_the_library_and_does_not_reopen_it()
    {
        server.SignedIn = true;
        secrets.Update(known => known with { ApiId = 1, ApiHash = "a" });
        account.Start();
        await Until<SignIn.Ready>();
        await account.Close(TimeSpan.FromSeconds(5)).WaitAsync(TimeSpan.FromSeconds(2));
        await Task.Delay(100);
        Assert.Equal(1, td.Opened);
    }

    [Fact]
    public async Task Notices_when_premium_ends()
    {
        server.SignedIn = true;
        secrets.Update(known => known with { ApiId = 1, ApiHash = "a" });
        account.Start();
        await Until<SignIn.Ready>();
        td.Update(Td.Make("updateOption", ("name", "is_premium"), ("value", Td.Make("optionValueBoolean", ("value", false)))));
        await account.State.When(state => state is SignIn.Ready { Premium: false }).WaitAsync(TimeSpan.FromSeconds(5));
    }

    public void Dispose()
    {
        temp.Dispose();
        Assert.Null(td.Mismatch);
    }
}

public sealed class StorageTests : IDisposable
{
    private readonly TempFolder temp = new();

    [Fact]
    public void Keys_are_kept_encrypted()
    {
        var store = new SecretStore(temp["secrets.bin"], new WindowsCipher());
        store.Update(known => known with { ApiId = 7654321, ApiHash = "0123456789abcdef0123456789abcdef" });
        var written = System.Text.Encoding.Latin1.GetString(File.ReadAllBytes(temp["secrets.bin"]));
        Assert.DoesNotContain("0123456789abcdef", written);
        Assert.DoesNotContain("7654321", written);

        var again = new SecretStore(temp["secrets.bin"], new WindowsCipher()).Current;
        Assert.Equal((7654321, "0123456789abcdef0123456789abcdef"), (again.ApiId, again.ApiHash));
        Assert.Equal(store.Current.DatabaseKey, again.DatabaseKey);
        Assert.DoesNotContain("0123", again.ToString());
    }

    [Fact]
    public void Unreadable_keys_are_not_overwritten_until_new_ones_are_typed()
    {
        File.WriteAllBytes(temp["secrets.bin"], [1, 2, 3]);
        var store = new SecretStore(temp["secrets.bin"], new WindowsCipher());
        Assert.False(store.Current.HasKeys);
        Assert.Equal([1, 2, 3], File.ReadAllBytes(temp["secrets.bin"]));
    }

    [Fact]
    public void Options_survive_restart_and_damage()
    {
        var store = new OptionsStore(temp["settings.json"]);
        store.Update(known => known with
        {
            Root = @"D:\Папка", Erase = EraseMode.ToBin, Photos = PhotoMode.AsPhoto,
            Groups = [new GroupLink { ChatId = -100, Title = "Животные", Folder = "Животные", Topics = [new TopicLink { TopicId = 5, Name = "Лисы", Folder = "Лисы" }] }],
        });
        var again = new OptionsStore(temp["settings.json"]).Current;
        Assert.Equal((@"D:\Папка", EraseMode.ToBin, PhotoMode.AsPhoto), (again.Root, again.Erase, again.Photos));
        Assert.Equal("Лисы", again.Groups.Single().Topics.Single().Name);

        File.WriteAllText(temp["settings.json"], "{ обрыв");
        Assert.Equal("", new OptionsStore(temp["settings.json"]).Current.Root);
        Assert.True(File.Exists(temp["settings.json.broken"]));
    }

    public void Dispose() => temp.Dispose();
}
