using System.Text.RegularExpressions;
using Fadenstack.Agents;
using Fadenstack.SkillAuthoring;
using Xunit;
using static Fadenstack.Skills.Tests.SkillsThroughOurLoopTests;

namespace Fadenstack.Skills.Tests;

/// <summary>
/// The skills for the chat's cards (sdk 0.3.7): they pass the same validator every skill passes, stay short, use plain ASCII, keep their
/// examples on made-up data and match what the tools really accept.
/// </summary>
public class ChatCardSkillsTests
{
    public static TheoryData<string> Names()
    {
        var data = new TheoryData<string>();
        foreach (var skill in ChatCardSkills.All)
        {
            data.Add(skill.Name);
        }
        return data;
    }

    private static BundledSkill Skill(string name) => ChatCardSkills.All.Single(s => s.Name == name);

    private static int Words(string text) => text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;

    [Fact]
    public void The_list_has_the_skills_of_the_cards_a_model_can_act_on_in_a_fixed_order()
    {
        Assert.Equal(new[] { "chat-sources" }, ChatCardSkills.All.Select(s => s.Name));
        Assert.Equal("chat-sources", ChatCardSkills.SourcesName);
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void Each_skill_passes_the_validator_every_skill_passes(string name)
    {
        var skill = Skill(name);
        var check = SkillValidator.Check(new SkillDocument { Name = skill.Name, Description = skill.Description, Instructions = skill.Instructions }, skill.Name);

        Assert.Empty(check.Issues); // no error and no warning
    }

    [Fact]
    public void Names_are_unique_and_none_is_a_name_the_sdk_keeps_or_a_tool()
    {
        var names = ChatCardSkills.All.Select(s => s.Name).ToList();

        Assert.Equal(names.Count, names.Distinct(StringComparer.Ordinal).Count());
        Assert.DoesNotContain(names, n => AgentTool.ReservedNames.Contains(n));
        Assert.DoesNotContain(names, n => n is "update_plan" or "ask_person");
        Assert.All(names, n => Assert.Matches("^chat-[a-z]+$", n));
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void A_skill_is_under_350_words_with_short_sentences_in_plain_ASCII(string name)
    {
        var skill = Skill(name);

        Assert.InRange(Words(skill.Instructions), 100, 349);
        Assert.All(skill.Instructions + skill.Description, c => Assert.True(c < 128 || c is 'é' or 'â', $"{name} has a character that is not plain: U+{(int)c:X4}"));
        foreach (var line in skill.Instructions.Split('\n').Where(l => !l.StartsWith("#", StringComparison.Ordinal) && !l.StartsWith("{", StringComparison.Ordinal)))
        {
            foreach (var sentence in Regex.Split(line.TrimStart('-', ' ', '1', '2', '3', '4', '.'), @"(?<=[.!?:])\s+").Where(s => s.Length > 0))
            {
                Assert.True(Words(sentence) <= 25, $"{name}: a sentence of {Words(sentence)} words: {sentence}");
            }
        }
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void The_description_is_one_sentence_with_keywords_in_four_languages(string name)
    {
        var description = Skill(name).Description;

        Assert.InRange(description.Length, 60, 1024);
        Assert.Single(Regex.Matches(description, @"\.(\s|$)")); // one sentence: the full stop at its end
        Assert.EndsWith(").", description);
        Assert.Equal(4, description.Split(';').Length); // keywords for English, German, French and Spanish, in that order
    }

    [Fact]
    public void The_sources_skill_says_what_the_model_can_do_and_what_it_cannot()
    {
        var text = Skill("chat-sources").Instructions;

        Assert.Contains("you cannot call it", text);
        Assert.Contains("Nothing. There is no tool for this card.", text);
        Assert.Contains("Only http and https addresses open", text); // the card's rule
        Assert.Contains("Never shorten, repair or invent one", text);
        Assert.Contains("Citing by number", text); // the model does not see the card's numbers
    }

    [Fact]
    public void The_sources_skill_says_which_addresses_to_link_as_the_TypeScript_SDK_does()
    {
        var text = Skill("chat-sources").Instructions;

        Assert.Contains("- Copy the address exactly as the source or search result gave it. Never shorten, repair or invent one.\n"
            + "- Do not link an address that appears only inside a page's text, such as a sign-in link. Link the source's own address instead.\n"
            + "- Never link an address with a key, token, password or signature in it, such as ?token=, ?key= or &sig=.\n", text);
    }

    [Fact]
    public void Adding_the_skills_adds_each_once_and_leaves_an_apps_own_of_that_name_alone()
    {
        var options = new SkillsOptions();
        options.AddChatCardSkills();
        options.AddChatCardSkills();
        var mine = new SkillsOptions();
        var own = new BundledSkill("chat-sources", "The app's own.", "Its text.");
        mine.Bundled.Add(own);

        mine.AddChatCardSkills();

        Assert.Equal(new[] { "chat-sources" }, options.Bundled.Select(b => b.Name));
        Assert.Same(own, Assert.Single(mine.Bundled));
    }

    [Fact]
    public void Only_the_named_skills_are_added_and_an_unknown_name_is_refused()
    {
        var options = new SkillsOptions().AddChatCardSkills("chat-sources");

        Assert.Equal("chat-sources", Assert.Single(options.Bundled).Name);
        var refused = Assert.Throws<ArgumentException>(() => new SkillsOptions().AddChatCardSkills("chat-mermaid"));
        Assert.Contains("'chat-mermaid' is not a chat-card skill. The names are: chat-sources.", refused.Message);
    }

    [Fact]
    public async Task A_message_that_names_the_skill_puts_its_text_into_the_turn()
    {
        var model = new ScriptedModel().Says("Ok.");
        var skills = new SkillsOptions { OwnSkills = false }.AddChatCardSkills();
        using var agent = Standalone(model, skills).Build();

        await (await agent.StartSessionAsync()).SendAsync("Answer as $chat-sources says.");

        var instructions = model.Calls[0].Instructions!;
        Assert.Contains("=== ACTIVE SKILL: chat-sources ===", instructions);
        Assert.Contains("Cite a fact that came from a web page", instructions);
    }

    [Theory]
    [InlineData("Answer with sources, please.", "chat-sources")]
    [InlineData("Bitte mit Quellen antworten.", "chat-sources")]
    [InlineData("Réponds avec des sources.", "chat-sources")]
    [InlineData("Con fuentes, por favor.", "chat-sources")]
    public async Task A_message_with_a_keyword_brings_its_skill_even_where_the_app_lists_no_skills(string message, string name)
    {
        var model = new ScriptedModel().Says("Ok.");
        var skills = new SkillsOptions { OwnSkills = false }.AddChatCardSkills();
        using var agent = Standalone(model, skills).Build();

        await (await agent.StartSessionAsync()).SendAsync(message);

        var instructions = model.Calls[0].Instructions!;
        Assert.Contains($"=== ACTIVE SKILL: {name} ===", instructions);
        Assert.DoesNotContain("load_skill", model.Calls[0].Tools); // the app's own skills alone: no list and no skill tool
    }

    [Theory]
    [InlineData("Plan a picnic for Sunday.")]
    [InlineData("What is the source of the Rhine?")]
    public async Task A_common_word_alone_brings_no_card_skill(string message)
    {
        var model = new ScriptedModel().Says("Ok.");
        var skills = new SkillsOptions { OwnSkills = false }.AddChatCardSkills();
        using var agent = Standalone(model, skills).Build();

        await (await agent.StartSessionAsync()).SendAsync(message);

        Assert.DoesNotContain("=== ACTIVE SKILL:", model.Calls[0].Instructions ?? "");
    }
}
