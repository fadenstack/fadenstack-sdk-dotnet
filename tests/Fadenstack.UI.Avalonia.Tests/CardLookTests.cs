using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Fadenstack.UI.Parts;
using Fadenstack.UI.ViewModels;
using Xunit;

namespace Fadenstack.UI.Avalonia.Tests;

/// <summary>
/// How the chat's new cards (0.3.8) look in every language and at the widths a host gives (Office's pane is about 380 px, a narrow
/// pane 320): every text whole and inside its card and the pane, the card's corners the theme's 12 px, the texts the language's,
/// every control named for a screen reader, and a live language switch reaching all of it. One section per card.
/// </summary>
public class CardLookTests
{
    public static TheoryData<string, double> EachLanguageAndWidth()
    {
        var data = new TheoryData<string, double>();
        foreach (var language in new[] { "en", "de", "fr", "es", "zh-Hans" })
        {
            foreach (var width in new[] { 320.0, 380.0, 480.0 })
            {
                data.Add(language, width);
            }
        }
        return data;
    }

    private static double Right(Visual v, Visual of) => v.TranslatePoint(new Point(v.Bounds.Width, 0), of)!.Value.X;

    /// <summary>Drawn whole: its box is at least as large as what it asked for (less its margin).</summary>
    private static void Whole(Control c, string what)
    {
        var wanted = c.DesiredSize;
        Assert.True(c.Bounds.Width + 0.5 >= wanted.Width - c.Margin.Left - c.Margin.Right, $"{what} is cut: {c.Bounds.Width:0.#} of {wanted.Width:0.#} wide");
        Assert.True(c.Bounds.Height + 0.5 >= wanted.Height - c.Margin.Top - c.Margin.Bottom, $"{what} is cut: {c.Bounds.Height:0.#} of {wanted.Height:0.#} high");
    }

    private static CornerRadius Resource(string key) =>
        Application.Current!.TryGetResource(key, Application.Current.ActualThemeVariant, out var value) ? (CornerRadius)value! : default;

    private static UiStrings Strings(string language) => UiStrings.For(CultureInfo.GetCultureInfo(language));

    /// <summary>A host whose last turn gets the card.</summary>
    private static async Task<(ChatHost Host, TurnViewModel Turn)> OpenAsync(double width)
    {
        var host = await ChatHost.OpenAsync(1, width: width);
        var turn = host.Chat.Turns[^1];
        return (host, turn);
    }

    /// <summary>Adds the card, then switches the language, as a live switch does.</summary>
    private static async Task ShowAsync(ChatHost host, TurnViewModel turn, ResponsePart part, string language)
    {
        turn.AddPart(part);
        await host.Chat.SetLanguageAsync(language);
        await host.PumpAsync();
    }

    /// <summary>Every visible text of a card is whole and inside the card's padding.</summary>
    private static void TextsFit(Border card, string what)
    {
        var right = card.Bounds.Width - card.Padding.Right + 0.5;
        foreach (var text in card.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible && !string.IsNullOrEmpty(t.Text)))
        {
            Whole(text, $"{what}: '{text.Text}'");
            Assert.True(Right(text, card) <= right, $"{what}: '{text.Text}' runs out of its card: {Right(text, card):0.#} > {right:0.#}");
        }
    }

    // -- sources -------------------------------------------------------------------------------------

    [AvaloniaTheory]
    [MemberData(nameof(EachLanguageAndWidth))]
    public async Task The_sources_card_fits_the_pane_and_speaks_the_language(string language, double width)
    {
        var (host, turn) = await OpenAsync(width);
        using var _ = host;
        var card = new CitationsPart(new[]
        {
            new Citation("Search results", null, null, new Uri("https://www.github.com/search?q=a2a")),
            new Citation("Security documentation for the Kafka project, with encryption, authentication and authorization", null, null,
                new Uri("https://kafka.apache.org/documentation/#security")),
            new Citation("notes.docx", "Part 2", null, null, 2),
        }, turn.Strings);
        await ShowAsync(host, turn, card, language);
        var strings = Strings(language);
        var what = $"{language} {width}: sources card";

        var box = host.View.GetVisualDescendants().OfType<Border>().Single(b => b.Classes.Contains("sources") && b.DataContext == card);
        Assert.DoesNotContain("plain", box.Classes);
        Assert.Equal(Resource("Fadenstack.Radius"), box.CornerRadius);
        Assert.Equal(12, box.CornerRadius.TopLeft);
        Assert.True(Right(box, host.View) <= host.View.Bounds.Width + 0.5, $"{what} runs out of the pane: {Right(box, host.View):0.#} > {host.View.Bounds.Width:0.#}");
        TextsFit(box, what);

        // The header says how many sites (two: the third source has no address), and is a named button.
        Assert.Equal(strings.SourcesTitle(2), card.Title);
        var header = box.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("fold"));
        Assert.Equal(card.Title, AutomationProperties.GetName(header));
        Assert.Contains(header.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == strings.SourcesTitle(2));

        // Each row: its number, its title, its site; a row with an address is a button named for what it opens.
        var rows = box.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("source") && b.IsEffectivelyVisible).ToList();
        Assert.Equal(2, rows.Count);
        Assert.Equal(strings.SourceOpenName("Search results", "github.com"), AutomationProperties.GetName(rows[0]));
        Assert.Equal(strings.SourceOpenName(card.Rows[1].Title, "kafka.apache.org"), AutomationProperties.GetName(rows[1]));
        Assert.All(rows, r =>
        {
            Assert.True(r.Focusable && r.IsTabStop, $"{what}: a row can not be reached with the keyboard");
            Assert.True(Right(r, box) <= box.Bounds.Width - box.Padding.Right + 0.5, $"{what}: a row runs out of its card");
        });
        var texts = box.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).Select(t => t.Text).ToList();
        Assert.Contains("1", texts);
        Assert.Contains("2", texts);
        Assert.Contains("3", texts);
        Assert.Contains("github.com", texts);
        Assert.Contains("kafka.apache.org", texts);
        Assert.Contains("notes.docx", texts);
        Assert.Contains(strings.Part(2), texts); // told again in the new language, not as it came in

        // The row without an address shows, with no button for it.
        var plainRow = box.GetVisualDescendants().OfType<Grid>().Single(g => g.Classes.Contains("source") && g.IsEffectivelyVisible);
        Assert.Equal(card.Rows[2], plainRow.DataContext);
        Assert.Empty(plainRow.GetVisualDescendants().OfType<Button>());
    }

    [AvaloniaFact]
    public async Task A_row_with_an_address_opens_it_with_one_click()
    {
        var (host, turn) = await OpenAsync(380);
        using var _ = host;
        var card = new CitationsPart(new[] { new Citation("Search results", null, null, new Uri("https://github.com/search?q=a2a")) }, turn.Strings);
        await ShowAsync(host, turn, card, "en");
        var opened = new List<Uri>();
        host.Chat.LinkRequested += (_, url) => opened.Add(url);

        var row = host.View.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("source") && b.IsEffectivelyVisible);
        Assert.Same(card.Rows[0].OpenCommand, row.Command);
        row.Command!.Execute(null);

        Assert.Equal(new Uri("https://github.com/search?q=a2a"), Assert.Single(opened));
    }

    [AvaloniaFact]
    public async Task Sources_without_addresses_keep_the_folded_line_without_a_card()
    {
        var (host, turn) = await OpenAsync(380);
        using var _ = host;
        var card = new CitationsPart(new[] { new Citation("manual.pdf", "Part 3", 0.8), new Citation("wiring.docx", null, null) }, turn.Strings);
        await ShowAsync(host, turn, card, "en");

        var box = host.View.GetVisualDescendants().OfType<Border>().Single(b => b.Classes.Contains("sources") && b.DataContext == card);
        Assert.Contains("plain", box.Classes);
        Assert.Equal(0, box.BorderThickness.Left);
        Assert.Contains(box.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "Used 2 references");
        Assert.DoesNotContain(box.GetVisualDescendants().OfType<TextBlock>(), t => t.IsEffectivelyVisible && t.Text == "manual.pdf");
        card.ToggleCommand.Execute(null);
        await host.PumpAsync();
        Assert.Contains(box.GetVisualDescendants().OfType<TextBlock>(), t => t.IsEffectivelyVisible && t.Text == "manual.pdf");
    }
}
