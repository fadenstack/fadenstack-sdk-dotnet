using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text.Json;
using Fadenstack.Auth;
using Fadenstack.Client.Tests;
using Fadenstack.Storage;
using Xunit;

namespace Fadenstack.Agents.Tests;

/// <summary>
/// An app's own folders in a person's folder (sdk 0.3.1-rc.4; the desktop session's Ask 3): the browser lane keeps a person's browser
/// profile, with their site sign-ins, in <c>users/&lt;id&gt;/desktop-browser</c>. "Remove my data" takes it as this app's part, for the
/// identity in use and each ticked one, after the app had the chance to stop its browser; a folder another app names too stays; a
/// link is never followed; a folder in use leaves only itself; the export never carries it (GDPR Art. 17; OWASP ASVS 5.0 V14).
/// u-1 is the identity in use.
/// </summary>
[Collection(PathsCollection.Name)]
public sealed class PersonFoldersTests : IDisposable
{
    private const string Principal = """{"tenant_id":"t-1","user_id":"u-1","agent_id":"a-1","device_id":null}""";
    private const string AppA = "Desktop agent";
    private const string AppB = "Word add-in";
    private const string AgentB = "word-assistant";
    private const string Browser = "desktop-browser";
    private readonly string _temporary = Path.Combine(Path.GetTempPath(), "faden-person-folders-" + Guid.NewGuid().ToString("N"));

    public PersonFoldersTests()
    {
        FadenstackPaths.RootForTests = _temporary;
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

    private static FadenstackAgent AgentA(Func<HostDataRemoval, CancellationToken, Task>? before = null, params string[] folders) =>
        FadenstackAgent.CreateBuilder()
            .UseServer(new Uri("https://faden.test"), new StaticTokenProvider("agent-token"),
                o => o.HttpClient = new HttpClient(new Gateway { Principal = Principal }.Server))
            .UseAgent(Gateway.Slug)
            .DescribeApp(new AppDescription { Name = AppA, Version = "1.0" })
            .UsePersonFolders(folders.Length == 0 ? new[] { Browser } : folders, before)
            .Build();

    private static string User(string user, params string[] parts) => Path.Combine(new[] { FadenstackPaths.UserFolder(user) }.Concat(parts).ToArray());

    /// <summary>A browser profile in a person's folder: a cookie file and a nested folder.</summary>
    private static string Profile(string user, string name = Browser)
    {
        var folder = Directory.CreateDirectory(User(user, name, "Default")).FullName;
        File.WriteAllText(Path.Combine(folder, "Cookies"), "site sign-ins");
        return User(user, name);
    }

    private static void Chats(string user, string agent, int count)
    {
        var folder = Directory.CreateDirectory(User(user, "sessions", FadenstackPaths.SafeName(agent))).FullName;
        for (var i = 0; i < count; i++)
        {
            File.WriteAllText(Path.Combine(folder, $"s{i}.jsonl"), "{}\n");
        }
    }

    /// <summary>App B on the same person, so this app's removal leaves the shared data and takes only this app's part.</summary>
    private static void OtherApp(string user, params string[] folders)
    {
        Chats(user, AgentB, 2);
        MyDataApps.TryRecord(FadenstackPaths.UserFolder(user), AppB, AgentB, DateTimeOffset.UtcNow, personFolders: folders);
    }

    private static JsonElement Record(string user, string app) =>
        JsonDocument.Parse(SecretProtection.ReadShared(MyDataApps.PathOf(FadenstackPaths.UserFolder(user), app))).RootElement;

    // ---- the names -------------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("desktop-browser")]
    [InlineData("Office_cache-2")]
    [InlineData("a")]
    public void A_single_name_of_the_allowed_letters_may_be_a_person_folder(string name) =>
        Assert.Equal(new[] { name }, PersonFolders.Check(new[] { name }));

    [Theory]
    [InlineData("")]
    [InlineData("..")]
    [InlineData(".")]
    [InlineData("a/b")]
    [InlineData(@"a\b")]
    [InlineData("c:x")]
    [InlineData("profile.old")]
    [InlineData("two words")]
    [InlineData("CON")]
    [InlineData("nul")]
    [InlineData("sessions")]
    [InlineData("Approvals")]
    [InlineData("KEYS")]
    [InlineData("apps")]
    [InlineData("mcp")]
    [InlineData("provenance")]
    [InlineData("users")]
    public void A_path_a_dot_a_device_name_or_one_of_the_sdks_own_folders_is_refused(string name) =>
        Assert.Throws<ArgumentException>(() => PersonFolders.Check(new[] { name }));

    [Fact]
    public void A_name_too_long_a_repeat_or_too_many_names_are_refused()
    {
        Assert.Throws<ArgumentException>(() => PersonFolders.Check(new[] { new string('a', 65) }));
        Assert.Throws<ArgumentException>(() => PersonFolders.Check(new[] { "desktop-browser", "Desktop-Browser" }));
        Assert.Throws<ArgumentException>(() => PersonFolders.Check(Enumerable.Range(0, 17).Select(i => "f" + i)));
        Assert.Throws<ArgumentException>(() => FadenstackAgent.CreateBuilder().UsePersonFolders(new[] { "../x" }));
    }

    // ---- the record and the path -------------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_apps_record_names_its_folders_at_every_start_and_PersonFolder_gives_the_identitys_path()
    {
        using var agent = AgentA();
        Assert.Null(agent.PersonFolder(Browser)); // before the start no person is known

        await agent.StartAsync();

        Assert.Equal(new[] { Browser }, Record(Gateway.Kept("u-1"), AppA).GetProperty("personFolders").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(User(Gateway.Kept("u-1"), Browser), agent.PersonFolder(Browser));
        Assert.Equal(User(Gateway.Kept("u-1"), Browser), agent.PersonFolder("DESKTOP-browser")); // the declared spelling
        Assert.False(Directory.Exists(User(Gateway.Kept("u-1"), Browser))); // nothing is created
        Assert.Throws<ArgumentException>(() => agent.PersonFolder("other"));
    }

    // ---- the removal ---------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task This_apps_removal_takes_its_folder_and_leaves_what_the_other_app_uses()
    {
        using var agent = AgentA();
        await agent.StartAsync();
        Profile(Gateway.Kept("u-1"));
        Chats(Gateway.Kept("u-1"), Gateway.Slug, 2);
        OtherApp(Gateway.Kept("u-1"));

        var deletion = await agent.DeleteMyDataAsync(DataScope.ThisApp);

        Assert.True(deletion.SharedDataKept);
        Assert.False(Directory.Exists(User(Gateway.Kept("u-1"), Browser)));
        Assert.Equal(0, MyDataApps.Chats(FadenstackPaths.UserFolder(Gateway.Kept("u-1")), new[] { Gateway.Slug }));
        Assert.Equal(2, MyDataApps.Chats(FadenstackPaths.UserFolder(Gateway.Kept("u-1")), new[] { AgentB }));
        Assert.Equal(0, deletion.PersonFoldersLeft);
    }

    [Fact]
    public async Task A_folder_another_apps_record_names_too_stays_with_this_apps_removal()
    {
        using var agent = AgentA();
        await agent.StartAsync();
        Profile(Gateway.Kept("u-1"));
        OtherApp(Gateway.Kept("u-1"), Browser);

        await agent.DeleteMyDataAsync(DataScope.ThisApp);

        Assert.True(File.Exists(User(Gateway.Kept("u-1"), Browser, "Default", "Cookies")));
    }

    [Fact]
    public async Task A_ticked_identity_loses_the_folder_its_record_names_and_the_one_the_app_declares_now()
    {
        using var agent = AgentA(null, Browser, "desktop-cache");
        await agent.StartAsync();
        Chats("u-2", Gateway.Slug, 1);
        MyDataApps.TryRecord(FadenstackPaths.UserFolder("u-2"), AppA, Gateway.Slug, DateTimeOffset.UtcNow, personFolders: new[] { "desktop-old" });
        OtherApp("u-2");
        Profile("u-2");
        Profile("u-2", "desktop-old");
        var ticked = Assert.Single(await agent.MyDataIdentitiesAsync(DataScope.ThisApp));

        var deletion = await agent.DeleteMyDataAsync(DataScope.ThisApp, new[] { ticked });

        Assert.Equal(1, deletion.OtherIdentitiesRemoved);
        Assert.False(Directory.Exists(User("u-2", Browser))); // declared now, not in the old record
        Assert.False(Directory.Exists(User("u-2", "desktop-old"))); // named by the identity's record
        Assert.Equal(2, MyDataApps.Chats(FadenstackPaths.UserFolder("u-2"), new[] { AgentB })); // app B's stays
    }

    [Fact]
    public async Task The_hook_runs_before_anything_goes_and_hears_the_scope_and_the_ticked_identities()
    {
        HostDataRemoval? heard = null;
        var stillThere = false;
        using var agent = AgentA((removal, _) =>
        {
            heard = removal;
            stillThere = Directory.Exists(User(Gateway.Kept("u-1"), Browser)) && MyDataApps.Chats(FadenstackPaths.UserFolder(Gateway.Kept("u-1")), null) == 2;
            return Task.CompletedTask;
        });
        await agent.StartAsync();
        Profile(Gateway.Kept("u-1"));
        Chats(Gateway.Kept("u-1"), Gateway.Slug, 2);
        Chats("u-2", Gateway.Slug, 1);
        MyDataApps.TryRecord(FadenstackPaths.UserFolder("u-2"), AppA, Gateway.Slug, DateTimeOffset.UtcNow);
        var ticked = Assert.Single(await agent.MyDataIdentitiesAsync(DataScope.ThisApp));

        await agent.DeleteMyDataAsync(DataScope.ThisApp, new[] { ticked });

        Assert.True(stillThere);
        Assert.Equal(DataScope.ThisApp, heard!.Scope);
        Assert.Equal(new[] { "u-2" }, heard.OtherIdentities.Select(i => i.Folder));
        Assert.False(Directory.Exists(User(Gateway.Kept("u-1"), Browser)));
    }

    [Fact]
    public async Task When_the_hook_throws_nothing_is_removed_and_the_caller_gets_the_exception()
    {
        using var agent = AgentA((_, _) => throw new InvalidOperationException("the browser did not stop"));
        await agent.StartAsync();
        Profile(Gateway.Kept("u-1"));
        Chats(Gateway.Kept("u-1"), Gateway.Slug, 2);

        await Assert.ThrowsAsync<InvalidOperationException>(() => agent.DeleteMyDataAsync(DataScope.AllApps));

        Assert.True(File.Exists(User(Gateway.Kept("u-1"), Browser, "Default", "Cookies")));
        Assert.Equal(2, MyDataApps.Chats(FadenstackPaths.UserFolder(Gateway.Kept("u-1")), null));
    }

    [Fact]
    public async Task A_cancelled_removal_removes_nothing_and_ends_in_the_cancellation()
    {
        using var agent = AgentA((_, token) => Task.Delay(Timeout.Infinite, token));
        await agent.StartAsync();
        Profile(Gateway.Kept("u-1"));
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => agent.DeleteMyDataAsync(DataScope.ThisApp, cancel.Token));

        Assert.True(Directory.Exists(User(Gateway.Kept("u-1"), Browser)));
    }

    [Fact]
    public async Task A_link_in_place_of_the_folder_goes_and_what_it_points_to_stays()
    {
        using var agent = AgentA();
        await agent.StartAsync();
        OtherApp(Gateway.Kept("u-1"));
        var outside = Directory.CreateDirectory(Path.Combine(_temporary, "outside")).FullName;
        File.WriteAllText(Path.Combine(outside, "keep.txt"), "not the person's");
        Directory.CreateDirectory(FadenstackPaths.UserFolder(Gateway.Kept("u-1")));
        Link(User(Gateway.Kept("u-1"), Browser), outside);

        var deletion = await agent.DeleteMyDataAsync(DataScope.ThisApp);

        Assert.False(Directory.Exists(User(Gateway.Kept("u-1"), Browser)));
        Assert.True(File.Exists(Path.Combine(outside, "keep.txt")));
        Assert.Equal(0, deletion.PersonFoldersLeft);
    }

    [Theory]
    [InlineData(DataScope.AllApps)]
    [InlineData(DataScope.ThisApp)]
    public async Task A_link_deep_in_the_persons_folder_goes_by_itself_and_the_rest_of_the_removal_runs(DataScope scope)
    {
        // The App Session's case (rc.1): users/<id>/skills/linked a junction to a folder outside. Directory.Delete with recursion
        // took the link, then threw, and left the rest of the person's folder.
        using var agent = AgentA();
        await agent.StartAsync();
        Chats(Gateway.Kept("u-1"), Gateway.Slug, 2);
        var outside = Directory.CreateDirectory(Path.Combine(_temporary, "outside", "docs")).FullName;
        File.WriteAllText(Path.Combine(outside, "private.txt"), "not Fadenstack's");
        Directory.CreateDirectory(User(Gateway.Kept("u-1"), "skills", "notes"));
        File.WriteAllText(User(Gateway.Kept("u-1"), "skills", "notes", "SKILL.md"), "Short sentences.");
        Link(User(Gateway.Kept("u-1"), "skills", "linked"), outside);

        var deletion = await agent.DeleteMyDataAsync(scope);

        Assert.True(File.Exists(Path.Combine(outside, "private.txt"))); // what the link leads to stays
        Assert.False(Directory.Exists(User(Gateway.Kept("u-1"), "skills")));
        Assert.Equal(0, deletion.PersonFoldersLeft);
        Assert.Equal(0, MyDataApps.Chats(FadenstackPaths.UserFolder(Gateway.Kept("u-1")), new[] { Gateway.Slug }));
        if (scope == DataScope.AllApps)
        {
            Assert.False(Directory.Exists(FadenstackPaths.UserFolder(Gateway.Kept("u-1"))));
        }
    }

    [Fact]
    public void A_folder_delete_never_enters_a_link_at_any_depth_and_takes_the_rest()
    {
        var outside = Directory.CreateDirectory(Path.Combine(_temporary, "outside-deep")).FullName;
        File.WriteAllText(Path.Combine(outside, "keep.txt"), "not the person's");
        var folder = User("u-1", "a");
        Directory.CreateDirectory(Path.Combine(folder, "b", "c"));
        File.WriteAllText(Path.Combine(folder, "b", "c", "chat.jsonl"), "{}");
        Link(Path.Combine(folder, "b", "c", "deep"), outside);
        Link(Path.Combine(folder, "top"), outside);

        Assert.True(FadenstackPaths.DeleteUnderData(folder));

        Assert.False(Directory.Exists(folder));
        Assert.True(File.Exists(Path.Combine(outside, "keep.txt")));
    }

    [Fact]
    public async Task A_folder_in_use_stays_alone_and_is_counted_while_the_rest_of_the_removal_goes()
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return; // elsewhere an open file does not keep its folder
        }
        using var agent = AgentA();
        await agent.StartAsync();
        var profile = Profile(Gateway.Kept("u-1"));
        Chats(Gateway.Kept("u-1"), Gateway.Slug, 2);
        OtherApp(Gateway.Kept("u-1"));
        DataDeletion thisApp, all;
        using (new FileStream(Path.Combine(profile, "Default", "Cookies"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            thisApp = await agent.DeleteMyDataAsync(DataScope.ThisApp);
            Assert.Equal(0, MyDataApps.Chats(FadenstackPaths.UserFolder(Gateway.Kept("u-1")), new[] { Gateway.Slug }));
            all = await agent.DeleteMyDataAsync(DataScope.AllApps);
        }

        Assert.Equal(1, thisApp.PersonFoldersLeft);
        Assert.Equal(1, all.PersonFoldersLeft);
        Assert.Equal(0, MyDataApps.Chats(FadenstackPaths.UserFolder(Gateway.Kept("u-1")), null)); // app B's chats went with "Remove all"
        Assert.Equal(new[] { Browser }, Directory.EnumerateFileSystemEntries(FadenstackPaths.UserFolder(Gateway.Kept("u-1"))).Select(Path.GetFileName));

        var again = await agent.DeleteMyDataAsync(DataScope.AllApps); // closed: it goes now
        Assert.Equal(0, again.PersonFoldersLeft);
        Assert.False(Directory.Exists(FadenstackPaths.UserFolder(Gateway.Kept("u-1"))));
    }

    // ---- the export -------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_export_never_carries_an_apps_folder_and_its_README_names_it()
    {
        using var agent = AgentA();
        await agent.StartAsync();
        Profile(Gateway.Kept("u-1"));
        Chats(Gateway.Kept("u-1"), Gateway.Slug, 1);

        foreach (var scope in new[] { DataScope.ThisApp, DataScope.AllApps })
        {
            using var zipped = new MemoryStream();
            await agent.ExportMyDataAsync(zipped, scope);
            using var zip = new ZipArchive(new MemoryStream(zipped.ToArray()), ZipArchiveMode.Read);
            Assert.DoesNotContain(zip.Entries, e => e.FullName.StartsWith(Browser, StringComparison.OrdinalIgnoreCase) || e.FullName.Contains("Cookies"));
            using var readme = new StreamReader(zip.GetEntry("README.txt")!.Open());
            var text = await readme.ReadToEndAsync();
            Assert.Contains(Browser + "/", text);
            Assert.DoesNotContain("Default/Cookies", text); // named as a folder, not file by file
        }
    }

    [Fact]
    public async Task A_folder_the_app_marks_for_the_export_goes_in_as_its_files_and_the_profile_still_never_does()
    {
        // The desktop's site list and lane switches (owner, 21 Nov): the person's own settings, so "Export my data" carries them.
        using var agent = FadenstackAgent.CreateBuilder()
            .UseServer(new Uri("https://faden.test"), new StaticTokenProvider("agent-token"),
                o => o.HttpClient = new HttpClient(new Gateway { Principal = Principal }.Server))
            .UseAgent(Gateway.Slug)
            .DescribeApp(new AppDescription { Name = AppA, Version = "1.0" })
            .UsePersonFolders(new[] { new AppFolder(Browser), new AppFolder("desktop-lanes", InExport: true) })
            .Build();
        await agent.StartAsync();
        Profile(Gateway.Kept("u-1"));
        Directory.CreateDirectory(User(Gateway.Kept("u-1"), "desktop-lanes"));
        File.WriteAllText(User(Gateway.Kept("u-1"), "desktop-lanes", "lanes.json"), """{"sites":["intranet.example"],"browser":true}""");
        File.WriteAllBytes(User(Gateway.Kept("u-1"), "desktop-lanes", "huge.bin"), new byte[1024 * 1024 + 1]);
        Assert.Equal(new[] { "desktop-lanes" }, Record(Gateway.Kept("u-1"), AppA).GetProperty("exportedFolders").EnumerateArray().Select(e => e.GetString()));

        foreach (var scope in new[] { DataScope.ThisApp, DataScope.AllApps })
        {
            using var zipped = new MemoryStream();
            await agent.ExportMyDataAsync(zipped, scope);
            using var zip = new ZipArchive(new MemoryStream(zipped.ToArray()), ZipArchiveMode.Read);
            using (var lanes = new StreamReader(zip.GetEntry("desktop-lanes/lanes.json")!.Open()))
            {
                Assert.Contains("intranet.example", await lanes.ReadToEndAsync());
            }
            Assert.Null(zip.GetEntry("desktop-lanes/huge.bin")); // over the size limit: named as left
            Assert.DoesNotContain(zip.Entries, e => e.FullName.StartsWith(Browser, StringComparison.OrdinalIgnoreCase));
            using var readme = new StreamReader(zip.GetEntry("README.txt")!.Open());
            var text = await readme.ReadToEndAsync();
            Assert.Contains("- desktop-lanes/: what an app keeps for you", text);
            Assert.Contains(Browser + "/", text);
            Assert.Contains("desktop-lanes/huge.bin", text);
        }
        await agent.DeleteMyDataAsync(DataScope.ThisApp);
        Assert.False(Directory.Exists(User(Gateway.Kept("u-1"), "desktop-lanes"))); // exported or not, the removal takes it
    }

    /// <summary>A junction on Windows (mklink /J, no rights needed), a symbolic link elsewhere.</summary>
    private static void Link(string link, string target)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
#if NET
            Directory.CreateSymbolicLink(link, target);
            return;
#else
            throw new PlatformNotSupportedException("The net48 tests run on Windows.");
#endif
        }
        using var mklink = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
        })!;
        mklink.WaitForExit();
        Assert.True(mklink.ExitCode == 0, mklink.StandardError.ReadToEnd());
    }
}
