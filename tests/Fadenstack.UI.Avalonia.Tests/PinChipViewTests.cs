using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Fadenstack.Agents;
using Fadenstack.UI.ViewModels;
using Xunit;

namespace Fadenstack.UI.Avalonia.Tests;

/// <summary>
/// "Keep attached" in the Avalonia skin (sdk 0.3.7): a "+" on an implicit chip that is on, can be kept and is not kept yet. A click
/// keeps what the chip holds as a chip of its own. Its name is in the panel's language, and eight chips leave the field in the pane.
/// </summary>
public class PinChipViewTests
{
    private static AttachmentViewModel Mail(string title, string? id, bool pinnable = true, bool isImplicit = true) =>
        new(title, "Inbox", _ => Task.FromResult<MessageAttachment?>(new MessageAttachment { Title = title, Content = "body of " + title, Kind = "email" }), isImplicit)
        { Id = id, IsPinnable = pinnable };

    private static List<Button> Named(ChatHost host, string name) =>
        host.View.GetVisualDescendants().OfType<Button>().Where(b => AutomationProperties.GetName(b) == name).ToList();

    private static List<Button> Keep(ChatHost host) => Named(host, host.Chat.Strings.PinAttachment).Where(b => b.IsEffectivelyVisible).ToList();

    private static List<Border> Chips(ChatHost host) =>
        host.View.GetVisualDescendants().OfType<Border>().Where(b => b.Classes.Contains("chip") && b.DataContext is AttachmentViewModel).ToList();

    private static double Right(Visual v, Visual of) => v.TranslatePoint(new Point(v.Bounds.Width, 0), of)!.Value.X;

    private static double Bottom(Visual v, Visual of) => v.TranslatePoint(new Point(0, v.Bounds.Height), of)!.Value.Y;

    private static void Whole(Control c, string what)
    {
        var wanted = c.DesiredSize;
        Assert.True(c.Bounds.Width + 0.5 >= wanted.Width - c.Margin.Left - c.Margin.Right, $"{what} is cut: {c.Bounds.Width:0.#} of {wanted.Width:0.#} wide");
        Assert.True(c.Bounds.Height + 0.5 >= wanted.Height - c.Margin.Top - c.Margin.Bottom, $"{what} is cut: {c.Bounds.Height:0.#} of {wanted.Height:0.#} high");
    }

    [AvaloniaFact]
    public async Task The_plus_shows_on_an_included_chip_that_can_be_kept_and_a_click_keeps_it()
    {
        using var host = await ChatHost.OpenAsync(1);
        var chip = Mail("Email from Anna", "mail-anna");
        var notKeepable = Mail("Open document", "doc", pinnable: false);
        host.Chat.Attachments.Add(chip);
        host.Chat.Attachments.Add(notKeepable);
        await host.PumpAsync();

        var plus = Assert.Single(Keep(host)); // the chip that cannot be kept has none
        Assert.Contains("icon", plus.Classes);
        Assert.Equal(host.Chat.Strings.PinAttachment, ToolTip.GetTip(plus));
        Assert.Same(chip, plus.DataContext);
        Assert.Same(chip, plus.CommandParameter);
        Assert.True(plus.Command!.CanExecute(plus.CommandParameter));

        chip.ToggleCommand.Execute(null); // switched off: nothing to keep
        await host.PumpAsync();
        Assert.Empty(Keep(host));
        chip.ToggleCommand.Execute(null);
        await host.PumpAsync();
        plus = Assert.Single(Keep(host));

        plus.Command!.Execute(plus.CommandParameter);
        await host.UntilAsync(() => host.Chat.Attachments.Count == 3);
        await host.PumpAsync();
        var kept = host.Chat.Attachments[0];
        Assert.Equal(("Email from Anna", false, "mail-anna"), (kept.Title, kept.IsImplicit, kept.Id));
        Assert.Equal(new[] { kept, chip, notKeepable }, host.Chat.Attachments);
        Assert.True(chip.IsPinned);
        Assert.Empty(Keep(host)); // kept: the plus is gone from the chip it came from

        var keptChip = Chips(host).Single(c => ReferenceEquals(c.DataContext, kept));
        Assert.Contains("removable", keptChip.Classes);
        Assert.DoesNotContain("implicit", keptChip.Classes);
        var remove = keptChip.GetVisualDescendants().OfType<Button>().Single(b => b.IsEffectivelyVisible && AutomationProperties.GetName(b) == host.Chat.Strings.RemoveAttachment);
        remove.Command!.Execute(remove.CommandParameter); // removed with its x: the plus is back
        await host.PumpAsync();
        Assert.Equal(new[] { chip, notKeepable }, host.Chat.Attachments);
        Assert.Same(chip, Assert.Single(Keep(host)).DataContext);
    }

    [AvaloniaFact]
    public async Task A_chip_pointed_at_the_next_item_offers_its_plus_again_and_the_kept_one_stays()
    {
        using var host = await ChatHost.OpenAsync(1);
        var chip = Mail("Email from Anna", "mail-anna");
        host.Chat.Attachments.Add(chip);
        await host.PumpAsync();
        var plus = Assert.Single(Keep(host));
        plus.Command!.Execute(plus.CommandParameter);
        await host.UntilAsync(() => host.Chat.Attachments.Count == 2);
        await host.PumpAsync();
        Assert.Empty(Keep(host)); // Anna's mail is kept: no plus on its chip

        chip.Update("Email from Ben", "Inbox", "mail-ben"); // the selection moves on: the chip, its Id with it
        await host.PumpAsync();
        Assert.Same(chip, Assert.Single(Keep(host)).DataContext);
        Assert.Equal(new[] { "Email from Anna", "Email from Ben" }, host.Chat.Attachments.Select(a => a.Title));
    }

    [AvaloniaFact]
    public async Task The_include_toggle_has_one_name_and_its_checked_state_says_on_or_off()
    {
        using var host = await ChatHost.OpenAsync(1);
        var chip = Mail("Email from Anna", "mail-anna");
        host.Chat.Attachments.Add(chip);
        await host.PumpAsync();
        var name = host.Chat.Strings.IncludeAttachment;
        var toggle = host.View.GetVisualDescendants().OfType<ToggleButton>().Single(t => AutomationProperties.GetName(t) == name);
        Assert.Equal(true, toggle.IsChecked);
        Assert.Equal(name, ControlAutomationPeer.CreatePeerForElement(toggle).GetName());

        chip.ToggleCommand.Execute(null); // off
        await host.PumpAsync();
        Assert.Equal(false, toggle.IsChecked);
        Assert.Equal(name, AutomationProperties.GetName(toggle)); // the name does not say on or off: a screen reader would read it twice
        Assert.Equal(name, ControlAutomationPeer.CreatePeerForElement(toggle).GetName());
        chip.ToggleCommand.Execute(null);
        await host.PumpAsync();
        Assert.Equal((true, name), (toggle.IsChecked, AutomationProperties.GetName(toggle)));
    }

    [AvaloniaFact]
    public async Task The_kept_chip_stays_when_the_host_replaces_the_live_one()
    {
        using var host = await ChatHost.OpenAsync(1);
        var first = Mail("Email from Anna", "mail-anna");
        host.Chat.Attachments.Add(first);
        await host.PumpAsync();
        var plus = Assert.Single(Keep(host));
        plus.Command!.Execute(plus.CommandParameter);
        await host.UntilAsync(() => host.Chat.Attachments.Count == 2);

        host.Chat.Attachments.Remove(first);
        var second = Mail("Email from Ben", "mail-ben");
        host.Chat.Attachments.Add(second);
        await host.PumpAsync();

        Assert.Equal(new[] { "Email from Anna", "Email from Ben" }, host.Chat.Attachments.Select(a => a.Title));
        Assert.Same(second, Assert.Single(Keep(host)).DataContext); // the new live chip offers its plus
        Assert.Equal(2, Chips(host).Count);
    }

    [AvaloniaTheory]
    [InlineData("en")]
    [InlineData("de")]
    [InlineData("fr")]
    [InlineData("es")]
    [InlineData("zh-Hans")]
    public async Task The_plus_has_its_name_and_tooltip_in_the_panels_language_and_follows_a_switch(string language)
    {
        using var host = await ChatHost.OpenAsync(1);
        host.Chat.Attachments.Add(Mail("Email from Anna", "mail-anna"));
        await host.PumpAsync();
        var english = UiStrings.For(CultureInfo.GetCultureInfo("en")).PinAttachment;
        var plus = Assert.Single(Keep(host));
        Assert.Equal((english, english), (AutomationProperties.GetName(plus), ToolTip.GetTip(plus)));

        await host.Chat.SetLanguageAsync(language); // live
        await host.PumpAsync();
        var expected = UiStrings.For(CultureInfo.GetCultureInfo(language)).PinAttachment;
        Assert.Equal(expected, host.Chat.Strings.PinAttachment);
        plus = Assert.Single(Named(host, expected));
        Assert.Equal((expected, expected), (AutomationProperties.GetName(plus), ToolTip.GetTip(plus)));
        Assert.Equal(language == "en", expected == english);
    }

    /// <summary>Eight chips, two of them kept, one off, one not keepable: the field and every chip's text stay whole in the pane.</summary>
    [AvaloniaTheory]
    [MemberData(nameof(ChatLookTests.EachLanguageAndWidth), MemberType = typeof(ChatLookTests))]
    public async Task Eight_chips_leave_the_field_in_the_pane_and_every_chip_whole(string language, double width)
    {
        using var host = await ChatHost.OpenAsync(1, width: width, height: 600);
        await host.Chat.SetLanguageAsync(language);
        var strings = host.Chat.Strings;
        await host.PumpAsync();
        var field = host.View.GetVisualDescendants().OfType<TextBox>().First(t => t.Name == "Composer").Bounds.Height; // as it is with no chip
        host.Chat.Attachments.Add(AttachmentViewModel.FromContent(new MessageAttachment { Title = "Quarterly figures 2026.xlsx", Content = "x", Kind = "sheet" }));
        host.Chat.Attachments.Add(AttachmentViewModel.FromContent(new MessageAttachment { Title = "Meeting notes", Content = "x", Kind = "doc" }));
        for (var i = 1; i <= 6; i++)
        {
            host.Chat.Attachments.Add(Mail($"Email from Anna Schneider {i}", $"mail-{i}", pinnable: i != 6));
        }
        host.Chat.Attachments[3].IsIncluded = false;
        await host.PumpAsync();
        var first = host.Chat.Attachments.First(a => a.IsImplicit && a.IsPinnable && a.IsIncluded);
        var plus = Keep(host).First(b => ReferenceEquals(b.DataContext, first));
        plus.Command!.Execute(plus.CommandParameter); // one kept chip more: nine chips in all
        await host.UntilAsync(() => host.Chat.Attachments.Count == 9);
        await host.PumpAsync();

        var composer = host.View.GetVisualDescendants().OfType<TextBox>().First(t => t.Name == "Composer");
        var list = host.View.GetVisualDescendants().OfType<ItemsControl>().First(c => c.Classes.Contains("chips") && ReferenceEquals(c.ItemsSource, host.Chat.Attachments));
        var tray = list.FindAncestorOfType<ScrollViewer>()!; // the chips' own box: three rows at most, then it scrolls
        var what = $"{language} {width}";
        Assert.True(composer.IsEffectivelyVisible);
        Assert.True(Bottom(composer, host.View) <= host.View.Bounds.Height + 0.5, $"{what}: the field is pushed out of the pane");
        Assert.True(composer.Bounds.Height >= field - 0.5, $"{what}: the field is squeezed from {field:0.#} to {composer.Bounds.Height:0.#} (the chips are {tray.Bounds.Height:0.#} high)");
        Assert.True(Bottom(tray, host.View) <= composer.TranslatePoint(default, host.View)!.Value.Y + 0.5, $"{what}: the chips run over the field");
        Assert.True(tray.Bounds.Height <= 3 * 32 + 4 + 0.5, $"{what}: the chips take {tray.Bounds.Height:0.#} px, more than three rows");
        Assert.True(list.Bounds.Height > tray.Bounds.Height, $"{what}: nine chips fit in three rows, so the test shows nothing");
        Assert.True(tray.Extent.Height > tray.Viewport.Height, $"{what}: the list does not scroll");

        var chips = Chips(host);
        Assert.Equal(9, chips.Count);
        foreach (var chip in chips)
        {
            var title = ((AttachmentViewModel)chip.DataContext!).Title;
            Assert.True(Right(chip, list) <= list.Bounds.Width + 0.5, $"{what}: chip '{title}' runs out of the pane");
            Assert.True(Right(list, host.View) <= host.View.Bounds.Width + 0.5, $"{what}: the chips run out of the view");
            foreach (var text in chip.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible && !string.IsNullOrEmpty(t.Text)))
            {
                Whole(text, $"{what}: chip text '{text.Text}'");
                Assert.True(Right(text, chip) <= chip.Bounds.Width + 0.5, $"{what}: '{text.Text}' runs out of its chip");
            }
            foreach (var button in chip.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible))
            {
                Assert.True(Right(button, chip) <= chip.Bounds.Width + 0.5, $"{what}: a button of chip '{title}' is outside it");
            }
        }
        // The plus is on the chips that are on, can be kept and are not kept.
        Assert.Equal(host.Chat.Attachments.Count(a => a.OffersPin), Keep(host).Count);
        Assert.All(Keep(host), b => Assert.Equal(strings.PinAttachment, AutomationProperties.GetName(b)));
    }
}
