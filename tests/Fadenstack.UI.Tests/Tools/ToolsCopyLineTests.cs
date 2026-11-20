using System.Globalization;
using Fadenstack.LocalTools;
using Fadenstack.UI.Tools;
using Xunit;
using static Fadenstack.UI.Tests.ToolsView.ToolsPageTests;

namespace Fadenstack.UI.Tests.ToolsView;

/// <summary>
/// The line a test leaves on the add or edit sheet and in a server's details can be copied (owner, 20 Nov 2026, on Word's Tools › Add a
/// server after a refused start): a Copy button when the app gave the page a clipboard, the user's profile folder masked as "Copy details"
/// masks it, "Copied" for a few seconds, and no button without a clipboard. TypeScript: <c>toolsCopyLine.test.ts</c>.
/// </summary>
public class ToolsCopyLineTests
{
    private static readonly UiStrings German = UiStrings.For(CultureInfo.GetCultureInfo("de"));

    private static FakeLocalToolsCatalog Refusing(string detail = "English only")
    {
        var catalog = FakeLocalToolsCatalog.Scene();
        catalog.Drafts["demo"] = new ServerDraft { Label = "demo", Command = "tool.cmd" };
        catalog.TestAnswer = new ServerTestInfo(TestOutcome.NotAllowed, [], detail, startRefusal: LocalStartRefusal.ShellCharacter);
        return catalog;
    }

    private static ServerSheetViewModel AddSheet(ToolsViewModel page)
    {
        page.AddServerCommand.Execute(null);
        var sheet = (ServerSheetViewModel)page.Sheet!;
        sheet.Label = "demo";
        sheet.Command = "tool.cmd";
        return sheet;
    }

    [Fact]
    public async Task The_add_sheets_test_line_is_copied_and_says_copied_until_a_new_line_comes()
    {
        var clipboard = new FakeClipboard();
        var ui = new FakeUi();
        using var page = new ToolsViewModel(Refusing(), new FakeFiles(), ui, () => German) { Clipboard = clipboard };
        var sheet = AddSheet(page);
        Assert.False(sheet.CanCopyTest); // no line yet

        await sheet.TestCommand.ExecuteAsync(null);
        Assert.True(sheet.CanCopyTest);
        sheet.CopyTestCommand.Execute(null);

        Assert.Equal(new[] { German.McpStartShellCharacter }, clipboard.Texts);
        Assert.Equal(German.Copied, sheet.CopyStatus);

        await sheet.TestCommand.ExecuteAsync(null); // a new line: "Copied" was about the old one
        Assert.Equal("", sheet.CopyStatus);
    }

    [Fact]
    public async Task Copied_goes_after_a_few_seconds_and_a_later_copy_keeps_its_own()
    {
        var ui = new FakeUi();
        using var page = new ToolsViewModel(Refusing(), new FakeFiles(), ui, () => German) { Clipboard = new FakeClipboard() };
        var sheet = AddSheet(page);
        await sheet.TestCommand.ExecuteAsync(null);

        sheet.CopyTestCommand.Execute(null);
        await Task.Delay(LineCopier.CopiedMilliseconds / 2);
        sheet.CopyTestCommand.Execute(null); // copied again before the first "Copied" went
        await Task.Delay(LineCopier.CopiedMilliseconds / 2 + 400);
        ui.Flush();
        Assert.Equal(German.Copied, sheet.CopyStatus); // the first copy's clearing does not take the second's word away

        await Task.Delay(LineCopier.CopiedMilliseconds / 2 + 400);
        ui.Flush();
        Assert.Equal("", sheet.CopyStatus);
    }

    [Fact]
    public async Task The_details_test_line_is_copied_with_the_users_profile_folder_masked()
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Assert.False(string.IsNullOrEmpty(profile));
        var clipboard = new FakeClipboard();
        var catalog = Refusing();
        catalog.TestAnswer = new ServerTestInfo(TestOutcome.Failed, [], Path.Combine(profile, "tools", "server.cmd") + " exited");
        using var page = new ToolsViewModel(catalog, new FakeFiles(), new FakeUi(), () => German) { Clipboard = clipboard };
        Server(page, "demo").OpenCommand.Execute(null);

        await page.Details!.TestCommand.ExecuteAsync(null);
        Assert.Contains(profile, page.Details.TestText, StringComparison.OrdinalIgnoreCase); // the line on screen is the person's own
        page.Details.CopyTestCommand.Execute(null);

        var copied = Assert.Single(clipboard.Texts);
        Assert.DoesNotContain(profile, copied, StringComparison.OrdinalIgnoreCase); // what leaves the app does not name the user's folder
        Assert.Equal(German.Copied, page.Details.CopyStatus);
    }

    [Fact]
    public async Task Without_a_clipboard_there_is_no_copy()
    {
        using var page = new ToolsViewModel(Refusing(), new FakeFiles(), new FakeUi(), () => German);
        var sheet = AddSheet(page);

        await sheet.TestCommand.ExecuteAsync(null);
        sheet.CopyTestCommand.Execute(null); // a skin shows no button; the command does nothing

        Assert.True(sheet.HasTest);
        Assert.False(sheet.CanCopyTest);
        Assert.Equal("", sheet.CopyStatus);
    }
}
