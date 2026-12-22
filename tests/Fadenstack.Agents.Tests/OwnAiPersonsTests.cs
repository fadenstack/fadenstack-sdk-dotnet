using Fadenstack.Agents.Sessions;
using Fadenstack.Auth;
using Fadenstack.Client.Tests;
using Fadenstack.Endpoints;
using Fadenstack.Governance;
using Fadenstack.Models;
using Fadenstack.Storage;
using Fadenstack.Tools;
using Fadenstack.WebSearch;
using Xunit;

namespace Fadenstack.Agents.Tests;

/// <summary>
/// Several own-AI persons of one OS account (<see cref="LocalProfileOptions.Person"/>), side by side in one process: what one keeps, changes
/// or removes never reaches another. ASVS 5.0 V8.2.2 (data-specific access) and V14.2 (what is removed is the right person's).
/// </summary>
[Collection(PathsCollection.Name)]
public class OwnAiPersonsTests : IDisposable
{
    private const string Definition = """
        {"slug":"desktop-assistant","name":"Desk","version":{"instructions":"You help.","host_tool_contract":[],"ui":{}}}
        """;

    private readonly string _temporary = Path.Combine(Path.GetTempPath(), "faden-persons-" + Guid.NewGuid());

    public OwnAiPersonsTests()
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

    private static string Users => Path.Combine(FadenstackPaths.DataRoot, "users");

    private static AgentBuilder OwnAi(string? person, OpenAiFake? fake = null) => FadenstackAgent.CreateBuilder()
        .UseEndpoint(new ModelEndpoint
        {
            BaseUrl = new Uri("http://localhost:11434/v1"), Model = "qwen3:14b", Dialect = EndpointDialect.Ollama, Handler = fake ?? new OpenAiFake(),
        })
        .UsePersonFolders(new[] { "desktop-lanes" })
        .UseLocalProfile(AgentDefinition.FromJson(Definition), options: new LocalProfileOptions { Person = person });

    [Fact]
    public async Task Each_has_a_folder_of_its_own_and_the_first_stays_where_it_was()
    {
        using var first = OwnAi(null).Build();
        using var second = OwnAi("p-2").Build();
        await (await first.StartSessionAsync()).SendAsync("one");
        await second.StartAsync();
        Assert.Empty(await second.ListSessionsAsync());
        await (await second.StartSessionAsync()).SendAsync("two");

        Assert.Single(await first.ListSessionsAsync());
        Assert.Single(await second.ListSessionsAsync());
        Assert.Equal("standalone", first.Profile.Principal!.UserId);
        Assert.Equal("standalone:p-2", second.Profile.Principal!.UserId);
        Assert.Equal(new[] { "standalone", "standalone.p-2" },
            Directory.GetDirectories(Users).Select(d => Path.GetFileName(d)!).OrderBy(n => n, StringComparer.Ordinal));
        Assert.Equal(Path.Combine(Users, "standalone.p-2", "desktop-lanes"), second.PersonFolder("desktop-lanes"));
        Assert.Equal(Path.Combine(Users, "standalone.p-2"), FadenstackPaths.UserFolder(second.Profile.Principal!.UserId));
    }

    [Fact]
    public async Task A_choice_of_one_is_not_the_others()
    {
        using var first = OwnAi(null).Build();
        using var second = OwnAi("p-2").Build();
        await first.StartAsync();
        await second.StartAsync();

        await second.SetChatRetentionAsync(new ChatRetentionChoice(true, 7, 5));
        await second.SetUserLanguageAsync("de");

        Assert.Equal(7, second.ChatRetention.MaxAgeDays);
        Assert.NotEqual(7, first.ChatRetention.MaxAgeDays);
        Assert.True(File.Exists(Path.Combine(Users, "standalone.p-2", "language")));
        Assert.False(File.Exists(Path.Combine(Users, "standalone", "language")));
    }

    [Theory]
    [InlineData(DataScope.ThisApp, null, "p-2")]
    [InlineData(DataScope.AllApps, null, "p-2")]
    [InlineData(DataScope.ThisApp, "p-2", null)]
    [InlineData(DataScope.AllApps, "p-2", null)]
    [InlineData(DataScope.AllApps, "p-2", "p-3")]
    public async Task A_removal_takes_only_the_one_in_use(DataScope scope, string? goes, string? stays)
    {
        using var going = OwnAi(goes).Build();
        using var staying = OwnAi(stays).Build();
        await (await going.StartSessionAsync()).SendAsync("one");
        await (await staying.StartSessionAsync()).SendAsync("two");

        await going.DeleteMyDataAsync(scope);

        Assert.Empty(await going.ListSessionsAsync());
        Assert.Single(await staying.ListSessionsAsync());
    }

    [Fact]
    public async Task Each_sees_the_others_as_own_ai_with_their_person_and_removes_one_only_when_it_is_named()
    {
        using var first = OwnAi(null).Build();
        using var second = OwnAi("p-2").Build();
        using var third = OwnAi("p-3").Build();
        foreach (var agent in new[] { first, second, third })
        {
            await (await agent.StartSessionAsync()).SendAsync("hello");
        }

        var others = await second.MyDataIdentitiesAsync(DataScope.AllApps);
        Assert.All(others, o => Assert.True(o.IsOwnAi && o.Server is null));
        Assert.Equal(new[] { null, "p-3" }, others.Select(o => o.Person).OrderBy(p => p, StringComparer.Ordinal));

        await second.DeleteMyDataAsync(DataScope.AllApps, new[] { others.Single(o => o.Person == "p-3") });

        Assert.Single(await first.ListSessionsAsync());
        Assert.False(Directory.Exists(Path.Combine(Users, "standalone.p-3")));
    }

    /// <summary>Uses everything that keeps something on the device, with <paramref name="mark"/> in it.</summary>
    private static async Task<FadenstackAgent> UsedAsync(string? person, string mark)
    {
        var fake = new OpenAiFake();
        fake.Answers.Enqueue(OpenAiFake.Calls(("c-1", "add_comment", "{\"page\":1,\"text\":\"" + mark + "\"}")));
        fake.Answers.Enqueue(OpenAiFake.Text("Done, " + mark));
        var agent = FadenstackAgent.CreateBuilder()
            .UseEndpoint(new ModelEndpoint
            {
                BaseUrl = new Uri("http://localhost:11434/v1"), Model = "qwen3:14b", Dialect = EndpointDialect.Ollama, Handler = fake,
            })
            .UsePersonFolders(new[] { new AppFolder("notes", InExport: true) })
            .UseApprovals((_, _) => Task.FromResult(ApprovalDecision.ApproveAlways()))
            .AddTools(new PageTools())
            .UseLocalProfile(AgentDefinition.FromJson("""
                {"slug":"desktop-assistant","name":"Desk","version":{"instructions":"You help.","host_tool_contract":[{"name":"add_comment","risk":"write"}],"ui":{}}}
                """), options: new LocalProfileOptions { Person = person }).Build();
        await (await agent.StartSessionAsync()).SendAsync("Comment " + mark);
        await agent.SetUserLanguageAsync("de");
        await agent.SetReasoningAsync(ReasoningLevel.Low);
        await agent.SetChatRetentionAsync(new ChatRetentionChoice(true, 7, 5));
        var id = agent.Profile.Principal!.UserId;
        var search = WebSearchStore.ForUser(id);
        search.Save(new WebSearchSettings
        {
            Provider = WebSearchProvider.SearXng, SearXngUrl = new Uri("https://" + mark + ".example.test/"),
        });
        search.SetBraveKey("key-" + mark);
        // What the other packages keep, by the places they keep it in.
        foreach (var (folder, file) in new[] { ("skills/own", "SKILL.md"), ("mcp", "servers.dat"), ("provenance/records", "r-1.json"), ("keys", "provenance-signing.key"), ("notes", "note.txt") })
        {
            var path = Path.Combine(FadenstackPaths.UserFolder(id), folder);
            Directory.CreateDirectory(path);
            File.WriteAllText(Path.Combine(path, file), "{\"text\":\"" + mark + "\"}");
        }
        return agent;
    }

    private static Dictionary<string, string> Kept(FadenstackAgent agent)
    {
        var folder = FadenstackPaths.UserFolder(agent.Profile.Principal!.UserId);
        return Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
            .ToDictionary(f => f.Substring(folder.Length + 1), f => Convert.ToBase64String(SecretProtection.ReadShared(f)));
    }

    [Theory]
    [InlineData(DataScope.ThisApp, null, "p-2")]
    [InlineData(DataScope.AllApps, null, "p-2")]
    [InlineData(DataScope.ThisApp, "p-2", null)]
    [InlineData(DataScope.AllApps, "p-2", null)]
    [InlineData(DataScope.AllApps, "p-2", "p-3")]
    public async Task Everything_one_keeps_is_untouched_by_anothers_removal_and_in_nobody_elses_export(DataScope scope, string? goes, string? stays)
    {
        using var going = await UsedAsync(goes, "goingmark");
        using var staying = await UsedAsync(stays, "stayingmark");
        var before = Kept(staying);
        foreach (var part in new[] { "sessions", "approvals", "audit", "preferences", "language", "keys", "skills", "mcp", "provenance", "notes" })
        {
            Assert.Contains(before.Keys, k => k.StartsWith(part, StringComparison.Ordinal)); // each kind is there to lose
        }

        using var stream = new MemoryStream();
        await going.ExportMyDataAsync(stream, scope);
        using (var zip = new System.IO.Compression.ZipArchive(new MemoryStream(stream.ToArray())))
        {
            var texts = zip.Entries.Select(e =>
            {
                using var reader = new StreamReader(e.Open());
                return reader.ReadToEnd();
            }).ToList();
            Assert.Contains(texts, t => t.Contains("goingmark"));
            Assert.DoesNotContain(texts, t => t.Contains("stayingmark"));
        }

        await going.DeleteMyDataAsync(scope);

        Assert.False(Directory.Exists(FadenstackPaths.UserFolder(going.Profile.Principal!.UserId)));
        Assert.Equal(before, Kept(staying)); // every file, byte for byte
    }

    [Fact]
    public async Task One_that_cannot_be_removed_stays_and_is_named_and_the_others_still_go()
    {
        using (var second = OwnAi("p-2").Build())
        using (var third = OwnAi("p-3").Build())
        {
            await (await second.StartSessionAsync()).SendAsync("hello");
            await (await third.StartSessionAsync()).SendAsync("hello");
        }
        using var first = OwnAi(null).Build();
        await (await first.StartSessionAsync()).SendAsync("hello");
        // The newest is removed first: the one whose folder is held open must not keep the other from going.
        Directory.SetLastWriteTimeUtc(Path.Combine(Users, "standalone.p-2"), DateTime.UtcNow.AddMinutes(1));
        var others = await first.MyDataIdentitiesAsync(DataScope.AllApps);
        DataDeletion deletion;
        using (Held(Path.Combine(Users, "standalone.p-2", "sessions")))
        {
            deletion = await first.DeleteMyDataAsync(DataScope.AllApps, others);
        }

        Assert.Equal("p-2", Assert.Single(deletion.OtherIdentitiesLeft).Person);
        Assert.Equal(1, deletion.OtherIdentitiesRemoved);
        Assert.False(Directory.Exists(Path.Combine(Users, "standalone.p-3")));
        Assert.Empty(await first.ListSessionsAsync());
    }

    /// <summary>A model that waits with its answer until it is let go.</summary>
    private sealed class Waiting : IDisposable
    {
        private readonly ManualResetEventSlim _hold = new();
        private readonly ManualResetEventSlim _reached = new();

        public Waiting() => Fake = new OpenAiFake
        {
            Intercept = r =>
            {
                if (r.Url.AbsolutePath.EndsWith("/chat/completions", StringComparison.Ordinal) && !_hold.IsSet)
                {
                    _reached.Set();
                    _hold.Wait(TimeSpan.FromSeconds(20));
                }
                return null;
            },
        };

        public OpenAiFake Fake { get; }

        public bool IsAsked() => _reached.Wait(TimeSpan.FromSeconds(20));

        public void Answer() => _hold.Set();

        public void Dispose()
        {
            _hold.Set();
            _hold.Dispose();
            _reached.Dispose();
        }
    }

    [Theory]
    [InlineData(DataScope.ThisApp, "itself")]
    [InlineData(DataScope.AllApps, "itself")]
    [InlineData(DataScope.ThisApp, "itself, beside another app's data")]
    [InlineData(DataScope.AllApps, "another agent of the person")]
    [InlineData(DataScope.AllApps, "another person's agent")]
    public async Task An_answer_that_still_runs_does_not_bring_a_removed_chat_back(DataScope scope, string remover)
    {
        // GDPR Art. 17: what the person was told is gone stays gone, also when an answer to it was on its way.
        using var model = new Waiting();
        using var agent = OwnAi("p-2", model.Fake).Build();
        using var other = OwnAi(remover == "another agent of the person" ? "p-2" : null).Build();
        var chat = await agent.StartSessionAsync();
        var running = Task.Run(() => chat.SendAsync("the removed question"));
        Assert.True(model.IsAsked());

        if (remover == "itself, beside another app's data") // "this app" then goes piece by piece
        {
            File.WriteAllText(Path.Combine(Users, "standalone.p-2", "apps", "other.json"), "{\"app\":\"other\",\"agents\":[\"other-agent\"]}");
        }
        if (remover.StartsWith("itself", StringComparison.Ordinal))
        {
            await agent.DeleteMyDataAsync(scope);
        }
        else
        {
            var also = (await other.MyDataIdentitiesAsync(scope)).Where(i => i.Person == "p-2").ToList();
            Assert.Equal(remover == "another person's agent" ? 1 : 0, also.Count);
            await other.DeleteMyDataAsync(scope, also);
        }
        model.Answer();
        var result = await running;

        Assert.Equal(ChatOutcome.Completed, result.Outcome); // the answer itself is not cut off
        Assert.Empty(await agent.ListSessionsAsync());
        await chat.SendAsync("asked after the removal"); // from here on it is kept again
        var kept = await agent.SessionStore.ReadAsync(agent.Slug, Assert.Single(await agent.ListSessionsAsync()).Id);
        var texts = kept.Select(e => e.Data.GetRawText()).ToList();
        Assert.Contains(texts, t => t.Contains("asked after the removal"));
        Assert.DoesNotContain(texts, t => t.Contains("the removed question"));
    }

    [Theory]
    [InlineData(DataScope.ThisApp)]
    [InlineData(DataScope.AllApps)]
    public async Task A_chat_left_open_starts_over_after_a_removal(DataScope scope)
    {
        // GDPR Art. 17: what was removed does not go to the model again with the next question.
        var fake = new OpenAiFake();
        using var agent = OwnAi("p-2", fake).Build();
        var chat = await agent.StartSessionAsync();
        await chat.SendAsync("the removed question");
        await agent.DeleteMyDataAsync(scope);

        await chat.RecordAsync("x.note", null, new { a = 1 }); // a module's entry that names no turn
        Assert.Empty(await agent.ListSessionsAsync());
        await chat.SendAsync("asked after the removal");

        var body = fake.Requests.Last(r => r.Url.AbsolutePath.EndsWith("/chat/completions", StringComparison.Ordinal)).Json.ToString();
        Assert.Contains("asked after the removal", body);
        Assert.DoesNotContain("the removed question", body);
        await chat.RecordAsync("x.note", null, new { a = 2 }); // now it belongs to the new chat
        var kept = await agent.SessionStore.ReadAsync(agent.Slug, Assert.Single(await agent.ListSessionsAsync()).Id);
        Assert.Null(kept[0].ParentId); // a chat of its own, not the rest of the removed one
        Assert.Single(kept, e => e.Type == EntryTypes.UserMessage);
        Assert.Single(kept, e => e.Type == "x.note");
        Assert.Equal(kept.Count, chat.Transcript.Count);
        await chat.SendAsync("and once more"); // it starts over once, not each time
        Assert.Contains("asked after the removal", fake.Requests.Last(r => r.Url.AbsolutePath.EndsWith("/chat/completions", StringComparison.Ordinal)).Json.ToString());
    }

    private const string WithTools = """
        {"slug":"desktop-assistant","name":"Desk","version":{"instructions":"You help.","host_tool_contract":[{"name":"add_comment","risk":"write"}],"ui":{}}}
        """;

    private static AgentBuilder WithComments(OpenAiFake fake, Func<Task<ApprovalDecision>> ask, Action? running = null) => FadenstackAgent.CreateBuilder()
        .UseEndpoint(new ModelEndpoint
        {
            BaseUrl = new Uri("http://localhost:11434/v1"), Model = "qwen3:14b", Dialect = EndpointDialect.Ollama, Handler = fake,
        })
        .UseApprovals((_, _) => ask())
        .AddTools(new Comments(running))
        .UseLocalProfile(AgentDefinition.FromJson(WithTools), options: new LocalProfileOptions { Person = "p-2" });

    private sealed class Comments
    {
        private readonly Action? _running;

        public Comments(Action? running) => _running = running;

        [AgentTool(ToolClass.Write), System.ComponentModel.Description("Adds a comment.")]
        public string AddComment(string text)
        {
            _running?.Invoke();
            return "added " + text;
        }
    }

    private static OpenAiFake Commenting(int turns = 1)
    {
        var fake = new OpenAiFake();
        for (var i = 0; i < turns; i++)
        {
            fake.Answers.Enqueue(OpenAiFake.Calls(("c-" + i, "add_comment", "{\"text\":\"hello\"}")));
            fake.Answers.Enqueue(OpenAiFake.Text("Done."));
        }
        return fake;
    }

    private static string AuditFile => Path.Combine(Users, "standalone.p-2", "audit", "audit.jsonl");

    [Theory]
    [InlineData(DataScope.ThisApp, false)]
    [InlineData(DataScope.AllApps, false)]
    [InlineData(DataScope.ThisApp, true)] // another app uses the record: it stays, and the call is in it
    public async Task A_tool_that_runs_while_the_record_is_removed_is_not_in_the_new_one(DataScope scope, bool otherApp)
    {
        FadenstackAgent agent = null!;
        agent = WithComments(Commenting(2), () => Task.FromResult(ApprovalDecision.Approve()), () =>
        {
            if (otherApp)
            {
                File.WriteAllText(Path.Combine(Users, "standalone.p-2", "apps", "other.json"), "{\"app\":\"other\",\"agents\":[\"other-agent\"]}");
            }
            agent.DeleteMyDataAsync(scope).GetAwaiter().GetResult();
        }).Build();
        using var _ = agent;
        var chat = await agent.StartSessionAsync();

        await chat.SendAsync("comment");

        Assert.Equal(otherApp, File.Exists(AuditFile));
        Assert.Equal(otherApp ? 1 : 0, (await agent.VerifyAuditAsync()).Entries);
        Assert.Empty(await agent.ListSessionsAsync());
    }

    [Fact]
    public async Task An_answer_given_after_a_removal_is_a_new_one_and_recorded()
    {
        // The question was open while everything was removed. What the person allows then is theirs to find again, and the call is on record.
        FadenstackAgent agent = null!;
        agent = WithComments(Commenting(2), async () =>
        {
            await agent.DeleteMyDataAsync(DataScope.AllApps);
            Assert.False(Directory.Exists(Path.Combine(Users, "standalone.p-2")));
            return ApprovalDecision.ApproveAlways();
        }).Build();
        using var _ = agent;

        await (await agent.StartSessionAsync()).SendAsync("comment");

        Assert.Equal(1, (await agent.VerifyAuditAsync()).Entries);
        Assert.Single(await agent.ApprovalStore.ListAsync(agent.Slug));
        Assert.Empty(await agent.ListSessionsAsync()); // the question itself belongs to what was removed
    }

    [Theory]
    [InlineData("no")]
    [InlineData("no answer in time")]
    public async Task A_question_that_was_open_at_a_removal_and_got_no_yes_leaves_nothing_behind(string answer)
    {
        FadenstackAgent agent = null!;
        agent = WithComments(Commenting(), async () =>
        {
            await agent.DeleteMyDataAsync(DataScope.AllApps);
            return answer == "no" ? ApprovalDecision.Deny("Not now.") : throw new OperationCanceledException();
        }).Build();
        using var _ = agent;

        await (await agent.StartSessionAsync()).SendAsync("comment");

        Assert.False(File.Exists(AuditFile));
        Assert.Empty(await agent.ListSessionsAsync());
    }

    [Fact]
    public async Task What_was_allowed_for_a_chat_is_asked_again_once_the_chat_was_removed()
    {
        var asked = 0;
        using var agent = WithComments(Commenting(3), () =>
        {
            asked++;
            return Task.FromResult(ApprovalDecision.ApproveForSession());
        }).Build();
        var chat = await agent.StartSessionAsync();
        await chat.SendAsync("one");
        await chat.SendAsync("two");
        Assert.Equal(1, asked);

        await agent.DeleteMyDataAsync(DataScope.AllApps);
        await chat.SendAsync("three");

        Assert.Equal(2, asked);
    }

    [Fact]
    public async Task The_model_is_never_told_which_person_it_works_for()
    {
        // The app's name for the person is for the device only (ASVS 5.0 V14.2).
        var fake = Commenting();
        using var agent = FadenstackAgent.CreateBuilder()
            .UseEndpoint(new ModelEndpoint { BaseUrl = new Uri("http://localhost:11434/v1"), Model = "qwen3:14b", Dialect = EndpointDialect.Ollama, Handler = fake })
            .UseApprovals((_, _) => Task.FromResult(ApprovalDecision.Approve()))
            .AddTools(new Comments(null))
            .UseLocalProfile(AgentDefinition.FromJson(WithTools), options: new LocalProfileOptions { Person = "zq7-choir" }).Build();

        await (await agent.StartSessionAsync()).SendAsync("comment");

        Assert.True(fake.Requests.Count >= 2);
        Assert.All(fake.Requests, r =>
        {
            Assert.DoesNotContain("zq7", r.Url.ToString());
            Assert.DoesNotContain("zq7", r.Body);
            Assert.DoesNotContain("standalone", r.Body);
        });
    }

    [Fact]
    public async Task An_answer_that_still_runs_is_kept_when_the_removal_leaves_its_chat()
    {
        using var model = new Waiting();
        using var agent = OwnAi("p-2", model.Fake).Build();
        var chat = await agent.StartSessionAsync();
        // Another app uses the same agent: "this app" leaves its chats.
        File.WriteAllText(Path.Combine(Users, "standalone.p-2", "apps", "other.json"), "{\"app\":\"other\",\"agents\":[\"desktop-assistant\"]}");
        var running = Task.Run(() => chat.SendAsync("the kept question"));
        Assert.True(model.IsAsked());

        var deletion = await agent.DeleteMyDataAsync(DataScope.ThisApp);
        model.Answer();
        await running;

        Assert.Equal(new[] { "desktop-assistant" }, deletion.AgentsKept);
        var kept = await agent.SessionStore.ReadAsync(agent.Slug, chat.Id);
        Assert.Contains(kept, e => e.Type == EntryTypes.UserMessage);
        Assert.Contains(kept, e => e.Type == EntryTypes.TurnEnd);
    }

    [Fact]
    public async Task An_answer_that_still_runs_is_kept_in_a_store_of_the_apps_own()
    {
        using var model = new Waiting();
        var own = new MemorySessionStore();
        using var agent = OwnAi("p-2", model.Fake).UseSessionStore(own).Build();
        var chat = await agent.StartSessionAsync();
        var running = Task.Run(() => chat.SendAsync("hello"));
        Assert.True(model.IsAsked());

        var deletion = await agent.DeleteMyDataAsync(DataScope.AllApps);
        model.Answer();
        await running;

        Assert.True(deletion.HostSessionStoreLeft); // its chats are the app's to remove
        Assert.Contains(await own.ReadAsync(agent.Slug, chat.Id), e => e.Type == EntryTypes.TurnEnd);
    }

    /// <summary>A folder that cannot be deleted until this is disposed: a file held open on Windows, a folder without write permission elsewhere.</summary>
    private static IDisposable Held(string folder)
    {
#if NET
        if (!OperatingSystem.IsWindows())
        {
            var inner = Directory.CreateDirectory(Path.Combine(folder, "held"));
            File.WriteAllText(Path.Combine(inner.FullName, "file"), "x");
            var before = File.GetUnixFileMode(inner.FullName);
            File.SetUnixFileMode(inner.FullName, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            return new Release(() =>
            {
                if (!OperatingSystem.IsWindows())
                {
                    File.SetUnixFileMode(inner.FullName, before);
                }
            });
        }
#endif
        return new FileStream(Path.Combine(folder, "held"), FileMode.Create, FileAccess.ReadWrite, FileShare.None);
    }

    private sealed class Release : IDisposable
    {
        private readonly Action _release;

        public Release(Action release) => _release = release;

        public void Dispose() => _release();
    }

#if NET
    [Theory]
    [InlineData(DataScope.ThisApp)]
    [InlineData(DataScope.AllApps)]
    public async Task An_export_never_follows_a_link_to_another_persons_data(DataScope scope)
    {
        if (OperatingSystem.IsWindows())
        {
            return; // a link needs a right there that a test does not have
        }
        using var first = OwnAi(null).Build();
        await (await first.StartSessionAsync()).SendAsync("the first one's secret");
        var secret = Path.Combine(Users, "standalone", "skills", "private-skill");
        Directory.CreateDirectory(secret);
        File.WriteAllText(Path.Combine(secret, "SKILL.md"), "the first one's secret");
        using var second = OwnAi("p-2").UsePersonFolders(new[] { new AppFolder("notes", InExport: true), new AppFolder("browser") }).Build();
        await (await second.StartSessionAsync()).SendAsync("hello");
        var own = Path.Combine(Users, "standalone.p-2");
        foreach (var folder in new[] { "skills", "notes", "browser" })
        {
            Directory.CreateDirectory(Path.Combine(own, folder));
        }
        File.WriteAllText(Path.Combine(own, "notes", "own.txt"), "my own note");
        Directory.CreateSymbolicLink(Path.Combine(own, "skills", "linked"), secret);
        File.CreateSymbolicLink(Path.Combine(own, "skills", "linked.md"), Path.Combine(secret, "SKILL.md"));
        Directory.CreateSymbolicLink(Path.Combine(own, "notes", "linked"), secret);
        File.CreateSymbolicLink(Path.Combine(own, "browser", "SingletonLock"), "nowhere"); // as a browser makes one: nothing to say about it
        Directory.CreateSymbolicLink(Path.Combine(own, "skills", "round"), own); // a circle

        using var stream = new MemoryStream();
        await second.ExportMyDataAsync(stream, scope);

        using var zip = new System.IO.Compression.ZipArchive(new MemoryStream(stream.ToArray()));
        foreach (var entry in zip.Entries)
        {
            using var reader = new StreamReader(entry.Open());
            Assert.DoesNotContain("the first one's secret", reader.ReadToEnd());
        }
        Assert.NotNull(zip.GetEntry("notes/own.txt"));
        using var readme = new StreamReader(zip.GetEntry("README.txt")!.Open());
        var said = readme.ReadToEnd();
        Assert.Contains("skills/linked", said);
        Assert.Contains("notes/linked", said);
        Assert.DoesNotContain("SingletonLock", said);
    }

    [Theory]
    [InlineData("sessions", false)]
    [InlineData("sessions", true)]
    [InlineData("sessions/desktop-assistant", false)]
    [InlineData("sessions/desktop-assistant", true)]
    [InlineData("sessions/desktop-assistant/a chat", false)]
    [InlineData("approvals", false)]
    [InlineData("approvals", true)]
    [InlineData("approvals/desktop-assistant.json", true)]
    [InlineData("audit", false)]
    [InlineData("preferences", false)]
    [InlineData("preferences", true)]
    [InlineData("preferences/reasoning.json", true)]
    [InlineData("provenance", false)]
    [InlineData("language", false)]
    [InlineData("apps", true)]
    [InlineData("", false)] // the person's whole folder
    [InlineData("", true)]
    public async Task Another_persons_data_behind_a_link_is_neither_exported_nor_removed(string where, bool otherAppToo)
    {
        if (OperatingSystem.IsWindows())
        {
            return; // a link needs a right there that a test does not have
        }
        // ASVS 5.0 V5.3.2, V8.2.2. With another app in the person's data, "this app" is exported and removed piece by piece.
        using var first = await UsedAsync(null, "firstmark");
        using var second = await UsedAsync("p-2", "secondmark");
        var before = Kept(first);
        if (where.EndsWith("/a chat", StringComparison.Ordinal))
        {
            // One chat's file only, in the place of a chat of the person's own.
            var chats = Path.Combine(Users, "standalone", "sessions", "desktop-assistant");
            var chat = Path.GetFileName(Assert.Single(Directory.GetFiles(chats)));
            where = "sessions/desktop-assistant/" + chat;
            var owns = Path.Combine(Users, "standalone.p-2", "sessions", "desktop-assistant");
            File.Move(Assert.Single(Directory.GetFiles(owns)), Path.Combine(owns, chat));
        }
        var (own, target) = (Path.Combine(Users, "standalone.p-2"), Path.Combine(Users, "standalone", where));
        if (otherAppToo)
        {
            // Known by its record, or, when that is what the link hides, by its agent's data.
            var (folder, text) = where is "apps" or "" ? ("approvals", "[]") : ("apps", "{\"app\":\"other\",\"agents\":[\"other-agent\"]}");
            // Behind a link of the whole folder it is the first person's file, made before anything is compared.
            File.WriteAllText(Path.Combine(where.Length == 0 ? target : own, folder, "other-agent.json"), text);
            before = Kept(first);
        }
        var link = Path.Combine(own, where).TrimEnd('/');
        if (File.Exists(target))
        {
            File.Delete(link);
            File.CreateSymbolicLink(link, target);
        }
        else
        {
            Directory.Delete(link, true);
            Directory.CreateSymbolicLink(link, target);
        }

        using var stream = new MemoryStream();
        await second.ExportMyDataAsync(stream, DataScope.ThisApp);
        var deletion = await second.DeleteMyDataAsync(DataScope.ThisApp);

        Assert.Equal(before, Kept(first)); // every file, byte for byte
        using var zip = new System.IO.Compression.ZipArchive(new MemoryStream(stream.ToArray()));
        foreach (var entry in zip.Entries)
        {
            using var reader = new StreamReader(entry.Open());
            var text = reader.ReadToEnd();
            Assert.DoesNotContain("firstmark", text);
            if (entry.FullName == "README.txt")
            {
                Assert.Matches("(?m)^  " + (where.Length == 0 ? "\\(your whole folder\\)" : where) + "\r?$", text); // said, not left out silently
            }
        }
        Assert.Equal(where.Length > 0 && !where.StartsWith("sessions", StringComparison.Ordinal), zip.Entries.Any(e => e.FullName.StartsWith("sessions/", StringComparison.Ordinal)));
        // The record of tool calls goes in when the whole of the person's data does; behind a link it is another person's.
        Assert.Equal(!otherAppToo && where is not ("audit" or ""), zip.GetEntry("audit/tool-calls.csv") is not null);
        Assert.Equal(otherAppToo || where.Length == 0 ? 1 : 0, deletion.PersonFoldersLeft);
        Assert.Equal(otherAppToo, Directory.Exists(own));
    }
#endif

    [Fact]
    public async Task One_answers_while_the_other_is_used_and_the_answer_is_kept_in_its_own_folder()
    {
        using var hold = new ManualResetEventSlim();
        using var reached = new ManualResetEventSlim();
        var slow = new OpenAiFake
        {
            Intercept = r =>
            {
                if (r.Url.AbsolutePath.EndsWith("/chat/completions", StringComparison.Ordinal))
                {
                    reached.Set();
                    hold.Wait(TimeSpan.FromSeconds(20));
                }
                return null;
            },
        };
        using var first = OwnAi(null, slow).Build();
        using var second = OwnAi("p-2").Build();
        var chat = await first.StartSessionAsync();
        var running = Task.Run(() => chat.SendAsync("long work"));
        try
        {
            Assert.True(reached.Wait(TimeSpan.FromSeconds(20)));
            await (await second.StartSessionAsync()).SendAsync("quick question");
            Assert.False(running.IsCompleted);
        }
        finally
        {
            hold.Set();
        }
        await running;

        Assert.Single(await first.ListSessionsAsync());
        Assert.Single(await second.ListSessionsAsync());
    }

    [Theory]
    [InlineData("")]
    [InlineData("../x")]
    [InlineData("a.b")]
    [InlineData("a:b")]
    [InlineData("P-2")]
    [InlineData("a b")]
    [InlineData("a_b")]
    [InlineData("ä")]
    [InlineData("a\n")]
    [InlineData("con")]
    [InlineData("lpt1")]
    [InlineData("0123456789012345678901234567890123456789012345678901234567890123x")]
    public void A_name_that_could_reach_or_equal_another_folder_is_refused(string person)
    {
        Assert.Throws<ArgumentException>(() => OwnAi(person).Build());
        Assert.False(Directory.Exists(Users)); // refused before anything is made
    }
}
