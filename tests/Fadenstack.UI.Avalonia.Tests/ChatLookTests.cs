using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Fadenstack.UI.Avalonia.Sample;
using Fadenstack.UI.Parts;
using Xunit;

namespace Fadenstack.UI.Avalonia.Tests;

/// <summary>
/// How the chat's 0.3.7 parts look in every language and at the widths a host gives (Office's pane is about 380 px, a narrow pane
/// 320): the tool line with the folded card's answer, and the steering controls with the waiting messages. Nothing is cut off or
/// pushed out of the pane, the corners and the spacing are the theme's, and a live language switch reaches them.
/// </summary>
public class ChatLookTests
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

    private static double Bottom(Visual v, Visual of) => v.TranslatePoint(new Point(0, v.Bounds.Height), of)!.Value.Y;

    /// <summary>Drawn whole: its box is at least as large as what it asked for (less its margin).</summary>
    private static void Whole(Control c, string what)
    {
        var wanted = c.DesiredSize;
        Assert.True(c.Bounds.Width + 0.5 >= wanted.Width - c.Margin.Left - c.Margin.Right, $"{what} is cut: {c.Bounds.Width:0.#} of {wanted.Width:0.#} wide");
        Assert.True(c.Bounds.Height + 0.5 >= wanted.Height - c.Margin.Top - c.Margin.Bottom, $"{what} is cut: {c.Bounds.Height:0.#} of {wanted.Height:0.#} high");
    }

    private static CornerRadius Resource(string key) =>
        Application.Current!.TryGetResource(key, Application.Current.ActualThemeVariant, out var value) ? (CornerRadius)value! : default;

    /// <summary>Two answered calls: a comment allowed, a deletion denied with a reason.</summary>
    internal static async Task<ChatHost> AnsweredAsync(double width)
    {
        var host = await ChatHost.OpenAsync(1, width: width);
        host.Harness.Gateway.WordDelay = TimeSpan.FromMilliseconds(1);
        var allowing = host.Chat.SendAsync("Add a comment to page 2");
        ApprovalPart? card = null;
        await host.UntilAsync(() => (card = host.Chat.Turns[^1].Parts.OfType<ApprovalPart>().FirstOrDefault()) is not null);
        card!.AllowCommand.Execute(null);
        await allowing;
        var denying = host.Chat.SendAsync("Delete page 2");
        card = null;
        await host.UntilAsync(() => (card = host.Chat.Turns[^1].Parts.OfType<ApprovalPart>().FirstOrDefault()) is not null);
        card!.DenyReason = "It is the cover page, which the whole team still needs for the review on Monday.";
        card.DenyCommand.Execute(null);
        await denying;
        await host.PumpAsync();
        return host;
    }

    [AvaloniaTheory]
    [MemberData(nameof(EachLanguageAndWidth))]
    public async Task A_tool_line_with_its_answer_fits_the_pane_and_speaks_the_language(string language, double width)
    {
        using var host = await AnsweredAsync(width);
        await host.Chat.SetLanguageAsync(language); // live: the answer is told again in the new language
        await host.PumpAsync();
        var strings = UiStrings.For(CultureInfo.GetCultureInfo(language));

        var lines = host.View.GetVisualDescendants().OfType<Button>()
            .Where(b => b.Classes.Contains("fold") && b.DataContext is ToolCallPart { HasDecision: true }).ToList();
        Assert.Equal(2, lines.Count);
        foreach (var line in lines)
        {
            var tool = (ToolCallPart)line.DataContext!;
            var list = line.GetVisualAncestors().OfType<ItemsControl>().First(i => i.Classes.Contains("parts"));
            var decision = line.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Classes.Contains("decision"));
            var name = line.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Classes.Contains("mono"));
            var what = $"{language} {width}: '{tool.Name}' line";

            Assert.Equal(tool.IsDecisionRefused ? strings.Denied : strings.Allowed, decision.Text);
            Assert.True(decision.IsEffectivelyVisible);
            Whole(decision, what + " answer");
            // Under the name, as option A: the same left edge, 2 px below it.
            var nameAt = name.TranslatePoint(default, line)!.Value;
            var decisionAt = decision.TranslatePoint(default, line)!.Value;
            Assert.Equal(nameAt.X, decisionAt.X, 1);
            Assert.Equal(nameAt.Y + name.Bounds.Height + 2, decisionAt.Y, 1);
            Assert.True(Right(decision, line) <= Right(name.GetVisualParent()!, line) + 0.5, $"{what}: the answer runs past its column");
            Assert.True(Right(line, list) <= list.Bounds.Width + 0.5, $"{what} runs out of the pane: {Right(line, list):0.#} > {list.Bounds.Width:0.#}");
            Assert.True(name.Bounds.Width >= 24, $"{what}: the tool's name is squeezed to {name.Bounds.Width:0.#}");
            Assert.Equal(tool.AccessibleName, AutomationProperties.GetName(line));
            Assert.EndsWith(", " + decision.Text, tool.AccessibleName);
        }
        foreach (var card in host.Chat.Turns.SelectMany(t => t.Parts).OfType<ApprovalPart>())
        {
            var items = host.View.GetVisualDescendants().OfType<ItemsControl>().First(i => i.Classes.Contains("parts") && i.ItemsSource is System.Collections.IEnumerable s
                && s.Cast<object>().Contains(card));
            Assert.False(items.ContainerFromItem(card)!.IsVisible);
        }

        // Opened, the denied line shows why it asked and the reason, inside its 12 px box, wrapped, in the language.
        var denied = lines.Single(l => ((ToolCallPart)l.DataContext!).IsDecisionRefused);
        var deniedTool = (ToolCallPart)denied.DataContext!;
        deniedTool.ToggleCommand.Execute(null);
        await host.PumpAsync();
        var details = denied.GetVisualAncestors().OfType<StackPanel>().First().Children.OfType<Border>().Single(b => b.Classes.Contains("details"));
        Assert.Equal(Resource("Fadenstack.Radius"), details.CornerRadius);
        Assert.Equal(12, details.CornerRadius.TopLeft);
        foreach (var text in details.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible && !string.IsNullOrEmpty(t.Text)))
        {
            Whole(text, $"{language} {width}: '{text.Text}'");
            Assert.True(Right(text, details) <= details.Bounds.Width - details.Padding.Right + 0.5, $"{language} {width}: '{text.Text}' runs out of its box");
        }
        Assert.Contains(details.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == deniedTool.DeclinedReasonText && t.IsEffectivelyVisible);
        Assert.Contains(details.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == deniedTool.WhyAsked && t.IsEffectivelyVisible);
    }

    [AvaloniaTheory]
    [MemberData(nameof(EachLanguageAndWidth))]
    public async Task The_steering_controls_and_a_waiting_message_fit_the_pane_and_speak_the_language(string language, double width)
    {
        using var host = await ChatHost.OpenAsync(1, width: width);
        await host.Chat.SetLanguageAsync(language);
        host.Harness.Gateway.WordDelay = TimeSpan.FromMilliseconds(400); // busy for the whole test
        host.Chat.Input = HarnessGateway.StreamLong;
        host.Chat.SendCommand.Execute(null);
        await host.UntilAsync(() => host.Chat.IsBusy);
        await host.PumpAsync();
        var s = UiStrings.For(CultureInfo.GetCultureInfo(language));
        host.Chat.Input = "Please make the answer shorter, and put the three most important points first, each with its page number.";
        await host.PumpAsync();
        host.Chat.QueueCommand.Execute(null);
        host.Chat.Input = "Then a summary.";
        await host.PumpAsync();
        host.Chat.SteerCommand.Execute(null);
        await host.PumpAsync();

        var buttons = new[] { s.SendAfterStep, s.SendChoices, s.Stop }
            .Select(n => host.View.GetVisualDescendants().OfType<Button>().First(b => AutomationProperties.GetName(b) == n && b.IsEffectivelyVisible)).ToList();
        Assert.All(buttons, b => Assert.True(Right(b, host.View) <= host.View.Bounds.Width + 0.5, $"{language} {width}: {AutomationProperties.GetName(b)} runs out"));
        Assert.Equal(buttons[0].Bounds.Size, buttons[2].Bounds.Size); // "Send after this step" and Stop are one size; the menu's toggle is smaller
        Assert.True(buttons[1].Bounds.Height < buttons[0].Bounds.Height);
        var middle = (Visual b) => b.TranslatePoint(new Point(0, b.Bounds.Height / 2), host.View)!.Value.Y;
        Assert.Equal(middle(buttons[0]), middle(buttons[1]), 1); // centred on the same line
        Assert.Equal(middle(buttons[0]), middle(buttons[2]), 1);

        var list = host.View.GetVisualDescendants().OfType<ItemsControl>().First(c => c.Classes.Contains("pending"));
        var chips = list.GetVisualDescendants().OfType<Border>().Where(b => b.Classes.Contains("pending-message")).ToList();
        Assert.Equal(2, chips.Count);
        var composer = host.View.GetVisualDescendants().OfType<TextBox>().First(t => t.Name == "Composer");
        foreach (var chip in chips)
        {
            var what = $"{language} {width}: waiting message '{((Fadenstack.UI.ViewModels.PendingMessageViewModel)chip.DataContext!).Text}'";
            Assert.True(Right(chip, host.View) <= Right(composer, host.View) + 0.5, $"{what} is wider than the field");
            Assert.Equal(Resource("Fadenstack.Radius"), chip.CornerRadius); // a rectangular surface, not a pill
            foreach (var text in chip.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible))
            {
                Whole(text, $"{what}, its line '{text.Text}'");
                Assert.True(Bottom(text, chip) <= chip.Bounds.Height + 0.5, $"{what}: '{text.Text}' is cut at the bottom ({Bottom(text, chip):0.#} > {chip.Bounds.Height:0.#})");
                Assert.True(Right(text, chip) <= chip.Bounds.Width + 0.5, $"{what}: '{text.Text}' runs out at the side");
            }
            var remove = chip.GetVisualDescendants().OfType<Button>().Single();
            Assert.True(Right(remove, chip) <= chip.Bounds.Width + 0.5 && Bottom(remove, chip) <= chip.Bounds.Height + 0.5, $"{what}: its remove button is outside");
        }
        var hints = chips.SelectMany(c => c.GetVisualDescendants().OfType<TextBlock>()).Select(t => t.Text).ToList();
        Assert.Contains(s.PendingWhenFinished, hints);
        Assert.Contains(s.PendingAfterStep, hints);
        host.Chat.StopCommand.Execute(null);
        await host.UntilAsync(() => !host.Chat.IsBusy);
    }
}
