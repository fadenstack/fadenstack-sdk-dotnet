using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Fadenstack.Agents;
using Fadenstack.UI.Settings;
using Fadenstack.UI.Tests.Settings;
using Fadenstack.UI.Wpf.Views;
using Xunit;

namespace Fadenstack.UI.Wpf.Tests;

/// <summary>
/// "Remove my data" lists this device's other identities (owner, 20 Nov 2026): the own AI, a server account by its address, an earlier
/// connection with no address recorded; none ticked (the owner's choice A, 21 Nov 2026); what stays is said; only what
/// is ticked goes. Laid out without a window; with FADEN_WPF_RENDERS the confirmations are drawn for the owner's mockup.
/// </summary>
public class MyDataIdentitiesViewTests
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

    private static void Layout(FrameworkElement view)
    {
        view.Measure(new Size(380, double.PositiveInfinity));
        view.Arrange(new Rect(0, 0, 380, view.DesiredSize.Height));
        view.UpdateLayout();
    }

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

    private static (MyDataSettingsView View, MyDataSettingsViewModel Model, FakeMyData Data, UiStrings Strings) Open(string language, DataScope scope)
    {
        if (Application.Current is null)
        {
            _ = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        }
        var data = new FakeMyData { Identities = FakeMyData.ThreeIdentities, Apps = new[] { FakeMyData.ThisApp, FakeMyData.Desktop } };
        var strings = UiStrings.For(CultureInfo.GetCultureInfo(language));
        var model = new MyDataSettingsViewModel(data, data, null, () => strings);
        (scope == DataScope.AllApps ? model.RemoveAllCommand : model.RemoveCommand).ExecuteAsync(null).GetAwaiter().GetResult();
        var view = new MyDataSettingsView { DataContext = model };
        Layout(view);
        return (view, model, data, strings);
    }

    private static List<CheckBox> Boxes(FrameworkElement view) =>
        Tree(view).OfType<CheckBox>().Where(c => c.DataContext is MyDataIdentityChoice).ToList();

    [Theory]
    [MemberData(nameof(Each))]
    public void The_confirmation_lists_the_other_identities_none_ticked_says_what_stays_and_removes_only_the_ticked(string language) => Sta.Run(() =>
    {
        var (view, model, data, s) = Open(language, DataScope.ThisApp);
        var boxes = Boxes(view);

        Assert.Equal(new[] { s.MyDataOwnAi, "ai.example.test", s.MyDataEarlierServer }, boxes.Select(b => System.Windows.Automation.AutomationProperties.GetName(b)));
        Assert.All(boxes, b => Assert.False(b.IsChecked)); // nothing of another identity is ticked (the owner's A)
        var expected = FakeMyData.ThreeIdentities[0].LastSeen!.Value.ToLocalTime().ToString("d", s.FormatCulture);
        Assert.Equal(s.MyDataIdentityChatsUsed(85, expected), ((MyDataIdentityChoice)boxes[0].DataContext).Detail); // the person's date format
        Assert.Contains(Tree(view).OfType<TextBlock>(), t => t.Text == s.MyDataOthersHeading);
        Assert.Equal(s.MyDataStays(string.Join(s.MyDataListSeparator, s.MyDataOwnAi, "ai.example.test", s.MyDataEarlierServer)), model.StaysText);
        Assert.Contains(Tree(view).OfType<TextBlock>(), t => t.Text == model.StaysText && t.Visibility == Visibility.Visible);
        Render(view, $"mydata-A-none-ticked-{language}");

        boxes[1].IsChecked = true; // the server account
        Layout(view);
        Assert.Equal(s.MyDataStays(string.Join(s.MyDataListSeparator, s.MyDataOwnAi, s.MyDataEarlierServer)), model.StaysText);
        Render(view, $"mydata-A-server-ticked-{language}");

        model.ConfirmCommand.ExecuteAsync(null).GetAwaiter().GetResult();
        Layout(view);
        var removed = data.DeletedWith.Single();
        Assert.Equal(DataScope.ThisApp, removed.Scope);
        Assert.Equal(new[] { "u-2" }, removed.Others); // the ticked one only
        Assert.Contains(s.MyDataRemovedOthers(1), model.StatusText);
        Render(view, $"mydata-done-{language}");
    });

    [Fact]
    public void Nothing_ticked_removes_only_the_identity_in_use() => Sta.Run(() =>
    {
        var (_, model, data, _) = Open("en", DataScope.ThisApp);

        model.ConfirmCommand.ExecuteAsync(null).GetAwaiter().GetResult();

        Assert.Empty(data.DeletedWith);
        Assert.Equal(new[] { DataScope.ThisApp }, data.Deleted);
    });

    [Theory]
    [InlineData("en")]
    [InlineData("de")]
    public void Remove_all_lists_them_too(string language) => Sta.Run(() =>
    {
        var (view, model, _, s) = Open(language, DataScope.AllApps);

        Assert.True(model.IsConfirmAll);
        Assert.Equal(3, Boxes(view).Count);
        Assert.Contains(Tree(view).OfType<TextBlock>(), t => t.Text == s.MyDataOthersHeading);
        Render(view, $"mydata-remove-all-A-{language}");
    });
}
