using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Fadenstack.LocalTools;
using Fadenstack.UI.Tests;
using Fadenstack.UI.Tests.ToolsView;
using Fadenstack.UI.Tools;
using Fadenstack.UI.Wpf.Views;
using Xunit;

namespace Fadenstack.UI.Wpf.Tests;

/// <summary>
/// The Copy button at the end of the test's line on the add sheet (owner, 20 Nov 2026, Word's Tools › Add a server): an icon button named
/// "Copy" with that tooltip, in the five languages, that copies the line and says "Copied" below it; no button without a clipboard. Laid
/// out without a window (no window opens: the owner's screen session may be running on this desktop).
/// </summary>
public class ToolsCopyLineViewTests
{
    public static TheoryData<string> Each() => new("en", "de", "fr", "es", "zh-Hans");

    private static IEnumerable<DependencyObject> Tree(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            yield return child;
            foreach (var below in Tree(child))
            {
                yield return below;
            }
        }
    }

    private static T Find<T>(FrameworkElement root, string name) where T : FrameworkElement => Tree(root).OfType<T>().First(e => e.Name == name);

    /// <summary>When FADEN_WPF_RENDERS names a folder, draws the element there (no window).</summary>
    private static void Render(FrameworkElement element, string name)
    {
        if (Environment.GetEnvironmentVariable("FADEN_WPF_RENDERS") is not { Length: > 0 } folder)
        {
            return;
        }
        Directory.CreateDirectory(folder);
        var bitmap = new RenderTargetBitmap((int)(element.ActualWidth * 2), (int)(element.ActualHeight * 2), 192, 192, PixelFormats.Pbgra32);
        bitmap.Render(element);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(Path.Combine(folder, name + ".png"));
        encoder.Save(file);
    }

    private static (ToolsView View, ToolsScene Scene, ServerSheetViewModel Sheet) Open(string language, FakeClipboard? clipboard)
    {
        if (Application.Current is null)
        {
            _ = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        }
        var scene = ToolsScenes.Create("add-program", language);
        scene.Page.Clipboard = clipboard;
        scene.Catalog.TestAnswer = new ServerTestInfo(TestOutcome.NotAllowed, [], "English only", startRefusal: LocalStartRefusal.ShellCharacter);
        var sheet = (ServerSheetViewModel)scene.Page.Sheet!;
        sheet.Label = "demo";
        sheet.Command = "tool.cmd";
        sheet.TestCommand.ExecuteAsync(null).GetAwaiter().GetResult();
        var view = new ToolsView { DataContext = scene.Page };
        view.Measure(new Size(380, 1400));
        view.Arrange(new Rect(0, 0, 380, 1400));
        view.UpdateLayout();
        return (view, scene, sheet);
    }

    [Theory]
    [MemberData(nameof(Each))]
    public void The_test_line_has_a_copy_button_that_copies_it_and_says_copied(string language) => Sta.Run(() =>
    {
        var clipboard = new FakeClipboard();
        var (view, scene, sheet) = Open(language, clipboard);
        using var _ = scene;
        var strings = UiStrings.For(CultureInfo.GetCultureInfo(language));
        var line = Find<TextBlock>(view, "SheetTestResult");
        var copy = Find<Button>(view, "SheetTestResultCopy");
        var copied = Find<TextBlock>(view, "SheetTestResultCopied");

        Assert.Equal(strings.McpStartShellCharacter, line.Text);
        Assert.Equal(Visibility.Visible, copy.Visibility);
        Assert.Equal(strings.Copy, AutomationProperties.GetName(copy));
        Assert.Equal(strings.Copy, copy.ToolTip);
        Assert.True(copy.Focusable && copy.IsTabStop, "the button can be reached with the keyboard");
        Assert.Equal(Visibility.Collapsed, copied.Visibility); // nothing said before a copy

        copy.Command.Execute(copy.CommandParameter);
        view.UpdateLayout();

        Assert.Equal(new[] { line.Text }, clipboard.Texts);
        Assert.Equal((strings.Copied, Visibility.Visible), (copied.Text, copied.Visibility));
        Assert.Equal(sheet.CopyStatus, copied.Text);
        Render(view, $"wpf-tools-copy-line-{language}");
    });

    [Fact]
    public void Without_a_clipboard_the_line_shows_with_no_button() => Sta.Run(() =>
    {
        var (view, scene, _) = Open("en", null);
        using var _2 = scene;

        Assert.Equal(Visibility.Visible, Find<TextBlock>(view, "SheetTestResult").Visibility);
        Assert.Equal(Visibility.Collapsed, Find<Button>(view, "SheetTestResultCopy").Visibility);
    });
}
