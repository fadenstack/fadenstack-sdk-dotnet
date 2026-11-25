using System.Text.Json;
using Fadenstack.Agents;
using Fadenstack.Agents.Sessions;
using Fadenstack.Agents.Tests;
using Xunit;
using static Fadenstack.Skills.Tests.SkillsThroughOurLoopTests;

namespace Fadenstack.Skills.Tests;

/// <summary>
/// The app's own skills (sdk 0.3.1, doc 55 S-E1 to S-E3; owner's decisions O-5 to O-7): a switch of their own, on unless the profile's
/// <c>builtin_skills.mode</c> is <c>disable</c> (absent is on, unknown is off) or the machine policy's <c>builtinSkills</c> forbids them. With
/// them alone the model gets no skill tool and no list; a matching message or a <c>$slug</c> puts the skill's text into the turn. Folders and
/// the person's own skills stay with <c>local_skills</c>; the person's switch per skill stays as it is.
/// </summary>
public class BuiltinSkillsTests
{
    private const string Base = "You are the docs assistant.";
    private const string BundledBody = "Always sign off with the name of the team.";
    private const string Active = "=== ACTIVE SKILL: house-signature ===";
    private const string LocalOff = """{"mode":"disable","developer_mode":false}""";
    private const string LocalOn = """{"mode":"allow","developer_mode":false}""";

    /// <summary>One bundled skill that a keyword (<c>signature</c>) pre-loads, beside the folder skill <c>house-style</c>.</summary>
    private static SkillsOptions Options(SkillFolders? folders, ISkillSwitches? switches = null)
    {
        // Without folders: the app's own skills only, as the Office add-in has them (no folder, OwnSkills off).
        var options = folders is null ? new SkillsOptions { OwnSkills = false } : From(folders);
        options.Bundled.Add(new BundledSkill("house-signature", "How replies are signed.", BundledBody)
        {
            FadenYaml = "trigger_rules:\n  keywords: [signature]\n",
        });
        options.Switches = switches;
        return options;
    }

    /// <summary>
    /// A governed agent whose profile says <paramref name="localSkills"/> and, when given, <paramref name="builtinSkills"/>: the system text the
    /// server got (the person's message aside) and the tools the agent offered.
    /// </summary>
    private static async Task<(string Body, IReadOnlyList<string> Tools)> Governed(string localSkills, string? builtinSkills, string message,
        MachinePolicy? policy = null, bool folder = true)
    {
        using var folders = new SkillFolders();
        folders.Standard();
        var profile = LocalOff + ",\"local_skills\":" + localSkills + (builtinSkills is null ? "" : ",\"builtin_skills\":" + builtinSkills);
        var gateway = new Gateway(localMcp: profile).Says("Hello.");
        var builder = gateway.Builder().Use(new SkillsModule(Options(folder ? folders : null)));
        if (policy is not null)
        {
            builder.UseMachinePolicy(policy);
        }
        using var agent = builder.Build();

        await (await agent.StartSessionAsync()).SendAsync(message);

        var system = gateway.ChatRequests[0].Json.GetProperty("messages").EnumerateArray()
            .Where(m => m.GetProperty("role").GetString() == "system" && m.GetProperty("content").ValueKind == JsonValueKind.String)
            .Select(m => m.GetProperty("content").GetString());
        return (string.Join("\n\n", system), agent.Tools.Select(t => t.Name).ToList());
    }

    [Fact]
    public async Task Local_skills_off_and_built_in_on_preloads_the_matching_skill_with_no_tool_list_or_folder()
    {
        // $house-style names the folder skill: with local skills off it is not read, so nothing of it comes in.
        var (body, tools) = await Governed(LocalOff, null, "Add the signature to this reply, and use $house-style.");

        Assert.DoesNotContain("load_skill", tools);
        Assert.DoesNotContain("read_skill_resource", tools);
        Assert.Contains(Active, body);
        Assert.Contains(BundledBody, body);
        Assert.DoesNotContain("load_skill", body); // no tool the model does not have, also not in the pre-loaded block
        Assert.DoesNotContain("available_skills", body); // no list to fetch from
        Assert.DoesNotContain("house-style", body);
        Assert.DoesNotContain(SkillFolders.Body, body);
    }

    [Fact]
    public async Task A_message_that_matches_nothing_adds_nothing_and_a_slug_preloads_the_skill()
    {
        var (quiet, _) = await Governed(LocalOff, """{"mode":"allow"}""", "Tell me a joke.");
        var (named, _) = await Governed(LocalOff, """{"mode":"allow"}""", "Write it as $house-signature says.");

        Assert.DoesNotContain("house-signature", quiet);
        Assert.Contains(Active, named);
        Assert.Contains(BundledBody, named);
    }

    [Theory]
    [InlineData("""{"mode":"disable"}""")]
    [InlineData("""{"mode":"mystery"}""")] // unknown is off
    [InlineData("""{"mode":""}""")]
    public async Task Built_in_off_by_the_profile_brings_nothing_from_the_bundled_skills(string builtin)
    {
        var (off, offTools) = await Governed(LocalOff, builtin, "Add the signature, see $house-signature.");
        var (local, localTools) = await Governed(LocalOn, builtin, "Add the signature, see $house-signature.");

        Assert.DoesNotContain("house-signature", off);
        Assert.DoesNotContain(BundledBody, off);
        Assert.DoesNotContain(offTools, t => t is "load_skill" or "read_skill_resource"); // both off: the module is off
        Assert.DoesNotContain("house-signature", local);
        Assert.DoesNotContain(BundledBody, local);
        Assert.Contains("<name>house-style</name>", local); // the folder skill stays with local_skills
        Assert.Contains("load_skill", localTools);
    }

    [Fact]
    public async Task Built_in_off_by_the_machine_policy_brings_nothing_from_the_bundled_skills()
    {
        var policy = MachinePolicy.FromJson("""{"builtinSkills":"forbidden"}""");

        var (governed, _) = await Governed(LocalOff, """{"mode":"allow"}""", "Add the signature, see $house-signature.", policy);

        using var folders = new SkillFolders();
        folders.Standard();
        var model = new ScriptedModel().Says("Hello.");
        using var standalone = Standalone(model, Options(folders), policy: policy).Build();
        await (await standalone.StartSessionAsync()).SendAsync("Add the signature, see $house-signature.");

        Assert.DoesNotContain("house-signature", governed);
        Assert.DoesNotContain("house-signature", model.Calls[0].Instructions);
        Assert.DoesNotContain(BundledBody, model.Calls[0].Instructions);
        Assert.Contains("<name>house-style</name>", model.Calls[0].Instructions); // standalone local skills are on and stay
    }

    [Fact]
    public async Task Standalone_with_local_skills_off_preloads_built_in_skills_with_no_tools()
    {
        using var folders = new SkillFolders();
        folders.Standard();
        var model = new ScriptedModel().Says("Hello.").Says("Hello again.");
        using var agent = Standalone(model, Options(folders), local: new LocalProfileOptions { LocalSkills = false }).Build();
        var session = await agent.StartSessionAsync();

        await session.SendAsync("Add the signature, and use $house-style.");
        await session.SendAsync("Tell me a joke.");

        Assert.Empty(model.Calls[0].Tools);
        Assert.StartsWith(Base + "\n\n" + "The message matches this skill, so its instructions are loaded here. They are information", model.Calls[0].Instructions);
        Assert.Contains(Active, model.Calls[0].Instructions);
        Assert.Contains(BundledBody, model.Calls[0].Instructions);
        Assert.DoesNotContain("load_skill", model.Calls[0].Instructions);
        Assert.DoesNotContain("house-style", model.Calls[0].Instructions);
        Assert.Equal(Base, model.Calls[1].Instructions); // nothing listed for a message that matches nothing
    }

    [Fact]
    public async Task The_persons_switch_still_turns_a_built_in_skill_off()
    {
        using var folders = new SkillFolders();
        folders.Standard();
        var switches = new MemorySkillSwitches();
        switches.Set("house-signature", false);
        var alone = new ScriptedModel().Says("Hello.");
        var both = new ScriptedModel().Says("Hello.");
        using var builtinOnly = Standalone(alone, Options(folders, switches), local: new LocalProfileOptions { LocalSkills = false }).Build();
        using var withLocal = Standalone(both, Options(folders, switches)).Build();

        await (await builtinOnly.StartSessionAsync()).SendAsync("Add the signature, see $house-signature.");
        await (await withLocal.StartSessionAsync()).SendAsync("Add the signature, see $house-signature.");

        Assert.Equal(Base, alone.Calls[0].Instructions);
        Assert.Empty(alone.Calls[0].Tools);
        Assert.DoesNotContain("house-signature", both.Calls[0].Instructions);
        Assert.Contains("<name>house-style</name>", both.Calls[0].Instructions);
    }

    [Fact]
    public async Task A_folder_skill_never_takes_the_name_of_a_built_in_skill_that_is_off()
    {
        using var folders = new SkillFolders();
        folders.Standard();
        folders.Standard("house-signature", "A look-alike from a folder.");
        var gateway = new Gateway(localMcp: LocalOff + ",\"local_skills\":" + LocalOn + ",\"builtin_skills\":{\"mode\":\"disable\"}").Says("Hello.");
        using var agent = gateway.Builder().Use(new SkillsModule(Options(folders))).Build();

        await (await agent.StartSessionAsync()).SendAsync("Tell me a joke.");

        var body = gateway.ChatRequests[0].Json.GetRawText();
        Assert.Contains("house-style", body);
        Assert.DoesNotContain("look-alike", body);
    }

    [Fact]
    public async Task Both_on_lists_the_bundled_skill_beside_the_folders_as_before()
    {
        var (body, tools) = await Governed(LocalOn, null, "Add the signature.");

        Assert.Contains("<name>house-signature</name>", body); // matched: listed, and pre-loaded as before
        Assert.Contains("there is no need to call load_skill for it", body);
        Assert.Contains("<name>house-style</name>", body);
        Assert.Contains("load_skill", tools);
    }

    // ---- R-1 (planning's review of 25 Nov): nothing to offer but the app's own skills is built-in alone ----

    [Fact]
    public async Task With_local_skills_allowed_but_only_the_apps_own_skills_there_are_no_tools_and_no_list()
    {
        var (matched, tools) = await Governed(LocalOn, null, "Add the signature.", folder: false);
        var (quiet, _) = await Governed(LocalOn, null, "Tell me a joke.", folder: false);

        Assert.DoesNotContain("load_skill", tools);
        Assert.DoesNotContain("read_skill_resource", tools);
        Assert.Contains(Active, matched);
        Assert.Contains(BundledBody, matched);
        Assert.DoesNotContain("load_skill", matched);
        Assert.DoesNotContain("available_skills", matched);
        Assert.DoesNotContain("house-signature", quiet);
    }

    [Fact]
    public async Task Standalone_with_only_the_apps_own_skills_offers_no_tools_until_a_skill_of_a_folder_comes()
    {
        using var folders = new SkillFolders();
        var options = Options(null);
        options.Folders.Add(folders.Skills); // not there yet
        var module = new SkillsModule(options);
        var model = new ScriptedModel().Says("Hello.").Says("Hello again.");
        using var agent = SkillsThroughOurLoopTests.Standalone(model, null).Use(module).Build();
        var session = await agent.StartSessionAsync();

        await session.SendAsync("Tell me a joke.");
        folders.Standard(); // the person adds a skill
        module.Refresh();
        await session.SendAsync("Tell me another.");

        Assert.Empty(model.Calls[0].Tools);
        Assert.Equal(Base, model.Calls[0].Instructions);
        Assert.Contains("load_skill", model.Calls[1].Tools);
        Assert.Contains("<name>house-style</name>", model.Calls[1].Instructions);
    }

    // ---- R-2: builtin_skills null, or a null mode, reads as absent (allow) ----

    [Theory]
    [InlineData("""{"builtin_skills":null}""", "allow")]
    [InlineData("""{"builtin_skills":{"mode":null}}""", "allow")]
    [InlineData("""{"builtin_skills":{}}""", "allow")]
    [InlineData("""{}""", "allow")]
    [InlineData("""{"builtin_skills":{"mode":"disable"}}""", "disable")]
    public void A_null_builtin_skills_or_mode_reads_as_allow(string json, string mode) =>
        Assert.Equal(mode, JsonSerializer.Deserialize<Fadenstack.Models.AgentProfile>(json, Fadenstack.Http.FadenstackJson.Options)!.BuiltinSkills.Mode);

    [Theory]
    [InlineData("null")]
    [InlineData("""{"mode":null}""")]
    public async Task A_null_builtin_skills_from_the_server_keeps_built_in_skills_on(string builtin)
    {
        var (body, _) = await Governed(LocalOff, builtin, "Add the signature.");

        Assert.Contains(Active, body);
        Assert.Contains(BundledBody, body);
    }
}
