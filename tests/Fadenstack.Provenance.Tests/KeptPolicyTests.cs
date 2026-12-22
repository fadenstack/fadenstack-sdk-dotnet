using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using Fadenstack.Agents;
using Fadenstack.Agents.Tests;
using Fadenstack.Models;
using Fadenstack.Storage;
using Fadenstack.Tools;
using Xunit;

namespace Fadenstack.Provenance.Tests;

/// <summary>
/// The last marking rule each server gave, kept per person on the device: used when the rule cannot be read, so the organisation's rule
/// holds while its server does not answer; without one, the defaults, and the app is told (TS: the same tests).
/// </summary>
[Collection(PathsCollection.Name)]
public sealed class KeptPolicyTests : IDisposable
{
    private const string Refuse = """{"on_missing":"refuse","short_text_tokens":200}""";
    private const string Other = """{"tenant_id":"tenant-test","user_id":"user-other","agent_id":"agent-test","device_id":"device-test"}""";
    private const string Server = "https://faden.test|docs-assistant";

    private readonly string _folder = Path.Combine(Path.GetTempPath(), "faden-kept-policy-" + Guid.NewGuid());
    private readonly IDisposable _root;

    public KeptPolicyTests() => _root = FadenstackPaths.UseRootForTests(_folder);

    public void Dispose()
    {
        _root.Dispose();
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, true);
        }
    }

    private static string Args(object value) => JsonSerializer.Serialize(value);

    private static Gateway NewGateway(string? policy, string principal = Gateway.HostPrincipal) =>
        new(contract: WritingTools.Contract, userLanguage: "en", provenancePolicy: policy) { Principal = principal };

    /// <summary>A long reply whose model's runtime did not watermark it: a rule of <c>refuse</c> refuses it, the defaults do not.</summary>
    private static Gateway Posting(Gateway gateway) => gateway
        .SaysAndCalls("Posting.", Gateway.Receipt("rc-5", applied: "none", reason: "runtime-without-watermark"),
            ("call-1", "chat_message", Args(new { text = TestAgents.LongText })))
        .Says("Done.");

    private static async Task<AgentResult> RunAsync(FadenstackAgent agent) =>
        await (await agent.StartSessionAsync(ToolMode.Auto)).SendAsync("Answer the customer.");

    private static string KeptFile(FadenstackAgent agent) =>
        Path.Combine(FadenstackPaths.UserFolder(agent.Profile.Principal!.UserId), "provenance", KeptPolicies.FileName);

    [Fact]
    public async Task The_servers_rule_is_kept_per_server_and_agent_and_used_when_it_cannot_be_read()
    {
        using (var first = TestAgents.Build(Posting(NewGateway(Refuse)), new WritingTools()))
        {
            await RunAsync(first);
            var kept = JsonNode.Parse(File.ReadAllText(KeptFile(first)))!.AsObject();
            Assert.Equal(new[] { Server }, kept.Select(p => p.Key).ToArray());
            Assert.Equal("refuse", kept[Server]!["on_missing"]!.GetValue<string>());
        }
        var down = Posting(NewGateway("""{"on_missing":"record"}"""));
        down.ProvenancePolicyDown = true;
        var tools = new WritingTools();
        using var second = TestAgents.Build(down, tools);

        var result = await RunAsync(second);

        Assert.Empty(tools.Plain); // the organisation's rule refuses it, also while its server does not answer
        Assert.Equal("provenance_refused", Assert.Single(result.Notices).Outcome); // a rule was known: nothing unread
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task With_no_rule_kept_the_defaults_apply_the_app_is_told_and_the_signed_record_is_still_required(bool recordsDown)
    {
        var gateway = Posting(NewGateway(Refuse));
        gateway.ProvenancePolicyDown = true;
        gateway.ProvenanceDown = recordsDown;
        var tools = new WritingTools();
        using var agent = TestAgents.Build(gateway, tools);

        var result = await RunAsync(agent);

        Assert.Equal(recordsDown ? new[] { "provenance_policy_unread", "provenance_refused" } : new[] { "provenance_policy_unread" },
            result.Notices.Select(n => n.Outcome).ToArray());
        Assert.Equal(recordsDown ? 0 : 1, tools.Plain.Count); // the defaults record a missing watermark; no record still refuses
        Assert.False(File.Exists(KeptFile(agent)));
    }

    [Fact]
    public async Task Another_servers_or_another_agents_rule_is_not_used()
    {
        var gateway = Posting(NewGateway(Refuse));
        gateway.ProvenancePolicyDown = true;
        var tools = new WritingTools();
        using var agent = TestAgents.Build(gateway, tools);
        await agent.StartAsync();
        var rule = JsonNode.Parse(Refuse);
        File.WriteAllText(Path.Combine(FadenstackPaths.User(agent.Profile.Principal!.UserId, "provenance"), KeptPolicies.FileName),
            new JsonObject { ["https://other.test|docs-assistant"] = rule!.DeepClone(), ["https://faden.test|writer"] = rule.DeepClone() }.ToJsonString());

        var result = await RunAsync(agent);

        Assert.Single(tools.Plain);
        Assert.Equal("provenance_policy_unread", Assert.Single(result.Notices).Outcome);
    }

    [Fact]
    public async Task Another_person_does_not_get_the_rule_read_for_the_one_before()
    {
        // ASVS 5.0 V8.2.2: what the device keeps for a person is theirs; the module's rule in memory too.
        var anna = NewGateway(Refuse);
        var ben = NewGateway(Refuse, Other);
        using var first = TestAgents.Build(anna, new WritingTools());
        using var second = TestAgents.Build(ben, new WritingTools());
        await first.StartAsync();
        await second.StartAsync();
        var state = new ProvenanceState(new ProvenanceOptions());

        Assert.Equal(MissingLayerPolicy.Refuse, (await state.PolicyAsync(first, default)).OnMissing);
        ben.ProvenancePolicyDown = true;
        var forBen = await state.PolicyAsync(second, default);
        Assert.Equal(MissingLayerPolicy.Record, forBen.OnMissing); // not Anna's rule
        Assert.True(state.PolicyUnread);
        anna.ProvenancePolicyDown = true;
        var forAnna = await state.PolicyAsync(first, default);
        Assert.Equal(MissingLayerPolicy.Refuse, forAnna.OnMissing); // hers, as the device kept it
        Assert.False(state.PolicyUnread);
    }

    [Fact]
    public async Task Remove_my_data_takes_the_kept_rule_and_the_one_in_use_and_the_export_carries_it()
    {
        // GDPR Art. 15 and 17: the export holds it, the removal takes it.
        var gateway = NewGateway(Refuse);
        using var agent = TestAgents.Build(gateway, new WritingTools());
        await agent.StartAsync();
        var state = new ProvenanceState(new ProvenanceOptions());
        await state.PolicyAsync(agent, default);

        var zip = new MemoryStream();
        await agent.ExportMyDataAsync(zip, DataScope.AllApps);
        using (var archive = new ZipArchive(new MemoryStream(zip.ToArray()), ZipArchiveMode.Read))
        {
            using var reader = new StreamReader(Assert.Single(archive.Entries, e => e.FullName == "provenance/policies.json").Open());
            Assert.Contains(Server, reader.ReadToEnd());
        }

        await agent.DeleteMyDataAsync(DataScope.AllApps);
        gateway.ProvenancePolicyDown = true;
        var after = await state.PolicyAsync(agent, default);

        Assert.False(File.Exists(KeptFile(agent)));
        Assert.Equal(MissingLayerPolicy.Record, after.OnMissing); // the rule in use went too
        Assert.True(state.PolicyUnread);
    }
}
