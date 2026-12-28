using System.Text;
using System.Text.Json;
using Fadenstack.Agents;
using Fadenstack.Agents.Tests;
using Fadenstack.Models;
using Xunit;
using static Fadenstack.Skills.Tests.SkillsThroughOurLoopTests;

namespace Fadenstack.Skills.Tests;

/// <summary>The two skill tools in the manifest's <c>sdk_tools</c> (sdk 0.3.8).</summary>
public class SdkSkillToolsTests
{
    private const string SkillsAllowed = """{"mode":"disable","developer_mode":false},"local_skills":{"mode":"allow","developer_mode":false}""";

    /// <summary>The <c>sdk_tools</c> a governed agent with this one folder skill sends.</summary>
    private static async Task<JsonElement> Declared(string name, string description)
    {
        using var folders = new SkillFolders();
        folders.Standard(name, description);
        var gateway = new Gateway(localMcp: SkillsAllowed) { Features = """["agents","sdk_tools.declare"]""" };
        using var agent = gateway.Builder().Use(new SkillsModule(From(folders))).Build();

        await agent.StartAsync();
        for (var i = 0; i < 500 && gateway.Manifests.Count == 0; i++)
        {
            await Task.Delay(10);
        }
        return Assert.Single(gateway.Manifests).Json.GetProperty("sdk_tools").Clone();
    }

    [Fact]
    public async Task The_skill_tools_are_declared_the_same_whatever_the_skills_are_and_within_the_servers_limits()
    {
        var first = await Declared("house-style", "Writes customer replies in the house style.");
        var second = await Declared("tax-notes", "Answers questions about VAT.");

        var entries = first.EnumerateArray().ToList();
        Assert.Equal(new[] { "load_skill", "read_skill_resource" }, entries.Select(e => e.GetProperty("name").GetString()).ToArray());
        Assert.Equal(first.GetRawText(), second.GetRawText()); // the server's manifest hash covers them
        Assert.DoesNotContain("house-style", first.GetRawText());
        Assert.All(entries, e =>
        {
            Assert.Equal("read", e.GetProperty("class").GetString());
            Assert.InRange(e.GetProperty("description").GetString()!.Length, 1, SdkToolLimits.Description);
            Assert.InRange(Encoding.UTF8.GetByteCount(CommandJson.Of(e.GetProperty("parameters"))), 2, SdkToolLimits.ParametersBytes);
        });
    }
}
