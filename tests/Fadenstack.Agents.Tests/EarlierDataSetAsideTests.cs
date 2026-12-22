using Fadenstack.Auth;
using Fadenstack.Client.Tests;
using Fadenstack.Storage;
using Xunit;

namespace Fadenstack.Agents.Tests;

/// <summary>The notice that earlier data was set aside: true after start while the flag is there, false once the app acknowledged it, and on the next start.</summary>
[Collection(PathsCollection.Name)]
public sealed class EarlierDataSetAsideTests : IDisposable
{
    private const string Principal = """{"tenant_id":"t-1","user_id":"u-1","agent_id":"a-1","device_id":null}""";
    private readonly string _temporary = Path.Combine(Path.GetTempPath(), "faden-set-aside-" + Guid.NewGuid().ToString("N"));

    public EarlierDataSetAsideTests()
    {
        FadenstackPaths.RootForTests = _temporary;
        PersonFolderPreparer.ResetForTests();
        SecretProtection.ResetForTests();
        SecretProtection.Use(new FakeEncryptingProtector());
    }

    public void Dispose()
    {
        SecretProtection.ResetForTests();
        FadenstackPaths.RootForTests = null;
        if (Directory.Exists(_temporary))
        {
            Directory.Delete(_temporary, true);
        }
    }

    private static FadenstackAgent NewAgent(string app = "Word add-in") => FadenstackAgent.CreateBuilder()
        .UseServer(new Uri("https://faden.test"), new StaticTokenProvider("agent-token"),
            o => o.HttpClient = new HttpClient(new Gateway { Principal = Principal }.Server))
        .UseAgent(Gateway.Slug)
        .DescribeApp(new AppDescription { Name = app, Version = "1.0" })
        .Build();

    private static void SharedEarlierFolder()
    {
        var folder = Path.Combine(FadenstackPaths.DataRoot, "users", "u-1");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "older.txt"), "older");
        File.WriteAllText(Path.Combine(folder, "shared-folder.marker"), "marker");
    }

    private static async Task<bool> ShownAtStartAsync(string app, bool sayOk = false)
    {
        PersonFolderPreparer.ResetForTests(); // each start is another process
        using var agent = NewAgent(app);
        await agent.StartAsync();
        var shown = agent.EarlierDataSetAside;
        if (sayOk)
        {
            agent.AcknowledgeEarlierDataSetAside();
            Assert.False(agent.EarlierDataSetAside);
        }
        return shown;
    }

    [Fact]
    public async Task Each_app_shows_the_notice_until_the_person_says_OK_in_that_app()
    {
        // One person, two apps on the device (the case of 26 Dec: Desktop and Office). An OK in one never answers for the other.
        SharedEarlierFolder();

        Assert.True(await ShownAtStartAsync("Desktop", sayOk: true));
        Assert.False(await ShownAtStartAsync("Desktop"));
        Assert.True(await ShownAtStartAsync("Word add-in"));
        Assert.True(await ShownAtStartAsync("Word add-in", sayOk: true));
        Assert.False(await ShownAtStartAsync("Word add-in"));
        Assert.False(await ShownAtStartAsync("Desktop"));
    }

    [Fact]
    public async Task Once_Remove_my_data_took_what_was_set_aside_no_app_tells_of_it()
    {
        SharedEarlierFolder();
        Assert.True(await ShownAtStartAsync("Word add-in")); // another app uses the person's data: Desktop's removal keeps the shared part
        Assert.True(await ShownAtStartAsync("Desktop"));
        PersonFolderPreparer.ResetForTests();
        using (var agent = NewAgent("Desktop"))
        {
            await agent.StartAsync();
            var aside = (await agent.MyDataIdentitiesAsync(DataScope.ThisApp)).Where(i => i.IsSetAside).ToList();
            Assert.NotEmpty(aside);
            var deletion = await agent.DeleteMyDataAsync(DataScope.ThisApp, aside);
            Assert.True(deletion.SharedDataKept); // the notice flag stays with the shared data
            Assert.False(agent.EarlierDataSetAside);
        }

        Assert.False(await ShownAtStartAsync("Word add-in"));
    }

    [Fact]
    public async Task The_notice_is_true_until_it_is_acknowledged_and_false_on_the_next_start()
    {
        var folder = Path.Combine(FadenstackPaths.DataRoot, "users", "u-1");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "older.txt"), "older");
        File.WriteAllText(Path.Combine(folder, "shared-folder.marker"), "marker");
        using (var agent = NewAgent())
        {
            await agent.StartAsync();

            Assert.True(agent.EarlierDataSetAside);
            Assert.True(agent.EarlierDataSetAside);
            agent.AcknowledgeEarlierDataSetAside();
            Assert.False(agent.EarlierDataSetAside);
            agent.AcknowledgeEarlierDataSetAside(); // gone already: no error
        }
        Assert.Equal("older", File.ReadAllText(Directory.GetFiles(Path.Combine(FadenstackPaths.DataRoot, "users"), "older.txt", SearchOption.AllDirectories).Single()));

        PersonFolderPreparer.ResetForTests();
        using var next = NewAgent();
        await next.StartAsync();
        Assert.False(next.EarlierDataSetAside);
    }

    [Fact]
    public async Task The_notice_stays_true_at_the_next_start_when_it_was_not_acknowledged()
    {
        var folder = Path.Combine(FadenstackPaths.DataRoot, "users", "u-1");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "shared-folder.marker"), "marker");
        using (var agent = NewAgent())
        {
            await agent.StartAsync();
            Assert.True(agent.EarlierDataSetAside);
        }

        PersonFolderPreparer.ResetForTests();
        using var next = NewAgent();
        await next.StartAsync();
        Assert.True(next.EarlierDataSetAside);
    }

    [Fact]
    public async Task Nothing_set_aside_means_no_notice()
    {
        using var agent = NewAgent();
        await agent.StartAsync();
        Assert.False(agent.EarlierDataSetAside);
    }
}
