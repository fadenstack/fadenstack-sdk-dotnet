using Fadenstack.Agents;
using Fadenstack.Auth;
using Fadenstack.Endpoints;
using Fadenstack.Mcp;
using Fadenstack.Storage;

namespace Fadenstack.Mcp.Tests;

/// <summary>
/// One list kept by several apps (Word and Excel, Office and the desktop share <c>users/standalone/mcp</c>; Office's windows share
/// one store): no app's change is lost to another's save, and every host's module follows a list changed elsewhere.
/// </summary>
public sealed class McpSharedListTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "faden-mcpshared-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private sealed class Reversing : ISecretProtector
    {
        public bool Encrypts => true;

        public byte[] Protect(byte[] data) => Enumerable.Reverse(data).ToArray();

        public byte[] Unprotect(byte[] data) => Enumerable.Reverse(data).ToArray();
    }

    /// <summary>Another app's store on the same file: a store of its own, as another process has.</summary>
    private McpServerStore App() => new(Path.Combine(_root, "standalone"), new Reversing());

    [Fact]
    public void Two_apps_saving_one_list_keep_both_changes()
    {
        var word = App();
        var excel = App();

        word.Add(McpStoreTests.Program("alpha"));
        excel.Add(McpStoreTests.Program("beta"));

        Assert.Equal(["alpha", "beta"], App().Entries.Select(e => e.Label));
        Assert.Equal(["alpha", "beta"], excel.Entries.Select(e => e.Label));
        Assert.True(word.Reload());
        Assert.Equal(["alpha", "beta"], word.Entries.Select(e => e.Label));
    }

    [Fact]
    public void A_server_removed_by_another_app_does_not_come_back_with_the_next_save()
    {
        var word = App();
        word.Add(McpStoreTests.Program("alpha"));
        word.Add(McpStoreTests.Program("beta"));
        var excel = App();

        Assert.True(excel.Remove("alpha"));
        Assert.True(word.SetEnabled("beta", false));

        var kept = Assert.Single(App().Entries);
        Assert.Equal(("beta", false), (kept.Label, kept.Enabled));
        Assert.Equal(["beta"], word.Entries.Select(e => e.Label));
    }

    [Fact]
    public void A_change_to_a_server_another_app_removed_finds_it_gone()
    {
        var word = App();
        word.Add(McpStoreTests.Program("alpha"));
        App().Remove("alpha");

        Assert.Equal(McpProblem.LabelMissing, word.Update("alpha", McpStoreTests.Program("alpha") with { CallTimeoutSeconds = 30 }).Problem);
        Assert.False(word.SetEnabled("alpha", false));
        Assert.Empty(App().Entries);
    }

    [Fact]
    public void A_label_another_app_took_meanwhile_is_refused()
    {
        var word = App();
        App().Add(McpStoreTests.Program("alpha"));

        Assert.False(word.Add(McpStoreTests.Address("alpha")).IsValid);
        Assert.True(Assert.Single(App().Entries).IsProgram);
    }

    [Fact]
    public void Reading_again_after_the_stores_own_save_finds_nothing_new()
    {
        var word = App();
        word.Add(McpStoreTests.Program("alpha"));
        var changed = 0;
        word.Changed += (_, _) => changed++;

        Assert.False(word.Reload());
        Assert.Equal(0, changed);
    }

    [Fact]
    public void A_list_deleted_by_another_app_is_empty_when_read_again()
    {
        var word = App();
        word.Add(McpStoreTests.Program("alpha"));
        File.Delete(Path.Combine(_root, "standalone", McpServerStore.FileName));

        Assert.True(word.Reload());
        Assert.Empty(word.Entries);
    }

    [Fact]
    public void Reading_again_after_the_persons_data_went_makes_no_folder_and_no_lock_file()
    {
        var word = App();
        word.Add(McpStoreTests.Program("alpha"));
        Directory.Delete(_root, recursive: true);

        Assert.False(word.Reload());
        Assert.False(Directory.Exists(_root));
    }

    [Fact]
    public void Reading_again_without_a_lock_file_reads_the_list_and_makes_none()
    {
        var word = App();
        var excel = App();
        word.Add(McpStoreTests.Program("alpha"));
        word.Add(McpStoreTests.Program("beta"));
        var lockFile = Path.Combine(_root, "standalone", McpServerStore.LockFileName);
        File.Delete(lockFile); // an older app's list, or a removal under way

        Assert.True(excel.Reload());
        Assert.Equal(["alpha", "beta"], excel.Entries.Select(e => e.Label));
        Assert.False(File.Exists(lockFile));
    }

    [Fact]
    public void Reading_again_with_the_lock_file_there_reads_the_list_and_leaves_the_file_as_it_was()
    {
        var word = App();
        var excel = App();
        word.Add(McpStoreTests.Program("alpha"));
        var lockFile = Path.Combine(_root, "standalone", McpServerStore.LockFileName);
        Assert.True(File.Exists(lockFile)); // a reading opens the one that is there: on Linux and macOS sdk 0.3.6 refused that open
#if NET
        UnixFileMode? made = null;
        if (!OperatingSystem.IsWindows())
        {
            made = File.GetUnixFileMode(lockFile);
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, made);
        }
#endif

        Assert.True(excel.Reload());

        Assert.Equal(["alpha"], excel.Entries.Select(e => e.Label));
        Assert.True(File.Exists(lockFile));
#if NET
        if (!OperatingSystem.IsWindows())
            Assert.Equal(made, File.GetUnixFileMode(lockFile));
#endif
    }

    [Fact]
    public async Task A_reading_the_host_began_ends_before_it_is_disposed()
    {
        var rig = new McpRig { Tools = { McpRig.Tool("add", "Adds.", (int a, int b) => a + b) } };
        var shared = App();
        var host = new McpHost(_ => shared, server: e => rig.Server(e.Label));
        host.NewModule();
        await host.UseStandaloneAsync();
        using var reading = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var armed = 1;
        shared.Changed += (_, _) =>
        {
            if (Interlocked.Exchange(ref armed, 0) == 1)
            {
                reading.Set();
                release.Wait(TimeSpan.FromSeconds(10)); // the timer's reading, held in the middle
            }
        };
        try
        {
            App().Add(McpStoreTests.Program("beta")); // another app's save: the host reads the list again on its timer
            Assert.True(reading.Wait(TimeSpan.FromSeconds(10)), "the host reads the list again");

            var disposing = Task.Run(() => host.Dispose());
            await Task.Delay(300);
            Assert.False(disposing.IsCompleted); // the reading has not ended

            release.Set();
            Assert.Same(disposing, await Task.WhenAny(disposing, Task.Delay(TimeSpan.FromSeconds(10))));
        }
        finally
        {
            release.Set();
            host.Dispose();
        }
    }

    [Fact]
    public async Task A_reading_on_the_hosts_timer_that_throws_leaves_the_app_running_and_the_next_change_joins()
    {
        var rig = new McpRig { Tools = { McpRig.Tool("add", "Adds.", (int a, int b) => a + b) } };
        var shared = App();
        using var host = new McpHost(_ => shared, server: e => rig.Server(e.Label));
        host.NewModule();
        await host.UseStandaloneAsync();
        var thrown = 0;
        shared.Changed += (_, _) =>
        {
            // An app's handler that fails inside the timer's reading: left unhandled there, it ended the process (sdk 0.3.6, macOS).
            if (Interlocked.Exchange(ref thrown, 1) == 0)
                throw new InvalidOperationException("an app's handler fails");
        };

        App().Add(McpStoreTests.Program("alpha")); // another app's save: the host reads the list again on its timer
        await McpRig.EventuallyAsync(() => Volatile.Read(ref thrown) == 1, "the host's timer read the list again");
        App().Add(McpStoreTests.Program("beta"));

        await McpRig.EventuallyAsync(() => host.Module!.GetStatus("beta") is not null, "the next change joins the running agent");
    }

    [Fact]
    public void Many_changes_from_two_apps_at_once_lose_none_and_the_lock_file_stays_empty()
    {
        var word = App();
        var excel = App();
        var start = new ManualResetEventSlim();
        var threads = new[] { (word, "w"), (excel, "x") }.Select(p => new Thread(() =>
        {
            start.Wait();
            for (var i = 0; i < 25; i++)
                Assert.True(p.Item1.Add(McpStoreTests.Program($"{p.Item2}-{i}")).IsValid);
        })).ToList();
        threads.ForEach(t => t.Start());

        start.Set();
        threads.ForEach(t => t.Join());

        Assert.Equal(50, App().Entries.Count);
        var lockFile = new FileInfo(Path.Combine(_root, "standalone", McpServerStore.LockFileName));
        Assert.True(lockFile.Exists);
        Assert.Equal(0, lockFile.Length);
    }

    [Fact]
    public async Task A_server_another_app_adds_joins_the_running_agent_and_leaves_with_its_removal()
    {
        var rig = new McpRig { Tools = { McpRig.Tool("add", "Adds.", (int a, int b) => a + b) } };
        using var word = new McpHost(_ => App(), server: e => rig.Server(e.Label));
        using var excel = new McpHost(_ => App(), server: e => rig.Server(e.Label));
        word.NewModule();
        excel.NewModule();
        await word.UseStandaloneAsync();
        await excel.UseStandaloneAsync();

        await excel.AddAsync(McpStoreTests.Program("beta"));
        await McpRig.EventuallyAsync(() => word.Module!.GetStatus("beta") is not null, "Word's module has the server Excel added");
        // The host's rows follow the module on their own turn: under load they may come a moment later.
        await McpRig.EventuallyAsync(() => word.Rows.Select(r => r.Label).SequenceEqual(["beta"]), "Word's rows show the server");

        await excel.SetEnabledAsync("beta", false);
        await McpRig.EventuallyAsync(() => word.Module!.GetStatus("beta")?.State == McpServerState.Off, "Excel's switch holds in Word");

        await excel.RemoveAsync("beta");
        await McpRig.EventuallyAsync(() => word.Module!.GetStatus("beta") is null, "the server leaves Word's module");
        await McpRig.EventuallyAsync(() => word.Rows.Count == 0, "the server leaves Word's rows");
    }

    [Fact]
    public async Task Two_windows_on_one_store_follow_each_other()
    {
        var rig = new McpRig { Tools = { McpRig.Tool("add", "Adds.", (int a, int b) => a + b) } };
        var shared = App();
        using var first = new McpHost(_ => shared, server: e => rig.Server(e.Label));
        using var second = new McpHost(_ => shared, server: e => rig.Server(e.Label));
        first.NewModule();
        second.NewModule();
        await first.UseStandaloneAsync();
        await second.UseStandaloneAsync();

        await second.AddAsync(McpStoreTests.Program("gamma"));

        await McpRig.EventuallyAsync(() => first.Module!.GetStatus("gamma") is not null, "the first window's module has the server");
    }

    [Fact]
    public async Task Reading_again_on_request_brings_the_module_in_line_at_once()
    {
        var rig = new McpRig { Tools = { McpRig.Tool("add", "Adds.", (int a, int b) => a + b) } };
        using var host = new McpHost(_ => App(), server: e => rig.Server(e.Label));
        host.NewModule();
        await host.UseStandaloneAsync();
        App().Add(McpStoreTests.Program("delta"));

        await host.ReloadAsync();

        Assert.NotNull(host.Module!.GetStatus("delta"));
        Assert.Equal(["delta"], host.Rows.Select(r => r.Label));
    }

    [Fact]
    public async Task A_further_own_ai_persons_agent_gets_a_list_of_its_own_from_the_same_call()
    {
        var rig = new McpRig { Tools = { McpRig.Tool("add", "Adds.", (int a, int b) => a + b) } };
        McpServerStore Of(string user) => new(Path.Combine(_root, FadenstackPaths.SafeName(user)), new Reversing());
        using var firstHost = new McpHost(Of, server: e => rig.Server(e.Label));
        using var secondHost = new McpHost(Of, server: e => rig.Server(e.Label));
        using var first = OwnAi(null, firstHost);
        using var second = OwnAi("p-2", secondHost);
        await firstHost.UseStandaloneAsync();
        await firstHost.AddAsync(McpStoreTests.Program("mine")); // there before the second one loads: a wrong list would show it
        await secondHost.UseStandaloneAsync();

        Assert.Equal(["mine"], firstHost.Rows.Select(r => r.Label));
        Assert.Empty(secondHost.Rows);
        Assert.Null(secondHost.Module!.GetStatus("mine"));
        Assert.Empty(Of("standalone:p-2").Entries);
        Assert.Equal(["mine"], Of("standalone").Entries.Select(e => e.Label)); // the first person's list stays the one Office shares
    }

    [Fact]
    public async Task One_persons_servers_never_go_to_another_ones_agent_whichever_comes_first()
    {
        // ASVS 5.0 V8.2.2: refused with a reason, not answered with the first person's list.
        var rig = new McpRig { Tools = { McpRig.Tool("add", "Adds.", (int a, int b) => a + b) } };
        McpServerStore Of(string user) => new(Path.Combine(_root, FadenstackPaths.SafeName(user)), new Reversing());
        Of("standalone").Add(McpStoreTests.Program("mine"));
        using var host = new McpHost(Of, server: e => rig.Server(e.Label));

        var early = host.NewModule();
        await host.UseStandaloneAsync(); // no agent yet: the first person's
        Assert.Throws<InvalidOperationException>(() => OwnAi("p-2", early));
        using var first = OwnAi(null, early);

        using var second = OwnAi("p-2", host); // a new module: the host moves on to another person
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.UseUserAsync("standalone"));
        Assert.Null(host.Module!.GetStatus("mine"));
        await host.UseStandaloneAsync();
        Assert.Empty(host.Rows);
        Assert.Null(host.Module!.GetStatus("mine"));

        Assert.Throws<InvalidOperationException>(() => OwnAi("p-3", host.Module!)); // one module, two persons' agents
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.UseUserAsync("u-1")); // nor a server's user's list to them
        await host.UseStandaloneAsync(); // the refused one left nothing behind: still the list of the agent that was built
        Of("standalone:p-2").Add(McpStoreTests.Program("theirs"));
        await host.ReloadAsync();
        Assert.Equal(["theirs"], host.Rows.Select(r => r.Label));
        var plain = new LocalMcpModule([]); // the same without a host
        using var one = OwnAi("p-2", plain);
        using var again = OwnAi("p-2", plain);
        Assert.Throws<InvalidOperationException>(() => OwnAi(null, plain));
        using var back = OwnAi(null, host);
        await host.UseStandaloneAsync();
        Assert.Equal(["mine"], host.Rows.Select(r => r.Label));
    }

    [Fact]
    public async Task A_servers_agent_never_gets_a_further_persons_servers_whichever_comes_first()
    {
        var rig = new McpRig { Tools = { McpRig.Tool("add", "Adds.", (int a, int b) => a + b) } };
        McpServerStore Of(string user) => new(Path.Combine(_root, FadenstackPaths.SafeName(user)), new Reversing());
        Of("standalone:p-2").Add(McpStoreTests.Program("theirs"));
        using var host = new McpHost(Of, server: e => rig.Server(e.Label));
        FadenstackAgent Server(LocalMcpModule module) => new ScriptedGateway(localMcp: """{"mode":"allow","developer_mode":false}""").Builder().AddLocalMcp(module).Build();

        var module = host.NewModule(); // the person's agent first
        using var person = OwnAi("p-2", module);
        Assert.Throws<InvalidOperationException>(() => Server(module));
        await host.UseStandaloneAsync();
        Assert.Throws<InvalidOperationException>(() => Server(module));

        module = host.NewModule(); // the list first
        await host.UseUserAsync("standalone:p-2");
        Assert.Throws<InvalidOperationException>(() => Server(module));

        module = host.NewModule(); // the server's agent first
        using var governed = Server(module);
        Assert.Throws<InvalidOperationException>(() => OwnAi("p-2", module));
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.UseUserAsync("standalone:p-2"));
        await host.UseUserAsync("u-1"); // its own user's list: as before
        using var first = OwnAi(null, module); // the device's first person beside a server: as before there were several
    }

    [Fact]
    public async Task An_agent_that_is_refused_leaves_its_modules_free()
    {
        McpServerStore Of(string user) => new(Path.Combine(_root, FadenstackPaths.SafeName(user)), new Reversing());
        var module = new LocalMcpModule([]);

        Assert.Throws<ArgumentException>(() => OwnAi("P-2", module)); // no name for a person
        using (OwnAi("p-2", module))
        {
        }

        var (clean, bobs) = (new LocalMcpModule([]), new LocalMcpModule([]));
        using var bob = OwnAi("bob", bobs);
        Assert.Throws<InvalidOperationException>(() => OwnAi("alice", clean, bobs)); // the second module refuses her
        using var carol = OwnAi("carol", clean);
        Assert.Throws<InvalidOperationException>(() => OwnAi("carol", clean, bobs)); // her second agent is refused, her first one goes on
        Assert.Throws<InvalidOperationException>(() => OwnAi("alice", clean)); // taken now, and stays so
        Assert.Throws<InvalidOperationException>(() => OwnAi("alice", bobs));

        using var host = new McpHost(Of);
        var hosted = host.NewModule();
        Assert.Throws<ArgumentException>(() => OwnAi("P-2", hosted));
        await host.UseStandaloneAsync(); // not the list of a person nobody works for
        Assert.Equal(McpServerStore.FileName, Path.GetFileName(host.Store!.FileOnDisk));
        Assert.Equal("standalone", Path.GetFileName(Path.GetDirectoryName(host.Store.FileOnDisk)));
    }

    private static FadenstackAgent OwnAi(string? person, McpHost host) => OwnAi(person, host.NewModule());

    private static FadenstackAgent OwnAi(string? person, params LocalMcpModule[] modules)
    {
        var builder = FadenstackAgent.CreateBuilder()
            .UseEndpoint(new ModelEndpoint { BaseUrl = new Uri("http://localhost:11434/v1"), Model = "qwen3:14b" });
        foreach (var module in modules)
        {
            builder.Use(module); // before the person is named: the module asks when it needs it
        }
        return builder.UseLocalProfile(AgentDefinition.FromJson("""{"slug":"desktop-assistant"}"""), options: new LocalProfileOptions { Person = person, LocalMcp = true })
            .Build();
    }
}
