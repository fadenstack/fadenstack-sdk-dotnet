using System.Globalization;
using System.Text;
using Fadenstack.Agents;
using Fadenstack.Agents.Tests;
using Fadenstack.Client.Tests;
using Fadenstack.Governance;
using Fadenstack.UI.Parts;
using Fadenstack.UI.Services;
using Fadenstack.UI.ViewModels;
using Xunit;

namespace Fadenstack.UI.Tests;

/// <summary>Copying an answer in the chat: marked through the agent where it marks, never copied when it cannot get its mark.</summary>
public class CopyTests
{
    /// <summary>A marker as the provenance module is for the chat: it wraps the HTML, or refuses.</summary>
    private sealed class FakeMarker : IAnswerCopyMarker
    {
        public bool Refuse { get; init; }

        /// <summary>Copies without the mark: the organisation's server adds none (<c>"off"</c>), or the device could not sign it (<c>"unsigned"</c>).</summary>
        public string? Without { get; init; }

        /// <summary>The marking fails on its own.</summary>
        public bool Fails { get; init; }

        public List<AnswerCopy> Seen { get; } = new();

        public Task<MarkedCopy> MarkAsync(AnswerCopy copy, CancellationToken cancellationToken = default)
        {
            Seen.Add(copy);
            if (Fails)
            {
                throw new IOException("The record could not be kept.");
            }
            if (Refuse)
            {
                return Task.FromResult(new MarkedCopy(copy.Text, null, null, false) { Refused = true });
            }
            if (Without is not null)
            {
                return Task.FromResult(new MarkedCopy(copy.Text, copy.Html, null, false) { MarkingOff = Without == "off", Unsigned = Without == "unsigned" });
            }
            return Task.FromResult(copy.IsCode
                ? new MarkedCopy(copy.Text, copy.Html, null, false) { ExemptBecause = "code" }
                : new MarkedCopy(copy.Text, "<span data-ai-generated=\"r-1\">" + copy.Html + "</span>", "r-1", true));
        }
    }

    private static async Task<(AgentChatViewModel Chat, NoClipboard Clipboard, FakeMarker Marker)> AnsweredAsync(bool refuse = false, bool withMarker = true,
        string? without = null, bool fails = false)
    {
        var marker = new FakeMarker { Refuse = refuse, Without = without, Fails = fails };
        var gateway = new Gateway().Then(Gateway.Text("Hello **Jane**"), Gateway.Finish("stop"), FakeServer.Done);
        var broker = new ApprovalBroker();
        var builder = gateway.Builder().UseApprovals(broker);
        if (withMarker)
        {
            builder.UseAnswerCopyMarker(_ => marker);
        }
        var clipboard = new NoClipboard();
        var chat = new AgentChatViewModel(builder.Build(), broker, InlineDispatcher.Instance,
            new AgentChatOptions { RenderInterval = TimeSpan.Zero, Clipboard = clipboard });
        await chat.InitializeAsync();
        await chat.SendAsync("Greet Jane.");
        return (chat, clipboard, marker);
    }

    [Fact]
    public async Task A_copy_puts_the_text_and_the_marked_html_on_the_clipboard_and_says_copied()
    {
        var (chat, clipboard, marker) = await AnsweredAsync();
        var turn = chat.Turns.Single();

        await ((CommunityToolkit.Mvvm.Input.IAsyncRelayCommand)turn.CopyCommand).ExecuteAsync(null);

        Assert.Equal("Hello **Jane**", clipboard.LastText); // the plain text is as it was
        Assert.Equal("<span data-ai-generated=\"r-1\"><p>Hello <strong>Jane</strong></p></span>", clipboard.LastHtml);
        Assert.Equal(("Hello **Jane**", turn.Id, chat.CurrentSessionId), (marker.Seen.Single().Text, marker.Seen.Single().Turn, marker.Seen.Single().Chat));
        Assert.Equal("Copied", turn.CopyStatus);
        Assert.True(turn.HasCopyStatus);
        Assert.False(turn.CanCloseCopyStatus); // a tick goes by itself
        Assert.False(turn.CloseCopyStatusCommand.CanExecute(null));
    }

    [Fact]
    public async Task Without_a_marker_the_copy_is_the_text_and_its_html_as_before()
    {
        var (chat, clipboard, _) = await AnsweredAsync(withMarker: false);

        await ((CommunityToolkit.Mvvm.Input.IAsyncRelayCommand)chat.Turns.Single().CopyCommand).ExecuteAsync(null);

        Assert.Equal(("Hello **Jane**", "<p>Hello <strong>Jane</strong></p>"), (clipboard.LastText, clipboard.LastHtml));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // a marking that fails on its own: before 0.3.5 the copy went on unmarked (ASVS 5.0 V16.5.3)
    public async Task When_the_copy_cannot_get_its_mark_nothing_is_copied_and_the_person_is_told(bool fails)
    {
        var (chat, clipboard, _) = await AnsweredAsync(refuse: !fails, fails: fails);
        var turn = chat.Turns.Single();

        await ((CommunityToolkit.Mvvm.Input.IAsyncRelayCommand)turn.CopyCommand).ExecuteAsync(null);

        Assert.Null(clipboard.LastText);
        Assert.Null(clipboard.LastHtml);
        Assert.Equal("Not copied: it could not be marked as AI-generated. Try again later.", turn.CopyStatus);
        await Task.Delay(3_500); // a sentence to read: it stays past the 3 s of "Copied", with no time limit (WCAG 2.2.1)
        Assert.Equal("Not copied: it could not be marked as AI-generated. Try again later.", turn.CopyStatus);
        Assert.True(turn.CanCloseCopyStatus);

        turn.CloseCopyStatusCommand.Execute(null);

        Assert.Equal(("", false, false), (turn.CopyStatus, turn.HasCopyStatus, turn.CanCloseCopyStatus));
    }

    [Fact]
    public async Task A_refusal_copied_again_still_stays_until_it_is_closed()
    {
        var (chat, _, _) = await AnsweredAsync(refuse: true);
        var turn = chat.Turns.Single();
        var copy = (CommunityToolkit.Mvvm.Input.IAsyncRelayCommand)turn.CopyCommand;

        await copy.ExecuteAsync(null);
        turn.CloseCopyStatusCommand.Execute(null);
        await copy.ExecuteAsync(null);

        Assert.Equal("Not copied: it could not be marked as AI-generated. Try again later.", turn.CopyStatus);
        Assert.True(turn.CanCloseCopyStatus);
        Assert.True(turn.CloseCopyStatusCommand.CanExecute(null));
    }

    [Theory]
    [InlineData("off", "No AI mark: your organisation's server adds no AI marks. Where you use the text, say that it is AI-generated.")]
    [InlineData("unsigned", "No AI mark: it could not be signed. Where you use the text, say that it is AI-generated.")]
    public async Task A_copy_without_its_mark_is_copied_and_says_why_until_it_is_closed(string without, string note)
    {
        var (chat, clipboard, _) = await AnsweredAsync(without: without);
        var turn = chat.Turns.Single();

        await ((CommunityToolkit.Mvvm.Input.IAsyncRelayCommand)turn.CopyCommand).ExecuteAsync(null);

        Assert.Equal(("Hello **Jane**", "<p>Hello <strong>Jane</strong></p>"), (clipboard.LastText, clipboard.LastHtml));
        Assert.Equal(note, turn.CopyStatus);
        await Task.Delay(3_500); // past the 3 s of "Copied": a sentence to read has no time limit
        Assert.Equal(note, turn.CopyStatus);
        Assert.True(turn.CanCloseCopyStatus);

        turn.CloseCopyStatusCommand.Execute(null);

        Assert.Equal("", turn.CopyStatus);
    }

    [Theory]
    [InlineData("provenance_off", "Placed without an AI mark", "Your organisation's server adds no AI marks. Where you use the text, say that it is AI-generated.")]
    [InlineData("provenance_unsigned", "Placed without an AI mark", "It could not be signed. Where you use the text, say that it is AI-generated.")]
    public void A_tool_that_wrote_without_the_mark_says_so_in_the_panels_words(string outcome, string title, string message)
    {
        var notice = new GovernanceNotice { Outcome = outcome, Stage = "tool", Category = "provenance", Message = "The SDK's own words." };

        var part = NoticePart.From(notice, UiStrings.For(CultureInfo.GetCultureInfo("en")));

        Assert.Equal((title, message), (part.Title, part.Message));
        part.Retext(UiStrings.For(CultureInfo.GetCultureInfo("de")));
        Assert.Equal("Ohne KI-Kennzeichen eingefügt", part.Title);
        Assert.DoesNotContain("SDK", part.Message);
    }

    [Fact]
    public void The_notice_that_the_rule_could_not_be_read_is_not_shown()
    {
        // The app gets it (the agent's event, the transcript); the panel does not: content still goes only with its signed record.
        var turn = new TurnViewModel(null, "q", DateTimeOffset.UtcNow, 100);
        var unread = new GovernanceNotice { Outcome = "provenance_policy_unread", Stage = "tool", Category = "provenance", Message = "unread" };

        turn.AddNotice(unread);
        turn.AddRestoredNotice(unread);
        turn.AddNotice(new GovernanceNotice { Outcome = "provenance_off", Stage = "tool", Category = "provenance", Message = "off" });

        Assert.Equal("Placed without an AI mark", Assert.Single(turn.Parts.OfType<NoticePart>()).Title);
    }

    [Fact]
    public void Every_new_marking_text_exists_in_five_languages()
    {
        string[] keys = { "CopyRefused", "UnmarkedNote", "UnsignedNote", "Notice_provenance_off", "MarkingSwitchedOff", "Notice_provenance_unsigned", "MarkingUnsigned" };
        foreach (var tag in new[] { "en", "de", "fr", "es", "zh-Hans" })
        {
            var s = UiStrings.For(CultureInfo.GetCultureInfo(tag));
            Assert.All(keys, key => Assert.NotEqual(key, s[key]));
            Assert.All(keys.Skip(1), key => Assert.True(tag == "en" || s[key] != UiStrings.For(CultureInfo.GetCultureInfo("en"))[key], tag + " " + key));
        }
    }

    [Fact]
    public async Task A_code_block_is_copied_as_it_is_and_goes_through_the_marker_as_code()
    {
        var gateway = new Gateway().Then(Gateway.Text("```\nvar x = 1;\n```"), Gateway.Finish("stop"), FakeServer.Done);
        var marker = new FakeMarker();
        var broker = new ApprovalBroker();
        var clipboard = new NoClipboard();
        var chat = new AgentChatViewModel(gateway.Builder().UseApprovals(broker).UseAnswerCopyMarker(_ => marker).Build(), broker, InlineDispatcher.Instance,
            new AgentChatOptions { RenderInterval = TimeSpan.Zero, Clipboard = clipboard });
        await chat.InitializeAsync();
        await chat.SendAsync("Code.");
        var part = chat.Turns.Single().Parts.OfType<Fadenstack.UI.Parts.MarkdownPart>().Single();

        part.CopyCodeCommand.Execute(part.Blocks.OfType<Fadenstack.UI.Markdown.CodeBlock>().Single());

        Assert.True(marker.Seen.Single().IsCode);
        Assert.Equal("var x = 1;", clipboard.LastText);
        Assert.Null(clipboard.LastHtml);
    }

    [Fact]
    public void The_cf_html_header_has_correct_offsets_and_reads_back_the_fragment()
    {
        var fragment = "<p>Grüße 你好 <b>there</b></p>";

        var cf = ClipboardHtml.ToCfHtml(fragment);

        var bytes = Encoding.UTF8.GetBytes(cf);
        int Header(string name) => int.Parse(cf.Substring(cf.IndexOf(name + ":", StringComparison.Ordinal) + name.Length + 1, 10));
        Assert.Equal(fragment, Encoding.UTF8.GetString(bytes, Header("StartFragment"), Header("EndFragment") - Header("StartFragment")));
        Assert.StartsWith("<html>", Encoding.UTF8.GetString(bytes, Header("StartHTML"), 6));
        Assert.Equal(bytes.Length, Header("EndHTML"));
        Assert.Equal(fragment, ClipboardHtml.FromCfHtml(cf));
        Assert.StartsWith("Version:0.9\r\nStartHTML:0000000", cf);
        Assert.Contains("<!--StartFragment-->" + fragment + "<!--EndFragment-->", cf);
    }
}
