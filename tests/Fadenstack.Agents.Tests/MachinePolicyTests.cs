using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Fadenstack.Agents.Sessions;
using Fadenstack.Client.Tests;
using Fadenstack.Endpoints;
using Xunit;

namespace Fadenstack.Agents.Tests;

/// <summary>sdk/51 F09: the machine policy's vocabulary, read fail-closed, and enforced in the SDK.</summary>
public class MachinePolicyTests
{
    private const string Definition = """{"slug":"docs-assistant","version":{"instructions":"Hi."}}""";

    private static AgentBuilder Standalone(MachinePolicy policy, string baseUrl = "http://localhost:11434/v1", bool lan = false,
        LocalProfileOptions? options = null, OpenAiFake? fake = null) => FadenstackAgent.CreateBuilder()
        .UseEndpoint(new ModelEndpoint { BaseUrl = new Uri(baseUrl), Model = "m", Handler = fake ?? new OpenAiFake(), AllowPlainHttpInLan = lan })
        .UseLocalProfile(AgentDefinition.FromJson(Definition), options: options)
        .UseSessionStore(new MemorySessionStore()).UseApprovalStore(new MemoryApprovalStore())
        .UseMachinePolicy(policy);

    // ---- reading ----

    [Fact]
    public void Each_key_is_read_and_locked()
    {
        var policy = MachinePolicy.FromJson("""
            {"server":"https://ai.example.test","standalone":"allowed","endpoints":["http://localhost:11434","https://llm.example.test/v1"],
             "plainHttp":"forbidden","mcp":["notes-db"],"skills":"allowed","webSearch":"forbidden","timestamping":"off",
             "chatRetention":{"autoDelete":false,"maxAgeDays":30,"maxSessions":100},"contentLogging":"forbidden","auditRetentionDays":90,"supportEmail":"it-help@example.org",
             "app":{"lanes.browser":"forbidden"},"builtinSkills":"forbidden","acceptCertificates":"forbidden"}
            """);

        Assert.Equal(PolicyAccess.Forbidden, policy.ContentLogging);
        Assert.Equal(PolicyAccess.Forbidden, policy.AcceptCertificates);
        Assert.Equal(new Uri("https://ai.example.test"), policy.Server);
        Assert.Equal(90, policy.AuditRetentionDays);
        Assert.Equal("it-help@example.org", policy.SupportEmail);
        Assert.Equal(PolicyAccess.Allowed, policy.Standalone);
        Assert.Equal(new[] { "http://localhost:11434", "https://llm.example.test/v1" }, policy.Endpoints);
        Assert.Equal(PolicyAccess.Forbidden, policy.PlainHttp);
        Assert.Equal(PolicyAccess.Listed, policy.Mcp.Access);
        Assert.True(policy.Mcp.Allows("NOTES-DB"));
        Assert.False(policy.Mcp.Allows("other"));
        Assert.Equal(PolicyRule.Allowed, policy.Skills);
        Assert.Equal(PolicyAccess.Forbidden, policy.WebSearch);
        Assert.Equal(PolicyAccess.Forbidden, policy.BuiltinSkills);
        Assert.Equal(TimestampingPolicy.Off, policy.Timestamping);
        Assert.Equal(new ChatRetentionChoice(false, 30, 100), policy.ChatRetention);
        Assert.Equal(MachinePolicy.Keys.OrderBy(k => k), policy.Locked.OrderBy(k => k));
        Assert.Empty(policy.Warnings);
    }

    [Theory]
    [InlineData("{}", PolicyAccess.Allowed, 0)]
    [InlineData("{\"server\":\"https://ai.example.test\"}", PolicyAccess.Forbidden, 0)] // IT's server: its CA counts unless IT allows the step
    [InlineData("{\"server\":\"https://ai.example.test\",\"acceptCertificates\":\"allowed\"}", PolicyAccess.Allowed, 0)]
    [InlineData("{\"acceptCertificates\":\"allowed\"}", PolicyAccess.Allowed, 0)]
    [InlineData("{\"acceptCertificates\":\"forbidden\"}", PolicyAccess.Forbidden, 0)]
    [InlineData("{\"acceptCertificates\":\"sometimes\"}", PolicyAccess.Forbidden, 1)]
    public void Trusting_a_server_certificate_in_the_wizard_is_allowed_unless_the_policy_forbids_it(string json, PolicyAccess access, int warnings)
    {
        var policy = MachinePolicy.FromJson(json);

        Assert.Equal(access, policy.AcceptCertificates);
        Assert.Equal(warnings, policy.Warnings.Count);
    }

    [Fact]
    public void The_apps_own_keys_hold_as_the_file_says_and_fail_closed()
    {
        // The owner, 21 Nov: an organisation holds the desktop's browser lane and screen reading off where the person cannot lift it.
        var policy = MachinePolicy.FromJson("""
            {"app":{"lanes.browser":"forbidden","screenReading":"allowed","lanes.sites":["intranet.example"],"flag":true,"off":false,
                    "odd":"maybe","bad name!":"forbidden","huge":"<HUGE>"}}
            """.Replace("<HUGE>", new string('x', MachinePolicy.MaxAppValueChars + 1)));

        Assert.Equal(PolicyAccess.Forbidden, policy.AppAccess("lanes.browser"));
        Assert.Equal(PolicyAccess.Allowed, policy.AppAccess("screenReading"));
        Assert.Equal(PolicyAccess.Allowed, policy.AppAccess("flag"));
        Assert.Equal(PolicyAccess.Forbidden, policy.AppAccess("off"));
        Assert.Equal(PolicyAccess.Forbidden, policy.AppAccess("odd")); // a value it does not know narrows
        Assert.Equal(PolicyAccess.Forbidden, policy.AppAccess("huge")); // too large: unreadable, so forbidden, never lifted
        Assert.Null(policy.AppAccess("absent")); // not set: the app's own default, and the person decides
        Assert.Equal(new[] { "intranet.example" }, policy.AppValue("lanes.sites")!.Value.EnumerateArray().Select(e => e.GetString()));
        Assert.False(policy.App.ContainsKey("bad name!"));
        Assert.Contains(policy.Warnings, w => w.Contains("other characters"));
        Assert.DoesNotContain(policy.Warnings, w => w.Contains("xxxx")); // never a value in a warning
        Assert.Contains("app", policy.Locked);

        // A file that could not be read: every app key is forbidden, so the lane stays off.
        Assert.Equal(PolicyAccess.Forbidden, MachinePolicy.Unreadable.AppAccess("lanes.browser"));
        Assert.Null(MachinePolicy.Unreadable.AppValue("lanes.sites"));
        Assert.Null(MachinePolicy.None.AppAccess("lanes.browser"));
        Assert.Contains(MachinePolicy.FromJson("""{"app":["x"]}""").Warnings, w => w.Contains("'app' is not an object"));
        Assert.Equal(new[] { "flag", "huge", "lanes.browser", "lanes.sites", "odd", "off", "screenReading" }, policy.App.Keys.OrderBy(k => k, StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("""{"app":"forbidden"}""", "'app' is not an object")]
    [InlineData("""{"app":["lanes.browser"]}""", "'app' is not an object")]
    [InlineData("""{"app":null}""", "'app' is not an object")]
    [InlineData("""{"app":false}""", "'app' is not an object")]
    public void An_app_section_that_is_not_an_object_closes_every_app_key(string json, string warning)
    {
        // The lanes session, 21 Nov: an administrator's mistake next to a lock must not lift it.
        var policy = MachinePolicy.FromJson(json);

        Assert.True(policy.AppClosed);
        Assert.Equal(PolicyAccess.Forbidden, policy.AppAccess("lanes.browser"));
        Assert.Equal(PolicyAccess.Forbidden, policy.AppAccess("work.alongside"));
        Assert.Null(policy.AppValue("lanes.browser"));
        Assert.Contains(policy.Warnings, w => w.Contains(warning) && w.Contains("forbidden"));
        // Only the app's own section closes; the SDK's keys read as the file says.
        Assert.Equal(PolicyAccess.Allowed, policy.Standalone);
    }

    [Fact]
    public void An_app_section_of_more_than_64_keys_closes_every_app_key()
    {
        var keys = string.Join(",", Enumerable.Range(0, MachinePolicy.MaxAppKeys).Select(i => $"\"k{i}\":\"allowed\""));
        var full = MachinePolicy.FromJson("{\"app\":{" + keys + "}}");
        var over = MachinePolicy.FromJson("{\"app\":{" + keys + ",\"lanes.browser\":\"forbidden\"}}");

        Assert.False(full.AppClosed);
        Assert.Equal(PolicyAccess.Allowed, full.AppAccess("k63"));
        Assert.True(over.AppClosed); // the 65th, a lock, is never dropped in silence
        Assert.Equal(PolicyAccess.Forbidden, over.AppAccess("lanes.browser"));
        Assert.Equal(PolicyAccess.Forbidden, over.AppAccess("k0"));
        Assert.Empty(over.App);
        Assert.Contains(over.Warnings, w => w.Contains("more than 64 keys") && w.Contains("forbidden"));
    }

    [Fact]
    public void An_app_key_given_twice_counts_as_forbidden()
    {
        var policy = MachinePolicy.FromJson("""{"app":{"lanes.browser":"forbidden","screenReading":"allowed","lanes.browser":"allowed"}}""");

        Assert.False(policy.AppClosed);
        Assert.Equal(PolicyAccess.Forbidden, policy.AppAccess("lanes.browser")); // never the later "allowed"
        Assert.Equal(PolicyAccess.Allowed, policy.AppAccess("screenReading"));
        Assert.Single(policy.Warnings, w => w.Contains("'app.lanes.browser' is given more than once"));
        Assert.Equal(PolicyAccess.Forbidden, MachinePolicy.FromJson("""{"app":{"a":"allowed","a":"allowed","a":true}}""").AppAccess("a"));
    }

    [Fact]
    public void Content_logging_is_allowed_when_the_policy_says_nothing_and_a_value_it_does_not_know_narrows()
    {
        Assert.Equal(PolicyAccess.Allowed, MachinePolicy.None.ContentLogging);
        Assert.Equal(PolicyAccess.Allowed, MachinePolicy.FromJson("""{"timestamping":"off"}""").ContentLogging);
        Assert.Equal(PolicyAccess.Allowed, MachinePolicy.FromJson("""{"contentLogging":"allowed"}""").ContentLogging);
        var odd = MachinePolicy.FromJson("""{"contentLogging":"maybe"}""");
        Assert.Equal(PolicyAccess.Forbidden, odd.ContentLogging);
        Assert.Contains(odd.Warnings, w => w.Contains("contentLogging"));
        Assert.Equal(PolicyAccess.Forbidden, MachinePolicy.Unreadable.ContentLogging);
    }

    [Fact]
    public void With_a_server_and_nothing_else_standalone_mcp_skills_and_search_are_forbidden()
    {
        var policy = MachinePolicy.FromJson("""{"server":"https://ai.example.test"}""");

        Assert.Equal(PolicyAccess.Forbidden, policy.Standalone);
        Assert.Equal(PolicyRule.Forbidden, policy.Mcp);
        Assert.Equal(PolicyRule.Forbidden, policy.Skills);
        Assert.Equal(PolicyAccess.Forbidden, policy.WebSearch);
        Assert.Equal(PolicyAccess.Allowed, policy.PlainHttp);
        Assert.Equal(PolicyAccess.Allowed, policy.BuiltinSkills); // the app's own skills stay on (O-6); the server's profile can turn them off
        Assert.Equal(TimestampingPolicy.On, policy.Timestamping); // DigiCert by default
        Assert.Equal(new[] { "server" }, policy.Locked);
    }

    [Theory]
    [InlineData("\"fadenstack.example\"")]
    [InlineData("\"ftp://ai.example.test\"")]
    [InlineData("\"\"")]
    [InlineData("42")]
    [InlineData("null")]
    public void A_server_that_cannot_be_read_keeps_standalone_mcp_skills_and_search_forbidden(string server)
    {
        var policy = MachinePolicy.FromJson($$"""{"server":{{server}}}""");

        Assert.Null(policy.Server);
        Assert.Equal(PolicyAccess.Forbidden, policy.Standalone);
        Assert.Equal(PolicyRule.Forbidden, policy.Mcp);
        Assert.Equal(PolicyRule.Forbidden, policy.Skills);
        Assert.Equal(PolicyAccess.Forbidden, policy.WebSearch);
        Assert.Equal(PolicyAccess.Allowed, policy.PlainHttp);
        Assert.Contains("'server' is not an http(s) address: ignored.", policy.Warnings);
    }

    [Fact]
    public void A_server_that_cannot_be_read_leaves_what_the_policy_sets_itself()
    {
        var policy = MachinePolicy.FromJson("""{"server":"fadenstack.example","standalone":"allowed","webSearch":"allowed"}""");

        Assert.Equal(PolicyAccess.Allowed, policy.Standalone);
        Assert.Equal(PolicyAccess.Allowed, policy.WebSearch);
        Assert.Equal(PolicyRule.Forbidden, policy.Mcp);
    }

    [Fact]
    public void Without_a_server_everything_stays_allowed()
    {
        var policy = MachinePolicy.FromJson("{}");

        Assert.Equal(PolicyAccess.Allowed, policy.Standalone);
        Assert.Equal(PolicyRule.Allowed, policy.Mcp);
        Assert.Null(policy.Endpoints);
        Assert.Empty(policy.Locked);
    }

    [Theory]
    [InlineData("standalone")]
    [InlineData("plainHttp")]
    [InlineData("webSearch")]
    [InlineData("mcp")]
    [InlineData("skills")]
    [InlineData("builtinSkills")]
    public void An_unknown_value_narrows_to_forbidden(string key)
    {
        var policy = MachinePolicy.FromJson($$"""{"{{key}}":"sometimes"}""");

        var access = key switch
        {
            "standalone" => policy.Standalone,
            "plainHttp" => policy.PlainHttp,
            "webSearch" => policy.WebSearch,
            "mcp" => policy.Mcp.Access,
            "builtinSkills" => policy.BuiltinSkills,
            _ => policy.Skills.Access,
        };
        Assert.Equal(PolicyAccess.Forbidden, access);
        Assert.Contains(policy.Warnings, w => w.Contains(key) && !w.Contains("sometimes")); // never the value itself
    }

    [Theory]
    [InlineData("\"on\"", TimestampingMode.On, null)]
    [InlineData("\"off\"", TimestampingMode.Off, null)]
    [InlineData("\"https://tsa.example.test/rfc3161\"", TimestampingMode.OwnServer, "https://tsa.example.test/rfc3161")]
    [InlineData("\"http://tsa.example.internal\"", TimestampingMode.OwnServer, "http://tsa.example.internal/")]
    [InlineData("\"sometimes\"", TimestampingMode.Off, null)]
    [InlineData("\"ftp://tsa.example.test\"", TimestampingMode.Off, null)]
    [InlineData("true", TimestampingMode.Off, null)]
    public void Timestamping_is_on_off_or_an_own_servers_address_and_anything_else_is_off(string value, TimestampingMode mode, string? server)
    {
        var policy = MachinePolicy.FromJson("{\"timestamping\":" + value + "}");

        Assert.Equal(mode, policy.Timestamping.Mode);
        Assert.Equal(server, policy.Timestamping.Server?.AbsoluteUri);
        Assert.Equal(mode == TimestampingMode.Off && value != "\"off\"", policy.Warnings.Any(w => w.Contains("timestamping")));
    }

    [Fact]
    public void An_unknown_key_is_ignored_and_reported()
    {
        var policy = MachinePolicy.FromJson("""{"telemetry":"on","standalone":"allowed"}""");

        Assert.Equal(PolicyAccess.Allowed, policy.Standalone);
        Assert.Contains(policy.Warnings, w => w.Contains("telemetry"));
        Assert.DoesNotContain("telemetry", policy.Locked);
    }

    [Fact]
    public void A_list_entry_of_spaces_alone_is_left_out_and_reported()
    {
        var policy = MachinePolicy.FromJson("""{"endpoints":["   "," https://llm.example.test "],"mcp":["\t"]}""");

        Assert.Equal(new[] { "https://llm.example.test" }, policy.Endpoints);
        Assert.Empty(policy.Mcp.Items);
        Assert.Equal(2, policy.Warnings.Count(w => w.Contains("not text")));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[1,2]")]
    [InlineData("\"forbidden\"")]
    public void A_policy_the_sdk_cannot_read_forbids_what_it_could_have_allowed(string content)
    {
        var file = Path.Combine(Path.GetTempPath(), "faden-policy-" + Guid.NewGuid() + ".json");
        File.WriteAllText(file, content);
        try
        {
            var policy = MachinePolicy.Load(file, _ => null, out _); // the test's temporary file stands for IT's

            Assert.Equal(PolicyAccess.Forbidden, policy.Standalone);
            Assert.Equal(PolicyRule.Forbidden, policy.Mcp);
            Assert.Equal(PolicyAccess.Forbidden, policy.PlainHttp);
            Assert.Equal(TimestampingPolicy.Off, policy.Timestamping);
            Assert.NotEmpty(policy.Warnings);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public void A_policy_file_that_is_there_but_cannot_be_opened_forbids_rather_than_throws()
    {
        var file = Path.Combine(Path.GetTempPath(), "faden-policy-" + Guid.NewGuid() + ".json");
        File.WriteAllText(file, """{"standalone":"allowed"}""");
        try
        {
            MachinePolicy policy;
            using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None)) // another process holds it
            {
                policy = MachinePolicy.Load(file, _ => null, out _); // the test's temporary file stands for IT's
            }

            Assert.Equal(PolicyAccess.Forbidden, policy.Standalone);
            Assert.Contains(policy.Warnings, w => w.StartsWith("The policy file could not be read", StringComparison.Ordinal));
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public void Unreadable_for_a_host_whose_policy_source_failed_forbids_what_none_allows_and_leaves_the_server_open()
    {
        var policy = MachinePolicy.Unreadable;

        Assert.NotSame(MachinePolicy.None, policy);
        Assert.Equal((PolicyAccess.Forbidden, PolicyAccess.Forbidden, PolicyAccess.Forbidden), (policy.Standalone, policy.PlainHttp, policy.WebSearch));
        Assert.Equal((PolicyRule.Forbidden, PolicyRule.Forbidden), (policy.Mcp, policy.Skills));
        Assert.Equal(PolicyAccess.Forbidden, policy.BuiltinSkills);
        Assert.Equal(PolicyAccess.Forbidden, policy.AcceptCertificates);
        Assert.Equal(TimestampingPolicy.Off, policy.Timestamping);
        Assert.Equal(ChatRetentionChoice.Default, policy.ChatRetention); // old chats go as by default; the person cannot turn it off
        Assert.False(policy.AllowsEndpoint(new Uri("http://localhost:11434/v1")));
        Assert.Null(policy.Server);
        Assert.Equal(MachinePolicy.Keys.Where(k => k != "server").OrderBy(k => k, StringComparer.Ordinal), policy.Locked.OrderBy(k => k, StringComparer.Ordinal));
        Assert.Equal(new[] { "The machine policy could not be read: standalone, local MCP, local skills, built-in skills, web search, plain http and trusting a server certificate in the wizard are forbidden; time-stamps are off." },
            policy.Warnings);
    }

    [Fact]
    public void No_policy_file_is_no_policy()
    {
        Assert.Same(MachinePolicy.None, MachinePolicy.Load(Path.Combine(Path.GetTempPath(), "faden-none-" + Guid.NewGuid())));
        // no folder either: none, and nothing ignored
        Assert.Same(MachinePolicy.None, MachinePolicy.Load(Path.Combine(Path.GetTempPath(), "faden-none-" + Guid.NewGuid(), "policy.json"), _ => "asked", out var ignored));
        Assert.Null(ignored);
        Assert.Same(MachinePolicy.None, MachinePolicy.Load(Path.GetTempPath(), _ => "asked", out ignored)); // a folder is no file
        Assert.Null(ignored);
    }

    [Fact]
    public void A_policy_file_this_user_may_not_see_forbids_in_its_folders_and_is_ignored_in_others()
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return; // Windows permissions
        }
        var folder = Path.Combine(Path.GetTempPath(), "faden-policy-" + Guid.NewGuid());
        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, "policy.json");
        File.WriteAllText(file, """{"standalone":"allowed"}""");
        var me = WindowsIdentity.GetCurrent().User!;
        var fileInfo = new FileInfo(file);
        var folderInfo = new DirectoryInfo(folder);
        var fileDeny = new FileSystemAccessRule(me, FileSystemRights.ReadData | FileSystemRights.ReadAttributes, AccessControlType.Deny);
        var folderDeny = new FileSystemAccessRule(me, FileSystemRights.ListDirectory, AccessControlType.Deny);
        var fileRules = fileInfo.GetAccessControl();
        fileRules.AddAccessRule(fileDeny);
        fileInfo.SetAccessControl(fileRules);
        var folderRules = folderInfo.GetAccessControl();
        folderRules.AddAccessRule(folderDeny);
        folderInfo.SetAccessControl(folderRules);
        try
        {
            Assert.False(File.Exists(file)); // what the SDK asked before 0.3.6, and took for no policy

            var closed = MachinePolicy.Load(file, _ => null, out var none); // the test's folder stands for IT's
            Assert.Null(none);
            Assert.Equal(PolicyAccess.Forbidden, closed.Standalone);
            Assert.Contains(closed.Warnings, w => w.StartsWith("The policy file could not be read", StringComparison.Ordinal));

            Assert.Same(MachinePolicy.None, MachinePolicy.Load(file, _ => "not IT's folder", out var ignored));
            Assert.Equal("not IT's folder", ignored);
        }
        finally
        {
            fileRules.RemoveAccessRule(fileDeny);
            fileInfo.SetAccessControl(fileRules);
            folderRules.RemoveAccessRule(folderDeny);
            folderInfo.SetAccessControl(folderRules);
            Directory.Delete(folder, recursive: true);
        }
    }

    [Theory]
    [InlineData("http://localhost:11434/v1", true)]
    [InlineData("http://localhost:11434/v1/", true)]
    [InlineData("https://llm.example.test/v1", true)]
    [InlineData("https://llm.example.test/v2", false)]
    [InlineData("http://localhost:1234/v1", false)]
    public void An_endpoint_is_allowed_by_its_origin_or_its_exact_base(string baseUrl, bool allowed)
    {
        var policy = MachinePolicy.FromJson("""{"endpoints":["http://localhost:11434","https://llm.example.test/v1"]}""");

        Assert.Equal(allowed, policy.AllowsEndpoint(new Uri(baseUrl)));
    }

    // ---- enforced in the SDK ----

    [Fact]
    public void An_unreadable_policy_refuses_a_standalone_agent_at_build()
    {
        var e = Assert.Throws<MachinePolicyException>(() => Standalone(MachinePolicy.Unreadable).Build());

        Assert.Equal("standalone", e.Key);
    }

    [Fact]
    public void A_forbidden_standalone_is_refused_at_build()
    {
        var e = Assert.Throws<MachinePolicyException>(() => Standalone(MachinePolicy.FromJson("""{"server":"https://ai.example.test"}""")).Build());

        Assert.Equal("standalone", e.Key);
    }

    [Fact]
    public void An_endpoint_the_policy_does_not_list_is_refused_and_a_hosts_client_too()
    {
        var policy = MachinePolicy.FromJson("""{"endpoints":["https://llm.example.test"]}""");

        Assert.Equal("endpoints", Assert.Throws<MachinePolicyException>(() => Standalone(policy).Build()).Key);
        var host = FadenstackAgent.CreateBuilder().UseChatClient(new DirectChatClient(new ModelEndpoint { BaseUrl = new Uri("https://llm.example.test/v1"), Model = "m" }))
            .UseLocalProfile(AgentDefinition.FromJson(Definition)).UseMachinePolicy(policy);
        Assert.Equal("endpoints", Assert.Throws<MachinePolicyException>(() => host.Build()).Key);
        using var listed = Standalone(policy, "https://llm.example.test/v1").Build();
        Assert.NotNull(listed);
    }

    [Fact]
    public async Task Plain_http_in_the_lan_forbidden_takes_the_opt_in_away()
    {
        var fake = new OpenAiFake();
        using var agent = Standalone(MachinePolicy.FromJson("""{"plainHttp":"forbidden"}"""), "http://192.168.1.20:8000/v1", lan: true, fake: fake).Build();
        var session = await agent.StartSessionAsync();

        var e = await Assert.ThrowsAsync<EndpointPlainHttpRefusedException>(() => session.SendAsync("Hi"));

        Assert.Equal(PlainHttpRefusal.ForbiddenByPolicy, e.Reason);
        Assert.Empty(fake.Requests);
        using var loopback = Standalone(MachinePolicy.FromJson("""{"plainHttp":"forbidden"}""")).Build(); // this computer stays
        Assert.Equal("Hello.", (await (await loopback.StartSessionAsync()).SendAsync("Hi")).Text);
    }

    [Fact]
    public async Task Plain_http_forbidden_also_forbids_a_key_to_this_computer()
    {
        var fake = new OpenAiFake();
        using var agent = FadenstackAgent.CreateBuilder()
            .UseEndpoint(new ModelEndpoint { BaseUrl = new Uri("http://127.0.0.1:4000/v1"), Model = "m", Handler = fake, Key = new Fadenstack.Auth.StaticTokenProvider("k") })
            .UseLocalProfile(AgentDefinition.FromJson(Definition))
            .UseSessionStore(new MemorySessionStore()).UseApprovalStore(new MemoryApprovalStore())
            .UseMachinePolicy(MachinePolicy.FromJson("""{"plainHttp":"forbidden"}""")).Build();

        var e = await Assert.ThrowsAsync<EndpointPlainHttpRefusedException>(async () => await (await agent.StartSessionAsync()).SendAsync("Hi"));

        Assert.Equal(PlainHttpRefusal.ForbiddenByPolicy, e.Reason);
        Assert.Empty(fake.Requests);
    }

    [Fact]
    public async Task Mcp_and_skills_the_policy_forbids_are_off_whatever_the_person_set()
    {
        using var agent = Standalone(MachinePolicy.FromJson("""{"mcp":"forbidden","skills":[]}"""),
            options: new LocalProfileOptions { LocalMcp = true, LocalSkills = true }).Build();
        using var open = Standalone(MachinePolicy.FromJson("""{"mcp":["notes-db"]}"""),
            options: new LocalProfileOptions { LocalMcp = true }).Build();

        await agent.StartAsync();
        await open.StartAsync();

        Assert.Equal("disable", agent.Profile.LocalMcp.Mode);
        Assert.Equal("disable", agent.Profile.LocalSkills.Mode);
        Assert.Equal("allow", open.Profile.LocalMcp.Mode);
        Assert.Equal(PolicyAccess.Listed, open.MachinePolicy.Mcp.Access); // the module enforces the list
    }

    [Fact]
    public async Task With_a_server_the_policy_narrows_what_the_server_allows_and_never_widens()
    {
        var gateway = new Gateway(localMcp: """{"mode":"allow","developer_mode":true}""");
        using var narrowed = gateway.Builder().UseMachinePolicy(MachinePolicy.FromJson("""{"server":"https://faden.test"}""")).Build();
        using var free = new Gateway(localMcp: """{"mode":"allow","developer_mode":false}""").Builder().UseMachinePolicy(MachinePolicy.FromJson("{}")).Build();
        using var off = new Gateway().Builder().UseMachinePolicy(MachinePolicy.FromJson("""{"mcp":"allowed"}""")).Build();

        await narrowed.StartAsync();
        await free.StartAsync();
        await off.StartAsync();

        Assert.Equal("disable", narrowed.Profile.LocalMcp.Mode);
        Assert.False(narrowed.Profile.LocalMcp.DeveloperMode);
        Assert.Equal("allow", free.Profile.LocalMcp.Mode);
        Assert.Equal("disable", off.Profile.LocalMcp.Mode); // the policy never turns on what the server left off
    }

    [Fact]
    public async Task Built_in_skills_the_policy_forbids_are_off_and_the_policy_never_turns_them_on()
    {
        using var forbidden = new Gateway().Builder().UseMachinePolicy(MachinePolicy.FromJson("""{"builtinSkills":"forbidden"}""")).Build();
        using var open = new Gateway().Builder().UseMachinePolicy(MachinePolicy.FromJson("""{"server":"https://faden.test"}""")).Build();
        using var server = new Gateway(localMcp: """{"mode":"disable","developer_mode":false},"builtin_skills":{"mode":"disable"}""").Builder()
            .UseMachinePolicy(MachinePolicy.FromJson("""{"builtinSkills":"allowed"}""")).Build();
        using var standalone = Standalone(MachinePolicy.FromJson("""{"builtinSkills":"forbidden"}""")).Build();

        await forbidden.StartAsync();
        await open.StartAsync();
        await server.StartAsync();
        await standalone.StartAsync();

        Assert.Equal("disable", forbidden.Profile.BuiltinSkills.Mode);
        Assert.Equal("allow", open.Profile.BuiltinSkills.Mode); // absent from the profile and from the policy: on
        Assert.Equal("disable", server.Profile.BuiltinSkills.Mode); // the server's disable stays
        Assert.Equal("disable", standalone.Profile.BuiltinSkills.Mode);
    }

    [Fact]
    public void Without_a_policy_nothing_changes()
    {
        using var agent = FadenstackAgent.CreateBuilder()
            .UseEndpoint(new ModelEndpoint { BaseUrl = new Uri("http://localhost:11434/v1"), Model = "m", Handler = new OpenAiFake() })
            .UseLocalProfile(AgentDefinition.FromJson(Definition)).Build();

        Assert.Same(MachinePolicy.None, agent.MachinePolicy);
    }
}
