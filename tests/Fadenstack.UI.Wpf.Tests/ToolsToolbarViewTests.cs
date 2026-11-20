using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Fadenstack.UI.Tests;
using Fadenstack.UI.Tests.ToolsView;
using Fadenstack.UI.Tools;
using Fadenstack.UI.Wpf.Views;
using Xunit;

namespace Fadenstack.UI.Wpf.Tests;

/// <summary>
/// The bar of the Tools page (owner, 20 Nov 2026): one row with the search, the place toggles (icon only, the count a badge, the words in the
/// tooltip and the name), the policy as a shield and, while a place or a search narrows the list, the clear button ("Show all") back to home;
/// no Scan or Add button at the top, the dashed add area at the end of the list. Laid out without a window (no window opens: the owner's
/// screen session may be running on this desktop). With FADEN_WPF_RENDERS naming a folder it also draws the page there.
/// </summary>
public class ToolsToolbarViewTests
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

    // Without a window nothing is "IsVisible" (no presentation source): visible here is Visibility.Visible all the way up to the view.
    private static bool Shows(FrameworkElement root, string name) => Tree(root).OfType<FrameworkElement>().Any(e => e.Name == name && Open(e, root));

    private static bool Open(DependencyObject e, FrameworkElement root)
    {
        for (var at = e; at is not null; at = VisualTreeHelper.GetParent(at))
        {
            if (at is UIElement { Visibility: not Visibility.Visible })
            {
                return false;
            }
            if (ReferenceEquals(at, root))
            {
                return true;
            }
        }
        return true;
    }

    private static (ToolsView View, ToolsScene Scene) Open(string state, string language, double width = 380, Action<ToolsViewModel>? then = null)
    {
        if (Application.Current is null)
        {
            _ = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        }
        var scene = ToolsScenes.Create(state, language);
        then?.Invoke(scene.Page);
        var view = new ToolsView { DataContext = scene.Page, Theme = ChatTheme.Light };
        view.Measure(new Size(width, 1600));
        view.Arrange(new Rect(0, 0, width, 1600));
        view.UpdateLayout();
        // The view's height is what its content needs.
        var content = Tree(view).OfType<ScrollViewer>().First();
        var height = Math.Min(1600, Math.Ceiling(((FrameworkElement)content.Content).DesiredSize.Height) + 24);
        view.Measure(new Size(width, height));
        view.Arrange(new Rect(0, 0, width, height));
        view.UpdateLayout();
        return (view, scene);
    }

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

    [Theory]
    [MemberData(nameof(Each))]
    public void Home_is_one_row_with_the_toggles_and_a_shield_and_the_add_area_at_the_end_of_the_list(string language) => Sta.Run(() =>
    {
        var (view, scene) = Open("list", language);
        using var _ = scene;
        var strings = UiStrings.For(CultureInfo.GetCultureInfo(language));
        var page = scene.Page;

        // No Scan or Add up top; the filter, the three toggles and the shield are in the bar; no clear button at home.
        Assert.DoesNotContain(Tree(view).OfType<FrameworkElement>(), e => e.Name is "ScanButton" or "AddServerButton");
        Assert.True(Shows(view, "FilterBox"));
        foreach (var name in new[] { "AppTab", "LocalTab", "ServerTab", "PolicyChip" })
        {
            Assert.True(Shows(view, name), name);
        }
        Assert.False(Shows(view, "ShowAllButton"));
        Assert.True(Shows(view, "AddArea"));
        Assert.True(Shows(view, "AddAreaAddButton"));
        Assert.True(Shows(view, "AddAreaScanButton"));
        Assert.True(Shows(view, "AddAreaImportButton"));
        Assert.False(Shows(view, "EmptyState"));
        Assert.All(new[] { "AppTab", "LocalTab", "ServerTab" }, name => Assert.False(Find<ToggleButton>(view, name).IsChecked));

        // The bar is one row: the filter, the toggles, the shield sit on the same line.
        var top = Find<TextBox>(view, "FilterBox").TranslatePoint(new Point(0, 0), view).Y;
        foreach (var name in new[] { "AppTab", "LocalTab", "ServerTab", "PolicyChip" })
        {
            var y = Find<FrameworkElement>(view, name).TranslatePoint(new Point(0, 0), view).Y;
            Assert.InRange(y, top - 12, top + 12);
        }

        // Every control has its name; a toggle's tooltip and name are the words with the count, its badge the count.
        foreach (var (name, text, count) in new[]
        {
            ("AppTab", page.AppTabText, page.AppCount), ("LocalTab", page.LocalTabText, page.LocalCount), ("ServerTab", page.ServerTabText, page.ServerCount),
        })
        {
            var toggle = Find<ToggleButton>(view, name);
            Assert.Equal(text, AutomationProperties.GetName(toggle));
            Assert.Equal(text, toggle.ToolTip);
            Assert.Equal(count, toggle.Tag);
            Assert.True(toggle.Focusable && toggle.IsTabStop);
        }
        Assert.Equal(page.PolicyTip, AutomationProperties.GetName(Find<Border>(view, "PolicyChip")));
        Assert.Equal(page.PolicyTip, Find<Border>(view, "PolicyChip").ToolTip);
        Assert.Equal(strings.ToolsFilterPlaceholder, AutomationProperties.GetName(Find<TextBox>(view, "FilterBox")));
        Assert.DoesNotContain(page.PolicyText, Tree(view).OfType<TextBlock>().Where(t => Open(t, view)).Select(t => t.Text)); // the shield has no words on it
        Render(view, $"wpf-tools-home-380-{language}");
    });

    [Theory]
    [InlineData("en")]
    [InlineData("de")]
    public void A_picked_place_narrows_the_list_and_shows_the_clear_button_that_goes_home(string language) => Sta.Run(() =>
    {
        var (view, scene) = Open("list", language, then: p => p.IsLocalPicked = true);
        using var _ = scene;
        var page = scene.Page;
        var strings = UiStrings.For(CultureInfo.GetCultureInfo(language));

        Assert.True(Find<ToggleButton>(view, "LocalTab").IsChecked);
        Assert.True(Shows(view, "ShowAllButton"));
        Assert.False(Shows(view, "AddArea")); // the list only, no add area while filtered
        var clear = Find<Button>(view, "ShowAllButton");
        Assert.Equal(strings.ToolsShowAll, AutomationProperties.GetName(clear));
        Assert.Equal(strings.ToolsShowAll, clear.ToolTip);
        Assert.True(clear.Focusable && clear.IsTabStop);

        // Keyboard order is the order in the tree: the search, the toggles, the clear button.
        var order = Tree(view).OfType<Control>().Where(c => c.IsTabStop && c.Name is "FilterBox" or "AppTab" or "LocalTab" or "ServerTab" or "ShowAllButton").Select(c => c.Name).ToList();
        Assert.Equal(["FilterBox", "AppTab", "LocalTab", "ServerTab", "ShowAllButton"], order);
        Render(view, $"wpf-tools-filtered-380-{language}");

        clear.Command.Execute(clear.CommandParameter);
        view.UpdateLayout();
        Assert.False(Shows(view, "ShowAllButton"));
        Assert.True(Shows(view, "AddArea"));
        Assert.False(Find<ToggleButton>(view, "LocalTab").IsChecked);
        Assert.Equal("", page.Filter);
    });

    [Fact]
    public void A_search_alone_shows_the_clear_button_too() => Sta.Run(() =>
    {
        var (view, scene) = Open("list", "en", then: p => p.Filter = "files");
        using var _ = scene;

        Assert.True(Shows(view, "ShowAllButton"));
        Assert.False(Shows(view, "AddArea"));
        Assert.All(new[] { "AppTab", "LocalTab", "ServerTab" }, name => Assert.False(Find<ToggleButton>(view, name).IsChecked));
    });

    [Fact]
    public void With_no_servers_the_dashed_first_open_card_is_home_and_has_the_actions() => Sta.Run(() =>
    {
        var (view, scene) = Open("empty", "en");
        using var _ = scene;

        Assert.True(Shows(view, "EmptyState"));
        Assert.False(Shows(view, "AddArea"));
        Assert.False(Shows(view, "ShowAllButton"));
        Assert.True(Shows(view, "EmptyScanButton") || Shows(view, "EmptyAddButton"));
        Render(view, "wpf-tools-empty-380-en");
    });

    [Fact]
    public void Without_a_server_tab_there_are_two_toggles() => Sta.Run(() =>
    {
        var (view, scene) = Open("standalone", "en");
        using var _ = scene;

        Assert.False(Shows(view, "ServerTab"));
        Assert.True(Shows(view, "AppTab") && Shows(view, "LocalTab"));
        Assert.True(Shows(view, "PolicyChip"));
    });

    /// <summary>The pictures for the morning mockup (only with FADEN_WPF_RENDERS): the three states at two widths in English and German.</summary>
    [Theory]
    [InlineData("en", 380)]
    [InlineData("de", 380)]
    [InlineData("en", 600)]
    [InlineData("de", 600)]
    public void Renders_for_the_mockup(string language, int width) => Sta.Run(() =>
    {
        if (Environment.GetEnvironmentVariable("FADEN_WPF_RENDERS") is not { Length: > 0 })
        {
            return;
        }
        foreach (var (name, state, then) in new (string, string, Action<ToolsViewModel>?)[]
        {
            ("home", "list", null),
            ("filtered", "list", p => p.IsLocalPicked = true),
            ("searched", "list", p => p.Filter = "files"),
            ("app", "list", p => p.IsAppPicked = true),
            ("empty", "empty", null),
        })
        {
            var (view, scene) = Open(state, language, width, then);
            using var _ = scene;
            Render(view, $"tools-{name}-{width}-{language}");
        }
    });
}
