using System.Globalization;
using Fadenstack.Agents.Tests;
using Fadenstack.UI.Parts;
using Fadenstack.UI.Services;
using Fadenstack.UI.ViewModels;
using Xunit;

namespace Fadenstack.UI.Tests;

/// <summary>An approval card for a tool that reaches outside the organisation (a web search) says so.</summary>
public class OutsideApprovalTests
{
    private static async Task<(string Label, string Reason)> CardAsync(AgentChatViewModel chat, string message)
    {
        var sending = chat.SendAsync(message);
        ApprovalPart? card = null;
        for (var i = 0; i < 500 && card is null; i++)
        {
            await Task.Delay(10);
            card = chat.Turns.LastOrDefault()?.Parts.ToSnapshot().OfType<ApprovalPart>().FirstOrDefault();
        }
        Assert.NotNull(card);
        var seen = (card!.ClassLabel, card.Reason);
        card.AllowCommand.Execute(null);
        await sending;
        return seen;
    }

    [Fact]
    public async Task It_says_that_what_it_is_given_leaves_the_organisation_not_what_its_class_means()
    {
        var gateway = new Gateway(contract: WebTools.Contract)
            .Calls(("call-1", "search_web", """{"query":"pumps"}""")).Says("Found some.")
            .Calls(("call-2", "fill_field", """{"query":"pumps"}""")).Says("Filled.")
            .Calls(("call-3", "publish_post", """{"query":"pumps"}""")).Says("Published.");
        var broker = new ApprovalBroker();
        var agent = gateway.Builder().AddTools(new WebTools()).UseApprovals(broker).Build();
        var chat = new AgentChatViewModel(agent, broker, InlineDispatcher.Instance, new AgentChatOptions
        {
            RenderInterval = TimeSpan.Zero, Preferences = new MemoryPreferenceStore(), AutomaticLanguage = CultureInfo.GetCultureInfo("en-GB"),
        });
        await chat.InitializeAsync();

        Assert.Equal(("Goes outside", "It works with another site: what it sends there leaves your organisation, and what comes back enters this chat."), await CardAsync(chat, "Search the web."));
        Assert.Equal(("Changes data", "It changes something, which can be changed back."), await CardAsync(chat, "Fill it in."));
        // A destructive one still says it cannot be undone.
        Assert.Equal(("Cannot be undone", "It may do something that cannot be undone."), await CardAsync(chat, "Publish it."));

        await chat.SetLanguageAsync("de");
        var card = chat.Turns[0].Parts.OfType<ApprovalPart>().Single();
        Assert.Equal(("Geht nach außen", "Es arbeitet mit einer anderen Website: Was es dorthin sendet, verlässt Ihre Organisation, und was zurückkommt, gelangt in diesen Chat."), (card.ClassLabel, card.Reason));
        Assert.Equal("", card.Target); // the tool does not say what it acts on
    }

    [Fact]
    public async Task A_card_shows_what_the_call_acts_on_as_the_tool_says_it()
    {
        var gateway = new Gateway(contract: WebTools.Contract).Calls(("call-1", "publish_post", """{"query":"e5"}""")).Says("Published.");
        var broker = new ApprovalBroker();
        var publish = new Fadenstack.Agents.AgentTool(Microsoft.Extensions.AI.AIFunctionFactory.Create(new Func<string, string>(_ => "published"), "publish_post"),
            Fadenstack.Tools.ToolClass.Destructive) { Describe = (args, _) => Task.FromResult<string?>($"button \"Publish\" on example.com ({args["query"]})") };
        var agent = gateway.Builder().AddTool(publish).UseApprovals(broker).Build();
        var chat = new AgentChatViewModel(agent, broker, InlineDispatcher.Instance, new AgentChatOptions
        {
            RenderInterval = TimeSpan.Zero, Preferences = new MemoryPreferenceStore(), AutomaticLanguage = CultureInfo.GetCultureInfo("en-GB"),
        });
        await chat.InitializeAsync();

        await CardAsync(chat, "Publish it.");

        Assert.Equal("button \"Publish\" on example.com (e5)", chat.Turns[0].Parts.OfType<ApprovalPart>().Single().Target);
    }

    [Fact]
    public void A_card_for_a_call_a_link_takes_out_of_the_granted_places_says_where_it_leads()
    {
        var request = new Fadenstack.Agents.ApprovalRequest
        {
            ToolName = "add_comment", ToolClass = Fadenstack.Tools.ToolClass.Write, LeadsOutside = @"D:\Payroll\salaries.xlsx",
        };

        var english = new ApprovalPart(request, ApprovalState.Pending, 200, new UiStrings(CultureInfo.GetCultureInfo("en-GB")));
        var german = new ApprovalPart(request, ApprovalState.Pending, 200, new UiStrings(CultureInfo.GetCultureInfo("de")));

        Assert.Equal(@"This path leads through a link outside the places you let it work in: to D:\Payroll\salaries.xlsx.", english.Reason);
        Assert.Equal(@"Dieser Pfad führt über eine Verknüpfung aus den Orten hinaus, in denen Sie es arbeiten lassen: zu D:\Payroll\salaries.xlsx.",
            german.Reason);
    }
}
