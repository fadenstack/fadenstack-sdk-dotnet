using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Layout;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.VisualTree;
using Fadenstack.UI.Wizard;

namespace Fadenstack.UI.Avalonia.Tests;

/// <summary>
/// The wizard's first page is a greeting with choices (owner, 20 Nov 2026: "main wizard page content all align to left"): its title and
/// the choices' texts are centred, the choices a column of at most 420. A form page (the server's address) stays left. The switch is the
/// class "welcome" on the Choose panel (WizardView.axaml); the renders (FADEN_WIZARD_RENDERS names a folder) show it and its alternatives.
/// </summary>
public class WizardWelcomeLayoutTests
{
    private static StackPanel PanelOf(Control inside) => inside.FindAncestorOfType<StackPanel>()!;

    [AvaloniaTheory]
    [InlineData("en", 360)]
    [InlineData("de", 360)]
    [InlineData("en", 600)]
    public async Task The_first_page_is_centred_in_a_column_of_at_most_420(string language, int width)
    {
        using var host = await WizardHost.OpenAsync(language: language, width: width);
        await host.ShowAsync(WizardStep.Choose);
        var title = host.Find<TextBlock>("ChooseTitle");
        var panel = PanelOf(title);

        Assert.Contains("welcome", panel.Classes);
        Assert.Equal(TextAlignment.Center, title.TextAlignment);
        Assert.True(panel.Bounds.Width <= 420 + 0.5, $"the column is {panel.Bounds.Width} wide");
        // the column sits in the middle of the pane, whatever the pane's width
        var middle = panel.TranslatePoint(new Point(panel.Bounds.Width / 2, 0), host.View)!.Value.X;
        Assert.InRange(middle, width / 2.0 - 1, width / 2.0 + 1);
        var choices = panel.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("choice") && b.IsEffectivelyVisible).ToList();
        Assert.NotEmpty(choices);
        foreach (var choice in choices)
        {
            Assert.Equal(HorizontalAlignment.Stretch, choice.HorizontalAlignment);
            Assert.Equal(panel.Bounds.Width, choice.Bounds.Width, 1);
            Assert.Equal(HorizontalAlignment.Center, choice.HorizontalContentAlignment);
            Assert.All(choice.GetVisualDescendants().OfType<TextBlock>(), t => Assert.Equal(TextAlignment.Center, t.TextAlignment));
        }
    }

    [AvaloniaTheory]
    [InlineData("en")]
    [InlineData("de")]
    public async Task A_form_page_stays_left(string language)
    {
        using var host = await WizardHost.OpenAsync(language: language, width: 600);
        await host.ShowAsync(WizardStep.ServerAddress);
        var title = host.Visible().OfType<TextBlock>().First(t => t.Text == host.Strings.WizardServerTitle);
        var panel = PanelOf(title);

        Assert.DoesNotContain("welcome", panel.Classes);
        Assert.NotEqual(TextAlignment.Center, title.TextAlignment);
        Assert.All(panel.GetVisualDescendants().OfType<TextBlock>(), t => Assert.NotEqual(TextAlignment.Center, t.TextAlignment));
    }

    /// <summary>Pictures for the owner's morning mockup: the first page as built, the form page, and the two alternatives of the first page.</summary>
    [AvaloniaFact]
    public async Task Render_the_pages_when_asked()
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
                using var host = await WizardHost.OpenAsync(language: language, width: width, height: 460);
                await host.ShowAsync(WizardStep.Choose);
                Save(host, folder, $"avalonia-welcome-{language}-{width}");
                var panel = PanelOf(host.Find<TextBlock>("ChooseTitle"));
                var column = host.Find<StackPanel>("Column");
                panel.Classes.Remove("welcome"); // as before
                await host.PumpAsync();
                Save(host, folder, $"avalonia-today-{language}-{width}");
                column.Classes.Add("welcome"); // every page
                await host.PumpAsync();
                Save(host, folder, $"avalonia-every-{language}-{width}");
                column.Classes.Remove("welcome");
                panel.Classes.Add("welcome");
                await host.ShowAsync(WizardStep.ServerAddress);
                Save(host, folder, $"avalonia-form-{language}-{width}");
                column.Classes.Add("welcome");
                await host.PumpAsync();
                Save(host, folder, $"avalonia-form-every-{language}-{width}");
            }
        }
    }

    private static void Save(WizardHost host, string folder, string name) =>
        host.Window.CaptureRenderedFrame()!.Save(Path.Combine(folder, name + ".png"), new global::Avalonia.Media.Imaging.PngBitmapEncoderOptions());
}
