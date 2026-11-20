using System.Globalization;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Fadenstack.UI.Tests;
using Fadenstack.UI.Wizard;
using Fadenstack.UI.Wpf.Services;
using Fadenstack.UI.Wpf.Views;
using Xunit;

namespace Fadenstack.UI.Wpf.Tests;

/// <summary>
/// The wizard's first page is a greeting with choices (owner, 20 Nov 2026: "main wizard page content all align to left"): its title and the
/// choices' texts are centred, the choices a column of at most 420. A form page (the server's address) stays left. The switch is the style
/// "Wizard.Welcome" on the Choose panel (WizardView.xaml). Laid out without a window (no window opens: a person's screen session may be
/// running on this desktop); FADEN_WIZARD_RENDERS names a folder for the pictures of the mockup.
/// </summary>
public class WizardWelcomeLayoutTests
{
    private static readonly PropertyInfo StepProperty = typeof(ConnectionWizardViewModel).GetProperty(nameof(ConnectionWizardViewModel.Step))!;

    private sealed class Rig : IDisposable
    {
        public Rig(string language, double width, double height)
        {
            if (Application.Current is null)
            {
                _ = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            }
            Strings = UiStrings.For(CultureInfo.GetCultureInfo(language));
            var options = new WizardOptions { AppName = "Test app", TermsVersion = "2026-11", Agents = new[] { "main-agent" }, PasswordFallback = true, OffersDemo = true };
            var clock = new ManualClock();
            Wizard = new ConnectionWizardViewModel(options, new FakeConnectionStore(), new FakeServerSignIn(() => clock.Now), new FakeKeyStore(),
                new FakeEndpointChecker(), clock, new WpfDispatcher(), new FakeClipboard(), new FakeLinks(), () => Strings);
            View = new WizardView { DataContext = Wizard, AppName = options.AppName, Theme = ChatTheme.Light };
            Width = width;
            Height = height;
            Layout();
        }

        public UiStrings Strings { get; }

        public ConnectionWizardViewModel Wizard { get; }

        public WizardView View { get; }

        public double Width { get; }

        public double Height { get; }

        public void Show(WizardStep step)
        {
            StepProperty.GetSetMethod(true)!.Invoke(Wizard, new object[] { step });
            Layout();
        }

        public void Layout()
        {
            View.Measure(new Size(Width, Height));
            View.Arrange(new Rect(0, 0, Width, Height));
            View.UpdateLayout();
        }

        public IEnumerable<DependencyObject> Tree() => Descendants(View);

        public TextBlock Title(string text) => Tree().OfType<TextBlock>().First(t => t.Text == text && t.ActualWidth > 0);

        public T Find<T>(string name) where T : FrameworkElement => Tree().OfType<T>().First(e => e.Name == name);

        public void Dispose() => Wizard.Dispose();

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
    }

    public static TheoryData<string, int> Panes() => new() { { "en", 360 }, { "de", 360 }, { "en", 600 } };

    [Theory]
    [MemberData(nameof(Panes))]
    public void The_first_page_is_centred_in_a_column_of_at_most_420(string language, int width) => Sta.Run(() =>
    {
        using var rig = new Rig(language, width, 560);
        rig.Show(WizardStep.Choose);
        var title = rig.Find<TextBlock>("ChooseTitle");
        var panel = (StackPanel)LogicalTreeHelper.GetParent(title);

        Assert.Same(rig.View.FindResource("Wizard.Welcome"), panel.Style);
        Assert.Equal(TextAlignment.Center, title.TextAlignment);
        Assert.True(panel.ActualWidth <= 420 + 0.5, $"the column is {panel.ActualWidth} wide");
        var middle = panel.TranslatePoint(new Point(panel.ActualWidth / 2, 0), rig.View).X;
        Assert.InRange(middle, width / 2.0 - 1, width / 2.0 + 1);
        var choices = panel.Children.OfType<Button>().Where(b => b.ActualWidth > 0).ToList();
        Assert.NotEmpty(choices);
        foreach (var choice in choices)
        {
            Assert.Equal(panel.ActualWidth, choice.ActualWidth, 1);
            Assert.Equal(HorizontalAlignment.Stretch, choice.HorizontalContentAlignment);
            Assert.All(rig.Tree().OfType<TextBlock>().Where(t => t.ActualWidth > 0 && IsInside(t, choice)), t => Assert.Equal(TextAlignment.Center, t.TextAlignment));
        }
    });

    [Theory]
    [InlineData("en")]
    [InlineData("de")]
    public void A_form_page_stays_left(string language) => Sta.Run(() =>
    {
        using var rig = new Rig(language, 600, 560);
        rig.Show(WizardStep.ServerAddress);
        var title = rig.Title(rig.Strings.WizardServerTitle);
        var panel = (StackPanel)LogicalTreeHelper.GetParent(title);

        Assert.Null(panel.Style);
        Assert.NotEqual(TextAlignment.Center, title.TextAlignment);
        Assert.All(rig.Tree().OfType<TextBlock>().Where(t => t.ActualWidth > 0 && IsInside(t, panel)), t => Assert.NotEqual(TextAlignment.Center, t.TextAlignment));
    });

    /// <summary>Pictures for the owner's morning mockup: the first page as built, the form page, and the two alternatives of the first page.</summary>
    [Fact]
    public void Render_the_pages_when_asked() => Sta.Run(() =>
    {
        if (Environment.GetEnvironmentVariable("FADEN_WIZARD_RENDERS") is not { Length: > 0 } folder)
        {
            return;
        }
        Directory.CreateDirectory(folder);
        foreach (var language in new[] { "en", "de" })
        {
            foreach (var width in new[] { 360, 600 })
            {
                using var rig = new Rig(language, width, 460);
                var welcome = (Style)rig.View.FindResource("Wizard.Welcome");
                rig.Show(WizardStep.Choose);
                var panel = (StackPanel)LogicalTreeHelper.GetParent(rig.Find<TextBlock>("ChooseTitle"));
                var column = rig.Find<StackPanel>("Column");
                Render(rig, folder, $"wpf-welcome-{language}-{width}");
                panel.Style = null; // as before
                rig.Layout();
                Render(rig, folder, $"wpf-today-{language}-{width}");
                column.Style = welcome; // every page
                rig.Layout();
                Render(rig, folder, $"wpf-every-{language}-{width}");
                column.Style = null;
                panel.Style = welcome;
                rig.Show(WizardStep.ServerAddress);
                Render(rig, folder, $"wpf-form-{language}-{width}");
                column.Style = welcome;
                rig.Layout();
                Render(rig, folder, $"wpf-form-every-{language}-{width}");
            }
        }
    });

    private static bool IsInside(DependencyObject element, DependencyObject ancestor)
    {
        for (var e = element; e is not null; e = VisualTreeHelper.GetParent(e))
        {
            if (ReferenceEquals(e, ancestor))
            {
                return true;
            }
        }
        return false;
    }

    private static void Render(Rig rig, string folder, string name)
    {
        var bitmap = new RenderTargetBitmap((int)(rig.Width * 2), (int)(rig.Height * 2), 192, 192, PixelFormats.Pbgra32);
        bitmap.Render(rig.View);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(Path.Combine(folder, name + ".png"));
        encoder.Save(file);
    }
}
