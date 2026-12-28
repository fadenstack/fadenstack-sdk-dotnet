using System.Text.Json;
using Fadenstack.Http;
using Fadenstack.Models;
using Fadenstack.Tools;
using Xunit;

namespace Fadenstack.Client.Tests;

/// <summary>The manifest's and the profile's <c>sdk_tools</c> (sdk 0.3.7): the wire form, and how the profile's list is read.</summary>
public class SdkToolsTests
{
    private static AgentProfile Profile(string json) => JsonSerializer.Deserialize<AgentProfile>(json, FadenstackJson.Options)!;

    private static JsonElement Schema(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static string[] Keys(JsonElement entry) => entry.EnumerateObject().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray();

    [Fact]
    public void The_manifest_sends_the_servers_field_names()
    {
        var manifest = new AppManifest
        {
            SdkTools = new[]
            {
                new ManifestSdkTool
                {
                    Name = "update_plan", Class = ToolClass.Read, OpenWorld = false, Description = "Shows a plan.",
                    Parameters = Schema("""{"type":"object"}"""),
                },
                new ManifestSdkTool { Name = "stamp" },
            },
        };

        var json = JsonSerializer.SerializeToElement(manifest, FadenstackJson.Options).GetProperty("sdk_tools");

        Assert.Equal(new[] { "class", "description", "name", "open_world", "parameters" }, Keys(json[0]));
        Assert.Equal(("update_plan", "read", false), (json[0].GetProperty("name").GetString(), json[0].GetProperty("class").GetString(),
            json[0].GetProperty("open_world").GetBoolean()));
        Assert.Equal("object", json[0].GetProperty("parameters").GetProperty("type").GetString());
        // Unsaid fields are left out, and a class not given is the server's default: unknown.
        Assert.Equal(new[] { "class", "name" }, Keys(json[1]));
        Assert.Equal("unknown", json[1].GetProperty("class").GetString());
    }

    [Fact]
    public void Without_a_list_the_manifest_has_no_sdk_tools_as_before()
    {
        Assert.Null(new AppManifest().SdkTools);
        Assert.False(JsonSerializer.SerializeToElement(new AppManifest(), FadenstackJson.Options).TryGetProperty("sdk_tools", out _));
    }

    [Fact]
    public void The_feature_has_the_servers_name() => Assert.Equal("sdk_tools.declare", SdkToolFeatures.Declare);

    [Theory]
    [InlineData("""{}""")]
    [InlineData("""{"sdk_tools":null}""")]
    [InlineData("""{"sdk_tools":[]}""")]
    [InlineData("""{"sdk_tools":{}}""")]
    [InlineData("""{"sdk_tools":"update_plan"}""")]
    [InlineData("""{"sdk_tools":7}""")]
    public void A_profile_without_a_list_has_none(string json) => Assert.Empty(Profile(json).SdkTools);

    [Fact]
    public void The_profiles_entries_are_read_with_the_servers_class_and_source()
    {
        var tools = Profile("""
            {"sdk_tools":[
              {"name":"web_search","class":"read","open_world":true,"source":"default"},
              {"name":"update_plan","class":"write","open_world":false,"source":"accepted"},
              {"name":"delete_all","class":"destructive","open_world":null,"source":"later"},
              {"name":"ask_person","class":"something_new","open_world":"yes","source":7},
              {"name":"find_tool"}
            ]}
            """).SdkTools;

        Assert.Equal(new[]
        {
            ("web_search", ToolClass.Read, (bool?)true, "default"),
            ("update_plan", ToolClass.Write, false, "accepted"),
            ("delete_all", ToolClass.Destructive, null, "later"), // a word the SDK does not know is kept
            ("ask_person", ToolClass.Unknown, null, ""),
            ("find_tool", ToolClass.Unknown, null, ""),
        }, tools.Select(t => (t.Name, t.Class, t.OpenWorld, t.Source)));
    }

    [Fact]
    public void A_malformed_entry_is_left_out_and_the_others_stay()
    {
        var long64 = "a" + new string('b', 63);
        var tools = Profile($$"""
            {"sdk_tools":[
              "update_plan", 7, null, ["x"], {}, {"name":7}, {"name":""}, {"name":"Update_Plan"}, {"name":"1st"}, {"name":"a b"},
              {"name":"update_plan\n"}, {"name":"{{long64}}b"}, {"name":"ok_one"}, {"name":"{{long64}}"}
            ]}
            """).SdkTools;

        Assert.Equal(new[] { "ok_one", long64 }, tools.Select(t => t.Name));
    }

    [Fact]
    public void Only_the_first_50_entries_are_read()
    {
        var entries = string.Join(",", Enumerable.Range(0, 60).Select(i => $$"""{"name":"tool_{{i}}"}"""));

        var tools = Profile($$"""{"sdk_tools":[{{entries}}]}""").SdkTools;

        Assert.Equal(SdkToolLimits.Entries, tools.Count);
        Assert.Equal("tool_49", tools[tools.Count - 1].Name);
    }

    [Fact]
    public void A_profile_written_and_read_again_keeps_the_list()
    {
        var profile = Profile("""{"sdk_tools":[{"name":"update_plan","class":"read","open_world":false,"source":"accepted"}]}""");

        var again = JsonSerializer.Deserialize<AgentProfile>(JsonSerializer.Serialize(profile, FadenstackJson.Options), FadenstackJson.Options)!;

        Assert.Equal(profile.SdkTools, again.SdkTools);
    }
}
