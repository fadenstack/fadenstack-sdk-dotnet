using Fadenstack.Agents.Delegation;
using Fadenstack.Agents.Registry;
using Fadenstack.Auth;
using Fadenstack.Client.Tests;
using Fadenstack.Endpoints;
using Fadenstack.Storage;
using Xunit;

namespace Fadenstack.Agents.Tests;

/// <summary>
/// A task never goes from one own-AI person of the device to another (<see cref="LocalProfileOptions.Person"/>): the text would reach the
/// other's model and stay in the other's chats. ASVS 5.0 V8.2.2.
/// </summary>
[Collection(PathsCollection.Name)]
public sealed class OwnAiPersonsDelegationTests : IDisposable
{
    private readonly string _temporary = Path.Combine(Path.GetTempPath(), "faden-persons-deleg-" + Guid.NewGuid().ToString("N"));
    private readonly List<IDisposable> _disposables = new();
    private readonly DeviceAgentRegistry _registry;

    public OwnAiPersonsDelegationTests()
    {
        FadenstackPaths.RootForTests = _temporary;
        SecretProtection.ResetForTests();
        SecretProtection.Use(new FakeEncryptingProtector());
        _registry = new DeviceAgentRegistry(Path.Combine(_temporary, "agents"));
    }

    public void Dispose()
    {
        foreach (var d in _disposables)
        {
            d.Dispose();
        }
        SecretProtection.ResetForTests();
        FadenstackPaths.RootForTests = null;
        if (Directory.Exists(_temporary))
        {
            Directory.Delete(_temporary, true);
        }
    }

    private static AgentBuilder OwnAi(string slug, string? person, OpenAiFake fake) => FadenstackAgent.CreateBuilder()
        .UseEndpoint(new ModelEndpoint { BaseUrl = new Uri("http://localhost:11434/v1"), Model = "qwen3:14b", Dialect = EndpointDialect.Ollama, Handler = fake })
        .UseLocalProfile(AgentDefinition.FromJson("{\"slug\":\"" + slug + "\",\"version\":{\"instructions\":\"You help.\",\"host_tool_contract\":[],\"ui\":{\"delegates\":[\"word-assistant\"]}}}"),
            options: new LocalProfileOptions { Person = person });

    /// <summary>Word's agent of <paramref name="person"/>, open for tasks.</summary>
    private async Task<(DelegationHost Host, FadenstackAgent Agent, OpenAiFake Model)> Word(string? person)
    {
        var fake = new OpenAiFake();
        fake.Answers.Enqueue(OpenAiFake.Text("Written by the agent of " + (person ?? "the first")));
        var agent = OwnAi("word-assistant", person, fake).Build();
        _disposables.Add(agent);
        await agent.StartAsync();
        var host = new DelegationHost(agent, _registry, new DelegationHostOptions { Name = "Word", Description = "Edits the open document." });
        host.Start();
        _disposables.Add(host);
        return (host, agent, fake);
    }

    private LocalAgentDelegate Caller(string? person) =>
        new(_registry, "desktop-assistant", "Desktop agent", null, new LocalAgentDelegateOptions { Person = person });

    private static readonly DelegationRequest Task1 = new("word-assistant", "Write the private letter.");

    [Theory]
    [InlineData(null, "p-2")]
    [InlineData("p-2", null)]
    [InlineData("p-2", "p-3")]
    public async Task An_agent_of_another_person_is_not_there(string? caller, string? word)
    {
        var (_, agent, _) = await Word(word);

        Assert.Null(Caller(caller).FindCard("word-assistant"));
        var result = await Caller(caller).RunAsync(Task1);

        Assert.Equal(DelegationOutcome.NotRunning, result.Outcome);
        Assert.Empty(await agent.ListSessionsAsync());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("p-2")]
    public async Task With_both_open_the_task_goes_to_the_agent_of_the_same_person(string? person)
    {
        var (_, first, _) = await Word(null);
        var (_, second, _) = await Word("p-2");

        var result = await Caller(person).RunAsync(Task1);

        Assert.True(DelegationOutcome.Completed == result.Outcome, result.Outcome + ": " + result.Text);
        Assert.Equal("Written by the agent of " + (person ?? "the first"), result.Text);
        Assert.Equal(person is null ? 1 : 0, (await first.ListSessionsAsync()).Count);
        Assert.Equal(person is null ? 0 : 1, (await second.ListSessionsAsync()).Count);
    }

    [Theory]
    [InlineData(null, "p-2")] // an older app does not know persons: it sends none and looks at none
    [InlineData("p-2", null)]
    [InlineData("p-3", "p-2")]
    public async Task A_caller_that_did_not_look_is_refused_by_the_agent_itself(string? from, string? word)
    {
        var (host, agent, model) = await Word(word);

        var outcome = await new PipeDelegationClient().RunAsync(host.Endpoint,
            new TaskRequest("t-1", Task1.Task, Array.Empty<string>(), "desktop-assistant", "Desktop agent") { FromPerson = from }, new Nobody(), default);

        Assert.Equal(TaskState.Rejected, outcome.State);
        Assert.Empty(await agent.ListSessionsAsync());
        Assert.DoesNotContain(model.Requests, r => r.Url.AbsolutePath.EndsWith("/chat/completions", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("p-2", null)]
    [InlineData(null, "p-2")]
    public async Task The_delegate_tool_asks_its_agent_for_the_person_not_the_apps_options(string? agentsPerson, string? optionsPerson)
    {
        var (_, words, _) = await Word(optionsPerson);
        var fake = new OpenAiFake();
        fake.Answers.Enqueue(OpenAiFake.Calls(("c-1", "delegate", "{\"agent\":\"word-assistant\",\"task\":\"Write the private letter.\"}")));
        fake.Answers.Enqueue(OpenAiFake.Text("Word is not open."));
        using var desktop = OwnAi("desktop-assistant", agentsPerson, fake)
            .UseApprovals((_, _) => Task.FromResult(ApprovalDecision.Approve()))
            .Use(new DelegateToolModule(Caller(optionsPerson))).Build();

        await (await desktop.StartSessionAsync()).SendAsync("Let Word write the letter.");

        var asked = fake.Requests.Where(r => r.Url.AbsolutePath.EndsWith("/chat/completions", StringComparison.Ordinal)).Select(r => r.Json.ToString()).ToList();
        Assert.Equal(2, asked.Count);
        Assert.Contains("word-assistant", asked[0]); // the tool is offered
        Assert.DoesNotContain("Edits the open document.", asked[0]); // without the other person's card
        Assert.Contains("is not open with the Fadenstack add-in", asked[1]);
        Assert.Empty(await words.ListSessionsAsync());
    }

    private sealed class Nobody : ITaskObserver
    {
        public void Status(TaskState state, string? text)
        {
        }

        public Task<ApprovalChoice> ApprovalAsync(ApprovalAsk ask, CancellationToken cancellationToken) => Task.FromResult(ApprovalChoice.Deny);
    }
}
