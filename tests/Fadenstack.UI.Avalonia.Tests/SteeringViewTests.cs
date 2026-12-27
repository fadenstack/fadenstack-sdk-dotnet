using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Fadenstack.UI.Avalonia.Sample;
using Fadenstack.UI.ViewModels;
using Xunit;

namespace Fadenstack.UI.Avalonia.Tests;

/// <summary>
/// The composer while a turn runs (steering, sdk 0.3.7): "Send after this step" beside Stop, a menu for the other two ways, Enter
/// sending after the step, and the waiting messages above the field with when they go and a remove button.
/// </summary>
public class SteeringViewTests
{
    private static TextBox Composer(ChatHost host) => host.View.GetVisualDescendants().OfType<TextBox>().First(t => t.Name == "Composer");

    private static Button ButtonNamed(ChatHost host, string name) =>
        host.View.GetVisualDescendants().OfType<Button>().First(b => AutomationProperties.GetName(b) == name);

    private static ItemsControl PendingList(ChatHost host) =>
        host.View.GetVisualDescendants().OfType<ItemsControl>().First(c => c.Classes.Contains("pending"));

    // A long answer streamed slowly: the chat stays busy while the test types.
    private static async Task<ChatHost> BusyAsync()
    {
        var host = await ChatHost.OpenAsync(1);
        host.Harness.Gateway.WordDelay = TimeSpan.FromMilliseconds(40);
        host.Chat.Input = HarnessGateway.StreamLong;
        host.Chat.SendCommand.Execute(null);
        await host.UntilAsync(() => host.Chat.IsBusy);
        await host.PumpAsync();
        return host;
    }

    [AvaloniaFact]
    public async Task While_a_turn_runs_send_after_this_step_and_its_menu_sit_beside_stop()
    {
        using var host = await BusyAsync();
        var s = host.Chat.Strings;

        var steer = ButtonNamed(host, s.SendAfterStep);
        var choices = ButtonNamed(host, s.SendChoices);
        var stop = ButtonNamed(host, s.Stop);
        Assert.True(steer.IsEffectivelyVisible && choices.IsEffectivelyVisible && stop.IsEffectivelyVisible);
        Assert.DoesNotContain(host.View.GetVisualDescendants().OfType<Button>(), b => AutomationProperties.GetName(b) == s.Send && b.IsEffectivelyVisible);
        Assert.Equal((s.SendAfterStepTip, s.SendChoices), (ToolTip.GetTip(steer), ToolTip.GetTip(choices)));
        Assert.Same(host.Chat.SteerCommand, steer.Command);
        Assert.False(steer.IsEffectivelyEnabled); // nothing written yet
        Assert.False(choices.IsEffectivelyEnabled);

        host.Chat.Input = "Shorter, please.";
        await host.PumpAsync();
        Assert.True(steer.IsEffectivelyEnabled);
        Assert.True(choices.IsEffectivelyEnabled);
        choices.Flyout!.ShowAt(choices);
        await host.PumpAsync();
        var menu = Assert.IsType<MenuFlyout>(choices.Flyout).Items.OfType<MenuItem>().ToList();
        Assert.Equal(new object?[] { s.SendWhenFinished, s.StopAndSend }, menu.Select(i => i.Header));
        Assert.Same(host.Chat.QueueCommand, menu[0].Command);
        Assert.Same(host.Chat.StopAndSendCommand, menu[1].Command);
        choices.Flyout.Hide();
        host.Window.Close();
    }

    [AvaloniaFact]
    public async Task Enter_while_a_turn_runs_shows_the_message_waiting_above_the_field_and_stop_puts_it_back()
    {
        using var host = await BusyAsync();
        var s = host.Chat.Strings;
        var composer = Composer(host);
        Assert.False(PendingList(host).IsEffectivelyVisible);

        composer.Focus();
        host.Chat.Input = "Shorter, please.";
        await host.PumpAsync();
        host.Window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
        await host.PumpAsync();

        Assert.Equal("", composer.Text ?? "");
        var list = PendingList(host);
        Assert.True(list.IsEffectivelyVisible);
        Assert.Equal(s.PendingMessages, AutomationProperties.GetName(list));
        var texts = list.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).Select(t => t.Text).ToList();
        Assert.Contains("Shorter, please.", texts);
        Assert.Contains(s.PendingAfterStep, texts);
        var remove = list.GetVisualDescendants().OfType<Button>().Single();
        Assert.Equal((s.RemovePending, s.RemovePending), (AutomationProperties.GetName(remove), ToolTip.GetTip(remove)));
        Assert.Same(host.Chat.RemovePendingCommand, remove.Command);

        ButtonNamed(host, s.Stop).Command!.Execute(null);
        await host.UntilAsync(() => !host.Chat.IsBusy);
        await host.PumpAsync();

        Assert.Equal("Shorter, please.", composer.Text);
        Assert.False(PendingList(host).IsEffectivelyVisible);
        host.Window.Close();
    }

    [AvaloniaFact]
    public async Task A_removed_message_leaves_the_list_and_the_list_hides_when_empty()
    {
        using var host = await BusyAsync();
        host.Chat.Input = "Then a summary.";
        host.Chat.QueueCommand.Execute(null);
        await host.PumpAsync();
        var list = PendingList(host);
        Assert.True(list.IsEffectivelyVisible);
        Assert.Contains(list.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == host.Chat.Strings.PendingWhenFinished && t.IsEffectivelyVisible);

        list.GetVisualDescendants().OfType<Button>().Single().Command!.Execute(host.Chat.Pending.Single());
        await host.PumpAsync();

        Assert.False(list.IsEffectivelyVisible);
        Assert.Empty(host.Chat.Pending);
        host.Chat.StopCommand.Execute(null);
        await host.UntilAsync(() => !host.Chat.IsBusy);
        Assert.Equal("", host.Chat.Input);
        host.Window.Close();
    }
}
