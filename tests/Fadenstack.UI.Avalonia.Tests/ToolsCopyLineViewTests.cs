using System.Globalization;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Fadenstack.LocalTools;
using Fadenstack.UI.Tests;
using Fadenstack.UI.Tools;
using Xunit;

namespace Fadenstack.UI.Avalonia.Tests;

/// <summary>
/// The Copy button at the end of the test's line on the add sheet (owner, 20 Nov 2026, Word's Tools › Add a server; here the desktop's
/// skin): an icon button named "Copy" with that tooltip, in the five languages, that copies the line and says "Copied" below it, with no
/// binding error; no button without a clipboard. WPF: <c>ToolsCopyLineViewTests</c>.
/// </summary>
public class ToolsCopyLineViewTests
{
    public static TheoryData<string> Each() => new("en", "de", "fr", "es", "zh-Hans");

    private static async Task<(ToolsHost Host, ServerSheetViewModel Sheet)> OpenAsync(string language, FakeClipboard? clipboard)
    {
        var host = await ToolsHost.OpenAsync("add-program", language);
        host.Page.Clipboard = clipboard;
        host.Catalog.TestAnswer = new ServerTestInfo(TestOutcome.NotAllowed, [], "English only", startRefusal: LocalStartRefusal.ShellCharacter);
        var sheet = (ServerSheetViewModel)host.Page.Sheet!;
        sheet.Label = "demo";
        sheet.Command = "tool.cmd";
        await sheet.TestCommand.ExecuteAsync(null);
        await host.PumpAsync();
        return (host, sheet);
    }

    [AvaloniaTheory]
    [MemberData(nameof(Each))]
    public async Task The_test_line_has_a_copy_button_that_copies_it_and_says_copied(string language)
    {
        var clipboard = new FakeClipboard();
        var (host, sheet) = await OpenAsync(language, clipboard);
        using var _ = host;
        var strings = UiStrings.For(CultureInfo.GetCultureInfo(language));
        var line = host.Find<TextBlock>("SheetTestResult");
        var copy = host.Find<Button>("SheetTestResultCopy");

        Assert.Equal(strings.McpStartShellCharacter, line.Text);
        Assert.True(copy.IsEffectivelyVisible);
        Assert.Equal(strings.Copy, AutomationProperties.GetName(copy));
        Assert.Equal(strings.Copy, ToolTip.GetTip(copy));
        Assert.True(copy.Focusable && copy.IsTabStop, "the button can be reached with the keyboard");
        Assert.False(host.Has("SheetTestResultCopied")); // nothing said before a copy

        copy.Command!.Execute(copy.CommandParameter);
        await host.PumpAsync();

        Assert.Equal(new[] { line.Text }, clipboard.Texts);
        Assert.True(host.Has("SheetTestResultCopied"));
        Assert.Equal(strings.Copied, host.Find<TextBlock>("SheetTestResultCopied").Text);
        Assert.Equal(sheet.CopyStatus, strings.Copied);
        Assert.Empty(host.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Without_a_clipboard_the_line_shows_with_no_button()
    {
        var (host, _) = await OpenAsync("en", null);
        using var _2 = host;

        Assert.True(host.Has("SheetTestResult"));
        Assert.False(host.Has("SheetTestResultCopy"));
        Assert.Empty(host.BindingErrors);
    }
}
