using TopicShelf.Fakes;
using TopicShelf.Telegram;

namespace TopicShelf.Tests;

public sealed class GroupsTests : IDisposable
{
    private readonly FakeServer server = new(TimeProvider.System) { SignedIn = true };
    private readonly FakeTdlib td;
    private readonly Groups groups;

    public GroupsTests()
    {
        td = new FakeTdlib(server, new OfficialScheme());
        var client = new TdClient(td);
        groups = new Groups(client);
        client.Open();
    }

    [Fact]
    public async Task Lists_groups_where_files_can_be_sent_and_puts_own_first()
    {
        var guest = server.AddGroup("Лесные звери");
        guest.Status = "chatMemberStatusMember";
        guest.Members = 214;
        guest.Address = "lesnye_zveri";
        server.AddGroup("Мои животные");
        var silent = server.AddGroup("Только чтение");
        silent.Status = "chatMemberStatusMember";
        silent.Permissions.Clear();
        server.AddGroup("Я вышел").Status = "chatMemberStatusLeft";

        var found = await groups.List();
        Assert.Equal(["Мои животные", "Лесные звери"], found.Select(group => group.Title));
        Assert.True(found[0] is { Mine: true, IsOpen: false, CanCreateTopics: true, CanManageTopics: true, Permit: Permit.All });
        Assert.True(found[1] is { Mine: false, IsOpen: true, Address: "lesnye_zveri", Members: 214, CanCreateTopics: false });
    }

    [Fact]
    public async Task Understands_the_rights_of_a_guest()
    {
        var group = server.AddGroup("Чужая");
        group.Status = "chatMemberStatusRestricted";
        group.Permissions.Remove("can_send_documents");
        group.Permissions.Add("can_create_topics");
        group.SlowMode = true;
        var info = (await groups.Find(group.ChatId))!;
        Assert.Equal(Permit.All & ~Permit.Documents, info.Permit);
        Assert.True(info is { CanCreateTopics: true, CanManageTopics: false, SlowMode: true });
    }

    [Fact]
    public async Task Reads_a_long_list_of_categories_to_the_end()
    {
        var group = server.AddGroup("Животные", [.. Enumerable.Range(1, 10).Select(number => $"Категория {number}")]);
        Assert.True(await groups.Know(group.ChatId));
        var topics = await groups.Topics(group.ChatId);
        Assert.Equal(11, topics.Count);
        Assert.Equal(1, topics.Single(topic => topic.IsGeneral).Id);
    }

    [Fact]
    public async Task Creates_a_closed_group_with_categories()
    {
        var created = await groups.Create("Мои животные");
        Assert.True(created is { Title: "Мои животные", HasTopics: true, IsOpen: false, Mine: true });
        var topic = await groups.CreateTopic(created.Id, "Лисы", 0xFB6F5F);
        Assert.Equal(("Лисы", 0xFB6F5F, true), (topic.Name, topic.Color, topic.Mine));
        await groups.RenameTopic(created.Id, topic.Id, "Лисички");
        Assert.Contains(await groups.Topics(created.Id), item => item.Name == "Лисички");
    }

    [Fact]
    public async Task Opens_and_closes_a_group()
    {
        var group = server.AddGroup("Животные");
        Assert.Equal(AddressCheck.Taken, await groups.CheckAddress(group.ChatId, "koty"));
        Assert.Equal(AddressCheck.Invalid, await groups.CheckAddress(group.ChatId, "1a"));
        Assert.Equal(AddressCheck.Free, await groups.CheckAddress(group.ChatId, "moi_zveri"));
        await groups.SetAddress(group.ChatId, "moi_zveri");
        Assert.True((await groups.Find(group.ChatId))!.IsOpen);
        await groups.SetAddress(group.ChatId, "");
        Assert.False((await groups.Find(group.ChatId))!.IsOpen);
    }

    [Fact]
    public async Task Turns_an_old_small_group_into_one_with_categories()
    {
        var group = server.AddGroup("Семья");
        (group.Basic, group.Forum) = (true, false);
        var old = group.ChatId;
        var upgraded = await groups.EnableTopics(old);
        Assert.True(upgraded is { HasTopics: true, IsBasic: false });
        Assert.NotEqual(old, upgraded.Id);
        Assert.Equal(upgraded.Id, await groups.Follow(old));
    }

    [Fact]
    public async Task A_missing_group_is_null_but_a_lost_session_is_an_error()
    {
        Assert.Null(await groups.Find(-1_000_000_000_555));
        td.Override = _ => """{"@type":"error","code":401,"message":"Unauthorized"}""";
        await Assert.ThrowsAsync<TdError>(() => groups.Find(-1_000_000_000_555));
    }

    [Theory]
    [InlineData(429, "Too Many Requests: retry after 37", RefusalReason.Busy, 37)]
    [InlineData(400, "FLOOD_WAIT_120", RefusalReason.Busy, 120)]
    [InlineData(400, "Not enough rights to send videos to the chat", RefusalReason.NoRights, 0)]
    [InlineData(403, "CHAT_SEND_DOCS_FORBIDDEN", RefusalReason.NoRights, 0)]
    [InlineData(400, "Have no write access to the chat", RefusalReason.NoRights, 0)]
    [InlineData(400, "TOPIC_CLOSED", RefusalReason.TopicClosed, 0)]
    [InlineData(400, "TOPIC_DELETED", RefusalReason.NoTopic, 0)]
    [InlineData(400, "Chat not found", RefusalReason.NoGroup, 0)]
    [InlineData(400, "CHANNEL_PRIVATE", RefusalReason.NoGroup, 0)]
    [InlineData(401, "Unauthorized", RefusalReason.SignedOut, 0)]
    [InlineData(500, "Request aborted", RefusalReason.Network, 0)]
    [InlineData(400, "MEDIA_INVALID", RefusalReason.Rejected, 0)]
    public void Explains_refusals(int code, string text, RefusalReason reason, int seconds)
    {
        var refusal = Refusal.Of(new TdError(code, text));
        Assert.Equal((reason, seconds), (refusal.Reason, (int)refusal.RetryAfter.TotalSeconds));
    }

    public void Dispose() => Assert.Null(td.Mismatch);
}
