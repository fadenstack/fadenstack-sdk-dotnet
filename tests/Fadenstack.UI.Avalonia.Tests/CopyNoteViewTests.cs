using System.Reflection;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Fadenstack.UI.ViewModels;

namespace Fadenstack.UI.Avalonia.Tests;

/// <summary>
/// The line under an answer after a copy: a refusal or a note stays until the person closes it (WCAG 2.2.1). Its Close button is named,
/// shows only for such a sentence, and gives the keyboard focus back to the answer's Copy button. The WPF skin has the same test.
/// </summary>
public class CopyNoteViewTests
{
    /// <summary>The copy's line as <see cref="TurnViewModel"/> sets it after a refused copy.</summary>
    private static void SaySentence(TurnViewModel turn, string text)
    {
        typeof(TurnViewModel).GetField("_copyStays", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(turn, true);
        typeof(TurnViewModel).GetProperty(nameof(TurnViewModel.CopyStatus))!.SetValue(turn, text);
    }

    [AvaloniaFact]
    public async Task A_refusal_has_a_named_close_button_that_removes_it_and_gives_the_focus_back_to_copy()
    {
        using var host = await ChatHost.OpenAsync(1);
        var turn = host.Chat.Turns.Last();
        await host.PumpAsync();
        var container = host.TurnList.ContainerFromItem(turn)!;
        Button Named(string name) => container.GetVisualDescendants().OfType<Button>().Single(b => b.Name == name);
        var close = Named("CloseCopyStatusButton");
        var copy = Named("TurnCopyButton");
        Assert.False(close.IsEffectivelyVisible); // nothing said yet

        SaySentence(turn, host.Chat.Strings.CopyRefused);
        await host.PumpAsync();

        Assert.True(close.IsEffectivelyVisible);
        Assert.Equal("Close", AutomationProperties.GetName(close));
        Assert.Equal("Close", ToolTip.GetTip(close));
        close.Focus();
        typeof(Button).GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(close, null); // as a click: its event and command
        await host.PumpAsync();

        Assert.Equal("", turn.CopyStatus);
        Assert.False(close.IsEffectivelyVisible);
        Assert.True(copy.IsFocused);
    }
}
