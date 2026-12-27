using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using Fadenstack.Agents;
using Fadenstack.UI.ViewModels;
using Xunit;

namespace Fadenstack.UI.Wpf.Tests;

/// <summary>
/// "Keep attached" in the WPF skin (sdk 0.3.7): a "+" on an implicit chip that is on, can be kept and is not kept yet. A click keeps what
/// the chip holds as a chip of its own. Its name is in the panel's language, and many chips take three rows at most. Opens windows: run it
/// in a screen slot.
/// </summary>
public class PinChipViewTests
{
    private static AttachmentViewModel Mail(string title, string? id, bool pinnable = true) =>
        new(title, "Inbox", _ => Task.FromResult<MessageAttachment?>(new MessageAttachment { Title = title, Content = "body of " + title, Kind = "email" }), isImplicit: true)
        { Id = id, IsPinnable = pinnable };

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            yield return child;
            foreach (var below in Descendants(child))
            {
                yield return below;
            }
        }
    }

    private static IEnumerable<DependencyObject> AncestorsOf(DependencyObject element)
    {
        for (var parent = VisualTreeHelper.GetParent(element); parent is not null; parent = VisualTreeHelper.GetParent(parent))
        {
            yield return parent;
        }
    }

    private static List<Button> Buttons(SteeringViewTests.Pane pane, string name) =>
        Descendants(pane.View).OfType<Button>().Where(b => AutomationProperties.GetName(b) == name || Equals(b.ToolTip, name)).ToList();

    private static List<Button> Keep(SteeringViewTests.Pane pane) =>
        Buttons(pane, pane.Chat.Strings.PinAttachment).Where(b => b.IsVisible).ToList();

    private static List<Border> Chips(SteeringViewTests.Pane pane) =>
        Descendants(pane.View).OfType<Border>().Where(b => b.Name == "Chip" && b.DataContext is AttachmentViewModel).ToList();

    [Theory]
    [MemberData(nameof(SteeringViewTests.Each), MemberType = typeof(SteeringViewTests))]
    public void The_plus_shows_on_an_included_chip_that_can_be_kept_and_a_click_keeps_it(string language) => Sta.Run(() =>
    {
        using var pane = SteeringViewTests.OpenBusy(language);
        var s = pane.Chat.Strings;
        var chip = Mail("Email from Anna", "mail-anna");
        var notKeepable = Mail("Open document", "doc", pinnable: false);
        pane.Chat.Attachments.Add(chip);
        pane.Chat.Attachments.Add(notKeepable);
        SteeringViewTests.Settle(() => Keep(pane).Count == 1);

        var plus = Assert.Single(Keep(pane)); // the chip that cannot be kept has none
        Assert.Equal((s.PinAttachment, s.PinAttachment), (AutomationProperties.GetName(plus), plus.ToolTip));
        Assert.Same(chip, plus.DataContext);
        Assert.Same(chip, plus.CommandParameter);
        Assert.Same(pane.Chat.PinAttachmentCommand, plus.Command);

        chip.ToggleCommand.Execute(null); // switched off: nothing to keep
        SteeringViewTests.Settle(() => Keep(pane).Count == 0);
        chip.ToggleCommand.Execute(null);
        SteeringViewTests.Settle(() => Keep(pane).Count == 1);
        plus = Keep(pane).Single();

        plus.Command!.Execute(plus.CommandParameter);
        SteeringViewTests.Settle(() => pane.Chat.Attachments.Count == 3);
        var kept = pane.Chat.Attachments[0];
        Assert.Equal(("Email from Anna", false, "mail-anna"), (kept.Title, kept.IsImplicit, kept.Id));
        Assert.Equal(new[] { kept, chip, notKeepable }, pane.Chat.Attachments);
        SteeringViewTests.Settle(() => Keep(pane).Count == 0); // kept: the plus is gone from the chip it came from

        var keptChip = Chips(pane).Single(c => ReferenceEquals(c.DataContext, kept));
        var remove = Descendants(keptChip).OfType<Button>().Single(b => b.IsVisible && Equals(b.ToolTip, s.RemoveAttachment));
        remove.Command!.Execute(remove.CommandParameter); // removed with its x: the plus is back
        SteeringViewTests.Settle(() => Keep(pane).Count == 1);
        Assert.Equal(new[] { chip, notKeepable }, pane.Chat.Attachments);
    });

    [Theory]
    [MemberData(nameof(SteeringViewTests.Each), MemberType = typeof(SteeringViewTests))]
    public void A_chip_pointed_at_the_next_item_offers_its_plus_again_and_the_kept_one_stays(string language) => Sta.Run(() =>
    {
        using var pane = SteeringViewTests.OpenBusy(language);
        var chip = Mail("Email from Anna", "mail-anna");
        pane.Chat.Attachments.Add(chip);
        SteeringViewTests.Settle(() => Keep(pane).Count == 1);
        var plus = Keep(pane).Single();
        plus.Command!.Execute(plus.CommandParameter);
        SteeringViewTests.Settle(() => pane.Chat.Attachments.Count == 2 && Keep(pane).Count == 0); // Anna's mail is kept: no plus on its chip

        chip.Update("Email from Ben", "Inbox", "mail-ben"); // the selection moves on: the chip, its Id with it
        SteeringViewTests.Settle(() => Keep(pane).Count == 1);
        Assert.Same(chip, Keep(pane).Single().DataContext);
        Assert.Equal(new[] { "Email from Anna", "Email from Ben" }, pane.Chat.Attachments.Select(a => a.Title));
    });

    [Theory]
    [MemberData(nameof(SteeringViewTests.Each), MemberType = typeof(SteeringViewTests))]
    public void The_include_toggle_has_one_name_and_its_checked_state_says_on_or_off(string language) => Sta.Run(() =>
    {
        using var pane = SteeringViewTests.OpenBusy(language);
        var name = pane.Chat.Strings.IncludeAttachment;
        var chip = Mail("Email from Anna", "mail-anna");
        pane.Chat.Attachments.Add(chip);
        SteeringViewTests.Settle(() => Descendants(pane.View).OfType<ToggleButton>().Any(t => AutomationProperties.GetName(t) == name));
        var toggle = Descendants(pane.View).OfType<ToggleButton>().Single(t => AutomationProperties.GetName(t) == name);
        Assert.Equal((true, name), (toggle.IsChecked, toggle.ToolTip));
        Assert.Same(pane.Chat.Attachments[0].ToggleCommand, toggle.Command);

        chip.ToggleCommand.Execute(null); // off
        SteeringViewTests.Settle(() => toggle.IsChecked == false);
        Assert.Equal(name, AutomationProperties.GetName(toggle)); // the name does not say on or off: a screen reader would read it twice
        chip.ToggleCommand.Execute(null);
        SteeringViewTests.Settle(() => toggle.IsChecked == true);
        Assert.Equal(name, AutomationProperties.GetName(toggle));
    });

    [Theory]
    [MemberData(nameof(SteeringViewTests.EachAndWidth), MemberType = typeof(SteeringViewTests))]
    public void Eight_chips_leave_the_field_in_the_pane_and_every_chip_whole(string language, double width) => Sta.Run(() =>
    {
        using var pane = SteeringViewTests.OpenBusy(language, width);
        pane.View.UpdateLayout();
        var composer = (TextBox)pane.View.FindName("Composer");
        var field = composer.ActualHeight; // as it is with no chip
        pane.Chat.Attachments.Add(AttachmentViewModel.FromContent(new MessageAttachment { Title = "Quarterly figures 2026.xlsx", Content = "x", Kind = "sheet" }));
        pane.Chat.Attachments.Add(AttachmentViewModel.FromContent(new MessageAttachment { Title = "Meeting notes", Content = "x", Kind = "doc" }));
        for (var i = 1; i <= 6; i++)
        {
            pane.Chat.Attachments.Add(Mail($"Email from Anna Schneider {i}", $"mail-{i}", pinnable: i != 6));
        }
        pane.Chat.Attachments[3].IsIncluded = false;
        SteeringViewTests.Settle(() => Chips(pane).Count == 8);
        var first = pane.Chat.Attachments.First(a => a.IsImplicit && a.IsPinnable && a.IsIncluded);
        SteeringViewTests.Settle(() => Keep(pane).Any(b => ReferenceEquals(b.DataContext, first)));
        var plus = Keep(pane).First(b => ReferenceEquals(b.DataContext, first));
        plus.Command!.Execute(plus.CommandParameter); // one kept chip more: nine chips in all
        SteeringViewTests.Settle(() => pane.Chat.Attachments.Count == 9 && Chips(pane).Count == 9);
        pane.View.UpdateLayout();

        var tray = AncestorsOf(Chips(pane).First()).OfType<ScrollViewer>().First(); // the chips' own box: three rows at most, then it scrolls
        var what = $"{language} {width}";
        Assert.True(composer.IsVisible);
        Assert.True(composer.TranslatePoint(new Point(0, composer.ActualHeight), pane.View).Y <= pane.View.ActualHeight + 0.5, $"{what}: the field is pushed out of the pane");
        Assert.True(composer.ActualHeight + 0.5 >= field, $"{what}: the field is squeezed from {field:0.#} to {composer.ActualHeight:0.#}");
        Assert.True(tray.ActualHeight <= 96 + 0.5, $"{what}: the chips take {tray.ActualHeight:0.#} px, more than three rows");
        Assert.True(tray.ScrollableHeight > 0, $"{what}: nine chips fit in three rows, so the list does not scroll");
        foreach (var chip in Chips(pane))
        {
            var title = ((AttachmentViewModel)chip.DataContext).Title;
            var corner = chip.TranslatePoint(new Point(chip.ActualWidth, 0), tray);
            Assert.True(corner.X <= tray.ViewportWidth + 0.5, $"{what}: chip '{title}' runs out of the pane");
            foreach (var text in Descendants(chip).OfType<TextBlock>().Where(t => t.Name == "ChipTitle" && t.IsVisible))
            {
                Assert.True(text.RenderSize.Width + 0.5 >= text.DesiredSize.Width && text.RenderSize.Height + 0.5 >= text.DesiredSize.Height,
                    $"{what}: '{text.Text}' is cut ({text.RenderSize} < {text.DesiredSize})");
                var end = text.TranslatePoint(new Point(text.ActualWidth, text.ActualHeight), chip);
                Assert.True(end.X <= chip.ActualWidth + 0.5, $"{what}: '{text.Text}' runs out of its chip");
            }
            foreach (var button in Descendants(chip).OfType<Button>().Where(b => b.IsVisible))
            {
                var end = button.TranslatePoint(new Point(button.ActualWidth, button.ActualHeight), chip);
                Assert.True(end.X <= chip.ActualWidth + 0.5 && end.Y <= chip.ActualHeight + 0.5, $"{what}: a button of chip '{title}' is outside it");
            }
        }
        Assert.Equal(pane.Chat.Attachments.Count(a => a.OffersPin), Keep(pane).Count);
    });
}
