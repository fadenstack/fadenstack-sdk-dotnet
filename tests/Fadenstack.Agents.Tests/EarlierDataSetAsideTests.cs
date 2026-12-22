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

    private static FadenstackAgent NewAgent() => FadenstackAgent.CreateBuilder()
        .UseServer(new Uri("https://faden.test"), new StaticTokenProvider("agent-token"),
            o => o.HttpClient = new HttpClient(new Gateway { Principal = Principal }.Server))
        .UseAgent(Gateway.Slug)
        .DescribeApp(new AppDescription { Name = "Word add-in", Version = "1.0" })
        .Build();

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
