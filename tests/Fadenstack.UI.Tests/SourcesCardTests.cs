using Fadenstack.Agents;
using Fadenstack.Agents.Tests;
using Fadenstack.Client.Tests;
using Fadenstack.Governance;
using Fadenstack.UI.Parts;
using Fadenstack.UI.Services;
using Fadenstack.UI.ViewModels;
using Xunit;

namespace Fadenstack.UI.Tests;

/// <summary>The sources card (0.3.7): "Sources · 3 sites", a numbered row per source, one click to the page.</summary>
public class SourcesCardTests
{
    private static AgentChatViewModel Chat(Gateway gateway)
    {
        var broker = new ApprovalBroker();
        var agent = gateway.Builder(null).AddTools(new PageTools()).UseApprovals(broker).Build();
        return new AgentChatViewModel(agent, broker, InlineDispatcher.Instance, new AgentChatOptions { RenderInterval = TimeSpan.Zero });
    }

    private static async Task<(AgentChatViewModel Chat, CitationsPart Card)> Run(params object[] sources)
    {
        var gateway = new Gateway().Then(
            Gateway.Custom("faden.citations", new { tool = "web_search", sources }),
            Gateway.Text("Done."), Gateway.Finish("stop"), FakeServer.Done);
        var chat = Chat(gateway);
        await chat.InitializeAsync();
        await chat.SendAsync("Search.");
        return (chat, chat.Turns.Single().Parts.OfType<CitationsPart>().Single());
    }

    [Fact]
    public async Task Sources_with_addresses_are_a_card_of_sites_numbered_from_one()
    {
        var (_, card) = await Run(
            new { title = "Search results", url = "https://www.github.com/search?q=a2a" },
            new { title = "Security documentation", url = "https://kafka.apache.org/documentation/#security" },
            new { title = "More results", url = "https://GitHub.com/topics/a2a" });

        Assert.Equal("Sources · 2 sites", card.Title);
        Assert.True(card.HasSites);
        Assert.True(card.IsExpanded);
        Assert.True(card.ShowsRows);
        Assert.False(card.ShowsReferences);
        Assert.Equal(new[] { 1, 2, 3 }, card.Rows.Select(r => r.Number));
        Assert.Equal(new[] { "Search results", "Security documentation", "More results" }, card.Rows.Select(r => r.Title));
        Assert.Equal(new[] { "github.com", "kafka.apache.org", "github.com" }, card.Rows.Select(r => r.Site));
        Assert.All(card.Rows, r => Assert.True(r.OpenCommand.CanExecute(null)));
    }

    [Fact]
    public async Task One_site_is_singular()
    {
        var (_, card) = await Run(new { title = "A", url = "https://example.org/a" }, new { title = "B", url = "https://example.org/b" });

        Assert.Equal("Sources · 1 site", card.Title);
    }

    [Fact]
    public async Task Sources_without_addresses_keep_the_used_references_line()
    {
        var (_, card) = await Run(new { source = "manual.pdf", chunk = 3, score = 0.8 }, new { source = "wiring.docx" });

        Assert.Equal("Used 2 references", card.Title);
        Assert.False(card.HasSites);
        Assert.False(card.IsExpanded);
        Assert.False(card.ShowsRows);
        card.ToggleCommand.Execute(null);
        Assert.True(card.ShowsReferences);
        Assert.False(card.ShowsRows);
        Assert.All(card.Rows, r => Assert.False(r.OpenCommand.CanExecute(null)));
        Assert.Equal(("manual.pdf", "Part 3", null), (card.Rows[0].Title, card.Rows[0].Detail, card.Rows[0].Address));
    }

    [Fact]
    public async Task A_row_without_an_address_shows_but_has_no_link_while_the_others_open()
    {
        var (chat, card) = await Run(new { title = "Page", url = "https://example.org/p" }, new { source = "notes.docx" });
        var opened = new List<Uri>();
        chat.LinkRequested += (_, url) => opened.Add(url);

        Assert.Equal("Sources · 1 site", card.Title);
        Assert.Equal(new[] { true, false }, card.Rows.Select(r => r.HasAddress));
        card.Rows[1].OpenCommand.Execute(null);
        Assert.Empty(opened);
        card.Rows[0].OpenCommand.Execute(null);

        Assert.Equal(new Uri("https://example.org/p"), Assert.Single(opened));
    }

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("file:///C:/Windows/System32/cmd.exe")]
    [InlineData("ftp://example.org/a")]
    [InlineData("mailto:someone@example.org")]
    [InlineData("data:text/html,<b>x</b>")]
    [InlineData("https://user:secret@example.org/a")]
    [InlineData("/relative/path")]
    [InlineData("not a url at all")]
    [InlineData("")]
    public async Task Only_plain_http_and_https_addresses_become_links(string address)
    {
        var (chat, card) = await Run(new { title = "Page", url = address });
        var opened = new List<Uri>();
        chat.LinkRequested += (_, url) => opened.Add(url);

        var row = Assert.Single(card.Rows);
        Assert.False(row.HasAddress);
        Assert.Null(row.Address);
        Assert.False(card.HasSites);
        Assert.False(row.OpenCommand.CanExecute(null));
        row.OpenCommand.Execute(null);
        Assert.Empty(opened);
    }

    [Fact]
    public async Task The_uri_field_is_read_when_there_is_no_url()
    {
        var (_, card) = await Run(new { title = "Page", uri = "https://docs.example.org/guide" });

        Assert.Equal("docs.example.org", Assert.Single(card.Rows).Site);
    }

    [Fact]
    public async Task A_row_opens_in_one_click_through_the_panels_link_event()
    {
        var (chat, card) = await Run(new { title = "Search results", url = "https://github.com/search?q=a2a" });
        var opened = new List<Uri>();
        chat.LinkRequested += (_, url) => opened.Add(url);

        card.Rows[0].OpenCommand.Execute(null);

        Assert.Equal(new Uri("https://github.com/search?q=a2a"), Assert.Single(opened));
    }

    [Fact]
    public async Task Titles_from_the_outside_are_one_clean_capped_line_of_plain_text()
    {
        var long_ = new string('x', 400);
        var (_, card) = await Run(
            new { title = "Line one\n\nline two\t[click](https://evil.example)\u202E\u200B", url = "https://example.org/a" },
            new { title = long_, url = "https://example.org/b" },
            new { title = "   ", url = "https://example.org/c" });

        Assert.Equal("Line one line two [click](https://evil.example)", card.Rows[0].Title);
        Assert.Equal(200, card.Rows[1].Title.Length);
        Assert.EndsWith("\u2026", card.Rows[1].Title);
        Assert.Equal("example.org", card.Rows[2].Title); // nothing to show: the site stands in
    }

    [Fact]
    public async Task A_card_shows_at_most_one_hundred_rows()
    {
        var sources = Enumerable.Range(1, 130).Select(i => (object)new { title = "Page " + i, url = "https://example.org/" + i }).ToArray();

        var (_, card) = await Run(sources);

        Assert.Equal(CitationsPart.MaxRows, card.Rows.Count);
        Assert.Equal(CitationsPart.MaxRows, card.Citations.Count);
    }

    [Fact]
    public async Task A_second_event_adds_to_the_same_card_and_opens_a_closed_one_that_gets_its_first_address()
    {
        var gateway = new Gateway().Then(
            Gateway.Custom("faden.citations", new { tool = "knowledge_search", sources = new object[] { new { source = "manual.pdf" } } }),
            Gateway.Custom("faden.citations", new { tool = "web_search", sources = new object[] { new { title = "Page", url = "https://example.org/p" } } }),
            Gateway.Text("Done."), Gateway.Finish("stop"), FakeServer.Done);
        var chat = Chat(gateway);
        await chat.InitializeAsync();

        await chat.SendAsync("Search.");

        var card = chat.Turns.Single().Parts.OfType<CitationsPart>().Single();
        Assert.Equal(("Sources · 1 site", 2, true), (card.Title, card.Rows.Count, card.IsExpanded));
        Assert.Equal(new[] { 1, 2 }, card.Rows.Select(r => r.Number));
    }

    [Fact]
    public async Task A_screen_reader_hears_the_title_and_site_for_a_link_and_the_title_for_the_rest()
    {
        var (_, card) = await Run(new { title = "Search results", url = "https://github.com/s" }, new { source = "notes.docx", chunk = 2 });

        Assert.Equal("Open Search results on github.com", card.Rows[0].AccessibleName);
        Assert.Equal("notes.docx, Part 2", card.Rows[1].AccessibleName);
    }

    [Fact]
    public async Task The_card_follows_the_panels_language()
    {
        var (chat, card) = await Run(
            new { title = "Search results", url = "https://github.com/s" },
            new { title = "Docs", url = "https://kafka.apache.org/d" },
            new { source = "manual.pdf", chunk = 3 });
        var changed = new List<string?>();
        card.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        Assert.Equal("Part 3", card.Rows[2].Detail);

        await chat.SetLanguageAsync("de");
        Assert.Equal("Teil 3", card.Rows[2].Detail);
        Assert.Equal("Quellen · 2 Websites", card.Title);
        Assert.Equal("Search results auf github.com öffnen", card.Rows[0].AccessibleName);
        Assert.Contains(string.Empty, changed);

        await chat.SetLanguageAsync("fr");
        Assert.Equal("Sources · 2 sites", card.Title);
        Assert.Equal("Ouvrir Search results sur github.com", card.Rows[0].AccessibleName);

        await chat.SetLanguageAsync("zh-Hans");
        Assert.Equal("来源 · 2 个网站", card.Title);
        Assert.Equal("在 github.com 打开 Search results", card.Rows[0].AccessibleName);
    }

    [Fact]
    public async Task A_card_a_host_builds_gets_the_chats_link_path_when_it_is_added_to_a_turn()
    {
        var (chat, _) = await Run(new { title = "Page", url = "https://example.org/p" });
        var own = new CitationsPart(new[] { new Citation("Mine", null, null, new Uri("https://example.net/m")) });
        var opened = new List<Uri>();
        chat.LinkRequested += (_, url) => opened.Add(url);

        chat.Turns.Single().AddPart(own);
        own.Rows[0].OpenCommand.Execute(null);

        Assert.Equal(new Uri("https://example.net/m"), Assert.Single(opened));
        Assert.Equal("example.net", own.Citations[0].Site);
    }

    [Fact]
    public void A_part_that_no_turn_holds_does_nothing_when_a_row_is_clicked()
    {
        var card = new CitationsPart(new[] { new Citation("Mine", null, null, new Uri("https://example.net/m")) });

        card.Rows[0].OpenCommand.Execute(null);

        Assert.Equal("Sources · 1 site", card.Title);
    }

    [Fact]
    public void A_citation_made_the_old_way_has_no_address_and_no_site()
    {
        var citation = new Citation("manual.pdf", "Part 3", 0.8);

        Assert.Null(citation.Address);
        Assert.Null(citation.Site);
    }

    private static Citation Page(int i) => new($"Page {i}", null, null, new Uri($"https://site{i}.example.org/"));

    [Fact]
    public async Task Five_sites_open_by_themselves_and_six_start_folded_so_the_answer_stays_in_view()
    {
        var six = Enumerable.Range(1, 6).Select(i => (object)new { title = $"Page {i}", url = $"https://site{i}.example.org/" }).ToArray();

        var (_, five) = await Run(six.Take(5).ToArray());
        var (_, many) = await Run(six);

        Assert.True(five.IsExpanded);
        Assert.False(many.IsExpanded);
        Assert.Equal("Sources · 6 sites", many.Title);
        many.ToggleCommand.Execute(null);
        Assert.True(many.ShowsRows);
    }

    [Fact]
    public void A_list_that_grows_past_five_folds_unless_the_person_opened_it()
    {
        var card = new CitationsPart(Enumerable.Range(1, 3).Select(Page));
        Assert.True(card.IsExpanded);
        card.Add(Enumerable.Range(4, 3).Select(Page));
        Assert.False(card.IsExpanded);

        var opened = new CitationsPart(Enumerable.Range(1, 3).Select(Page));
        opened.ToggleCommand.Execute(null);
        opened.ToggleCommand.Execute(null);
        opened.Add(Enumerable.Range(4, 3).Select(Page));
        Assert.True(opened.IsExpanded);
    }

    [Fact]
    public void A_citation_still_deconstructs_into_its_three_parts_of_before()
    {
        var (title, detail, score) = new Citation("Handbook", "Part 2", 0.8);

        Assert.Equal(("Handbook", "Part 2", (double?)0.8), (title, detail, score));
    }
}
