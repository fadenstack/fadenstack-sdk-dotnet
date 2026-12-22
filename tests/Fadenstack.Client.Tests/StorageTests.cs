using System.Text.Json;
using Fadenstack.Http;
using Fadenstack.Models;
using Fadenstack.Storage;
using Xunit;

namespace Fadenstack.Client.Tests;

/// <summary>
/// The tests that point <see cref="FadenstackPaths"/> at a temporary folder run alone: the roots are process-wide, and a
/// test running beside them would put its files there.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class PathsCollection
{
    public const string Name = "FadenstackPaths";
}

/// <summary>Where the SDK keeps things (<see cref="FadenstackPaths"/>) and who the agent's user is (<see cref="AgentPrincipal"/>).</summary>
[Collection(PathsCollection.Name)]
public class StorageTests : IDisposable
{
    private readonly string _temporary = Path.Combine(Path.GetTempPath(), "faden-paths-" + Guid.NewGuid());

    public void Dispose()
    {
        FadenstackPaths.RootForTests = null;
        if (Directory.Exists(_temporary))
        {
            Directory.Delete(_temporary, true);
        }
    }

    private static FadenstackPaths.Roots Windows() => FadenstackPaths.Resolve(FadenstackPaths.Os.Windows, _ => null, f => f switch
    {
        Environment.SpecialFolder.LocalApplicationData => @"C:\Users\ann\AppData\Local",
        Environment.SpecialFolder.ApplicationData => @"C:\Users\ann\AppData\Roaming",
        Environment.SpecialFolder.CommonApplicationData => @"C:\ProgramData",
        Environment.SpecialFolder.UserProfile => @"C:\Users\ann",
        _ => "",
    });

    private static FadenstackPaths.Roots Unix(FadenstackPaths.Os os, params (string Name, string Value)[] variables) =>
        FadenstackPaths.Resolve(os, name => variables.Where(v => v.Name == name).Select(v => v.Value).FirstOrDefault(), _ => "");

    [Fact]
    public void Windows_keeps_data_local_and_preferences_roaming()
    {
        var roots = Windows();
        var data = Path.Combine(@"C:\Users\ann\AppData\Local", "Fadenstack");
        Assert.Equal(data, roots.Data);
        Assert.Equal(Path.Combine(@"C:\Users\ann\AppData\Roaming", "Fadenstack"), roots.Settings);
        Assert.Equal(Path.Combine(data, "logs"), roots.Logs);
    }

    [Fact]
    public void MacOS_uses_application_support_and_library_logs()
    {
        var roots = Unix(FadenstackPaths.Os.MacOs, ("HOME", "/Users/ann"));
        var data = Path.Combine("/Users/ann", "Library", "Application Support", "Fadenstack");
        Assert.Equal(data, roots.Data);
        Assert.Equal(data, roots.Settings);
        Assert.Equal(Path.Combine("/Users/ann", "Library", "Logs", "Fadenstack"), roots.Logs);
    }

    [Fact]
    public void Linux_uses_the_home_defaults_without_xdg_variables()
    {
        var roots = Unix(FadenstackPaths.Os.Unix, ("HOME", "/home/ann"));
        Assert.Equal(Path.Combine("/home/ann", ".local", "share", "Fadenstack"), roots.Data);
        Assert.Equal(Path.Combine("/home/ann", ".config", "Fadenstack"), roots.Settings);
        Assert.Equal(Path.Combine("/home/ann", ".local", "state", "Fadenstack", "logs"), roots.Logs);
    }

    [Fact]
    public void Linux_follows_absolute_xdg_variables_and_ignores_relative_ones()
    {
        var set = Unix(FadenstackPaths.Os.Unix, ("HOME", "/home/ann"), ("XDG_DATA_HOME", "/srv/data"),
            ("XDG_CONFIG_HOME", "/srv/config"), ("XDG_STATE_HOME", "/srv/state"));
        Assert.Equal(Path.Combine("/srv/data", "Fadenstack"), set.Data);
        Assert.Equal(Path.Combine("/srv/config", "Fadenstack"), set.Settings);
        Assert.Equal(Path.Combine("/srv/state", "Fadenstack", "logs"), set.Logs);

        var relative = Unix(FadenstackPaths.Os.Unix, ("HOME", "/home/ann"), ("XDG_DATA_HOME", "data"),
            ("XDG_CONFIG_HOME", ""), ("XDG_STATE_HOME", "state/x"));
        Assert.Equal(Unix(FadenstackPaths.Os.Unix, ("HOME", "/home/ann")), relative);
    }

    [Fact]
    public void No_root_lies_in_a_machine_wide_folder()
    {
        var all = new[]
        {
            (Windows(), @"C:\Users\ann"),
            (Unix(FadenstackPaths.Os.MacOs, ("HOME", "/Users/ann")), "/Users/ann"),
            (Unix(FadenstackPaths.Os.Unix, ("HOME", "/home/ann")), "/home/ann"),
        };
        foreach (var (roots, home) in all)
        {
            foreach (var root in new[] { roots.Data, roots.Settings, roots.Logs })
            {
                Assert.StartsWith(home, root);
                Assert.DoesNotContain("ProgramData", root);
            }
        }
    }

    [Fact]
    public void A_user_and_the_logs_get_their_own_sanitised_folders()
    {
        FadenstackPaths.RootForTests = _temporary;
        var sessions = FadenstackPaths.User("../u:1", "sessions");
        Assert.Equal(Path.Combine(_temporary, "data", "users", FadenstackPaths.UserSegment("../u:1"), "sessions"), sessions);
        Assert.EndsWith(".___u_1", FadenstackPaths.UserSegment("../u:1"));
        Assert.True(Directory.Exists(sessions));
        Assert.NotEqual(FadenstackPaths.User("u-2", "sessions"), FadenstackPaths.User("u-1", "sessions"));

        Assert.Equal(Path.Combine(_temporary, "logs"), FadenstackPaths.Logs(null));
        Assert.Equal(Path.Combine(_temporary, "logs", "u-1"), FadenstackPaths.Logs("u-1"));
        Assert.Equal(Path.Combine(_temporary, "data", "tokens"), FadenstackPaths.Data("tokens"));
        Assert.Equal(Path.Combine(_temporary, "data", "tokens"), Auth.SecretProtection.DataDirectory("tokens"));
        Assert.Equal("_", FadenstackPaths.SafeName(""));
    }

    [Fact]
    public void An_apps_tests_keep_every_root_in_their_own_folder_until_the_scope_ends()
    {
        var before = (FadenstackPaths.DataRoot, FadenstackPaths.SettingsRoot, FadenstackPaths.LogRoot);

        using (FadenstackPaths.UseRootForTests(_temporary))
        {
            Assert.Equal(Path.Combine(_temporary, "data"), FadenstackPaths.DataRoot);
            Assert.Equal(Path.Combine(_temporary, "settings"), FadenstackPaths.SettingsRoot);
            Assert.Equal(Path.Combine(_temporary, "logs"), FadenstackPaths.LogRoot);
            Assert.StartsWith(_temporary, FadenstackPaths.User("standalone", "preferences"));
            using (FadenstackPaths.UseRootForTests(Path.Combine(_temporary, "inner")))
            {
                Assert.Equal(Path.Combine(_temporary, "inner", "data"), FadenstackPaths.DataRoot);
            }
            Assert.Equal(Path.Combine(_temporary, "data"), FadenstackPaths.DataRoot); // the outer scope again
        }

        Assert.Equal(before, (FadenstackPaths.DataRoot, FadenstackPaths.SettingsRoot, FadenstackPaths.LogRoot));
        Assert.Throws<ArgumentException>(() => FadenstackPaths.UseRootForTests("relative"));
        Assert.Throws<ArgumentException>(() => FadenstackPaths.UseRootForTests(" "));
    }

    [Theory]
    [InlineData("u-1", "u-1")]
    [InlineData("u:1", "u_1")]
    [InlineData("a\\b/c", "a_b_c")]
    [InlineData("*?\"<>|", "______")]
    [InlineData("tab\there", "tab_here")]
    [InlineData("../up", "___up")]
    [InlineData("name ", "name_")]
    [InlineData("CON", "_CON")]
    [InlineData("nul", "_nul")]
    [InlineData("com7", "_com7")]
    [InlineData("CONSOLE", "CONSOLE")]
    [InlineData("con.txt", "con_txt")]
    [InlineData("Zoë Müller", "Zoë Müller")]
    public void A_name_is_cleaned_the_same_way_on_every_os(string name, string expected)
    {
        Assert.Equal(expected, FadenstackPaths.SafeName(name));
    }

    private static AgentProfile Profile(string json) => JsonSerializer.Deserialize<AgentProfile>(json, FadenstackJson.Options)!;

    [Fact]
    public void The_principal_is_read_from_the_profile()
    {
        var principal = Profile("""{"principal":{"tenant_id":"t-1","user_id":"u-1","agent_id":"a-1","device_id":"d-1"}}""").Principal;
        Assert.Equal(new AgentPrincipal { TenantId = "t-1", UserId = "u-1", AgentId = "a-1", DeviceId = "d-1" }, principal);
        Assert.Null(Profile("""{"principal":{"tenant_id":"t-1","user_id":"u-1","agent_id":"a-1"}}""").Principal!.DeviceId);
    }

    [Theory]
    [InlineData("""{}""")]
    [InlineData("""{"principal":null}""")]
    [InlineData("""{"principal":"u-1"}""")]
    [InlineData("""{"principal":{"tenant_id":"t-1","agent_id":"a-1"}}""")]
    [InlineData("""{"principal":{"tenant_id":"t-1","user_id":"","agent_id":"a-1"}}""")]
    [InlineData("""{"principal":{"tenant_id":"t-1","user_id":7,"agent_id":"a-1"}}""")]
    public void Without_a_complete_principal_there_is_none(string json) => Assert.Null(Profile(json).Principal);

    [Theory]
    [InlineData("""{"local_retention":{"max_age_days":30,"max_sessions":10}}""", 30, 10)]
    [InlineData("""{"local_retention":{"max_age_days":30}}""", 30, null)]
    [InlineData("""{"local_retention":{"max_age_days":0,"max_sessions":7}}""", null, 7)]
    [InlineData("""{"local_retention":{"max_age_days":"30","max_sessions":-1}}""", null, null)]
    [InlineData("""{"local_retention":{"max_sessions":2.5}}""", null, null)]
    public void The_local_retention_keeps_only_positive_whole_numbers(string json, int? days, int? sessions)
    {
        var retention = Profile(json).LocalRetention;
        Assert.Equal((days, sessions), (retention?.MaxAgeDays, retention?.MaxSessions));
    }

    [Theory]
    [InlineData("""{}""")]
    [InlineData("""{"local_retention":null}""")]
    [InlineData("""{"local_retention":"30"}""")]
    [InlineData("""{"local_retention":{}}""")]
    public void Without_a_usable_local_retention_there_is_none(string json) => Assert.Null(Profile(json).LocalRetention);
}
