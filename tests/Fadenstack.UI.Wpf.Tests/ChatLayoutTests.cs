using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Fadenstack.Agents;
using Fadenstack.Agents.Sessions;
using Fadenstack.Auth;
using Fadenstack.UI.Services;
using Fadenstack.UI.Settings;
using Fadenstack.UI.ViewModels;
using Fadenstack.UI.Wpf.Services;
using Fadenstack.UI.Wpf.Views;
using Xunit;

namespace Fadenstack.UI.Wpf.Tests;

/// <summary>
/// The panel's layout as Office's screen session found it (20 Nov 2026, into 0.3.1-rc.3): a host's control in the header (no row of its
/// own), "Stop everything" there with its line below it, the empty chat in a short pane (the top stays, the suggestions scroll), the tool
/// mode named once (the composer's button, its tooltip and help text), and a control with its own theme in a slot. When FADEN_WPF_RENDERS
/// names a folder the panels are drawn to PNG files there.
/// </summary>
public class ChatLayoutTests
{
    private static readonly string[] Languages = { "en", "de", "fr", "es", "zh-Hans" };

    public static TheoryData<string> Each() => new(Languages);

    private const string Greeting = """{"greeting":"Hello. I help with your mail.","suggestions":["Summarise this mail","Draft a polite reply to this mail","Find the dates in this thread","What does the sender ask me to do?","Translate this mail into German","List the attachments and what they are"]}""";

    private sealed class Profile : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.RequestUri!.AbsolutePath.EndsWith("/profile", StringComparison.Ordinal)
                ? """{"id":"a","slug":"outlook","name":"Outlook assistant","version":1,"host_tool_contract":[],"local_mcp":{"mode":"disable","developer_mode":false},"tool_modes":{"default":"ask","ceiling":null},"ui":""" + Greeting
                  + ""","required_client_modules":[],"edition":"community","features":[]}"""
                : "{}";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    private sealed record Pane(ChatView View, AgentChatViewModel Chat, FadenstackAgent Agent, Window Window) : IDisposable
    {
        public void Dispose()
        {
            Window.Close();
            Agent.Dispose();
        }
    }

    /// <summary>The chat in an offscreen window (a line that keeps itself inside the panel needs one), laid out at the size given.</summary>
    private static Pane Open(double width, double height, string language = "en", ChatTheme theme = ChatTheme.Light, object? headerToolbar = null)
    {
        var broker = new ApprovalBroker();
        var agent = FadenstackAgent.CreateBuilder()
            .UseServer(new Uri("https://demo.invalid"), new StaticTokenProvider("demo"), o => o.HttpClient = new HttpClient(new Profile()))
            .UseAgent("outlook").UseSessionStore(new MemorySessionStore()).UseApprovalStore(new MemoryApprovalStore()).UseApprovals(broker).Build();
        var chat = new AgentChatViewModel(agent, broker, new WpfDispatcher(),
            new AgentChatOptions { AutomaticLanguage = new System.Globalization.CultureInfo(language), Preferences = new MemoryPreferenceStore(), RenderInterval = TimeSpan.Zero });
        chat.InitializeAsync().GetAwaiter().GetResult();
        var view = new ChatView { Theme = theme, DataContext = chat, HeaderToolbar = headerToolbar };
        var window = new Window
        {
            Content = view, SizeToContent = SizeToContent.Manual, WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false, ShowActivated = false, Left = -20000, Top = -20000,
        };
        window.Show();
        window.Width = width;
        window.Height = height;
        view.UpdateLayout();
        Settle(() => true);
        return new Pane(view, chat, agent, window);
    }

    /// <summary>Lets the dispatcher run what is queued until <paramref name="done"/> holds (at most about three seconds).</summary>
    private static void Settle(Func<bool> done)
    {
        for (var i = 0; i < 300; i++)
        {
            System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            if (done())
            {
                return;
            }
            Thread.Sleep(10);
        }
        Assert.True(done(), "the condition did not hold in time");
    }

    private static T Named<T>(FrameworkElement root, string name) where T : class => (T)root.FindName(name);

    /// <summary>Layout in device-independent pixels: equal within one.</summary>
    private static void Near(double expected, double actual, string what) =>
        Assert.True(Math.Abs(expected - actual) <= 1, $"{what}: {actual}, expected {expected}");

    private static Rect Box(FrameworkElement element, Visual ancestor) => element.TransformToAncestor(ancestor).TransformBounds(new Rect(element.RenderSize));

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

    private static T Ancestor<T>(DependencyObject element) where T : DependencyObject
    {
        for (var at = VisualTreeHelper.GetParent(element); at is not null; at = VisualTreeHelper.GetParent(at))
        {
            if (at is T found)
            {
                return found;
            }
        }
        throw new InvalidOperationException($"no {typeof(T).Name} above");
    }

    /// <summary>
    /// Nothing between <paramref name="element"/> and <paramref name="view"/> cuts it off: WPF clips a panel that was given less room than
    /// it asked for (its layout clip), which hid the settings and the line below "Stop everything" in a narrow German header.
    /// </summary>
    private static void NotCut(FrameworkElement element, FrameworkElement view)
    {
        for (var at = VisualTreeHelper.GetParent(element); at is not null && !ReferenceEquals(at, view); at = VisualTreeHelper.GetParent(at))
        {
            if (at is FrameworkElement panel && LayoutInformation.GetLayoutClip(panel) is { } clip)
            {
                var box = Box(element, panel);
                Assert.True(clip.Bounds.Left <= box.Left + 0.5 && clip.Bounds.Right >= box.Right - 0.5 && clip.Bounds.Top <= box.Top + 0.5
                    && clip.Bounds.Bottom >= box.Bottom - 0.5, $"a {panel.GetType().Name} cuts {element.Name} ({box}) to {clip.Bounds}");
            }
        }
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

    [Theory]
    [InlineData(260, "en")]
    [InlineData(300, "en")]
    [InlineData(300, "de")]
    [InlineData(340, "de")]
    [InlineData(340, "fr")]
    [InlineData(360, "de")]
    [InlineData(360, "es")]
    [InlineData(420, "en")]
    [InlineData(420, "zh-Hans")]
    public void A_host_control_sits_in_the_header_before_the_settings_and_the_stop_button_keeps_the_header_s_height(int width, string language) => Sta.Run(() =>
    {
        double headerAlone;
        using (var plain = Open(width, 560, language))
        {
            headerAlone = Named<Border>(plain.View, "Header").ActualHeight;
            Assert.Null(plain.View.HeaderToolbar);
        }
        // Office's case: "Stop everything" (the SDK's control, with a theme of its own) out of its own row and into the header.
        var own = new StopEverythingButton
        {
            Theme = ChatTheme.Light,
            DataContext = new StopEverythingViewModel(Array.Empty<FadenstackAgent>, new WpfDispatcher(), () => UiStrings.For(new System.Globalization.CultureInfo(language))),
        };
        using var pane = Open(width, 560, language, headerToolbar: own);
        var header = Named<Border>(pane.View, "Header");
        var o = Box(own, header);
        var history = Box(Named<FrameworkElement>(pane.View, "HistoryButton"), header);
        var settings = Box(Named<FrameworkElement>(pane.View, "SettingsButton"), header);

        Near(headerAlone, header.ActualHeight, "the header's height");
        Assert.True(o.Top >= 0 && o.Bottom <= header.ActualHeight, $"the control {o} is inside the header ({header.ActualHeight} high)");
        Assert.True(o.Left >= history.Right - 0.5 && o.Right <= settings.Left + 0.5, $"history {history}, the control {o}, settings {settings}");
        Assert.True(settings.Right <= header.ActualWidth + 0.5, $"the settings ({settings}) stay inside the header ({header.ActualWidth} wide)");
        Assert.True(Box(Named<FrameworkElement>(pane.View, "HeaderAvatar"), header).Left >= 0, "the agent's avatar shows");
        NotCut(Named<FrameworkElement>(pane.View, "SettingsButton"), pane.View);
        // The tool mode and the thinking pill are in the composer's bottom row now (rc3 header change), not in the header.
        var mode = Box(Named<FrameworkElement>(pane.View, "ModeButton"), pane.View);
        Assert.True(mode.Top >= header.ActualHeight, $"the tool mode ({mode}) is below the header, in the composer");
        Assert.True(width < 300 || mode.Width >= 40, $"the tool mode ({mode}) keeps its icon and some of its label");
        // The title gives way (trimmed, with an ellipsis): below about 300 px, beside the avatar and four buttons, little of it is left.
        var title = Named<TextBlock>(pane.View, "HeaderTitle").ActualWidth;
        if (Environment.GetEnvironmentVariable("FADEN_WPF_RENDERS") is { Length: > 0 } folder)
        {
            Directory.CreateDirectory(folder);
            File.AppendAllText(Path.Combine(folder, "header-title-widths.txt"), $"{language} {width} px: the title has {title:0.#} px, the tool mode {mode.Width:0.#} px{Environment.NewLine}");
        }
        if (width >= 300)
        {
            Assert.True(title >= 24, $"the title keeps some room ({title} px)");
        }
        Render(pane.View, $"wpf-header-slot-{language}-{width}");
        // It gets the chat's colours, as the composer's and the settings' slots do (its own lookups start in the host's tree), and keeps
        // its own after them: two palettes.
        Assert.Equal(2, own.Resources.MergedDictionaries.Count(d => d.Contains("Fadenstack.Surface")));
    });

    [Theory]
    [InlineData(260, "en")]
    [InlineData(300, "de")]
    [InlineData(340, "es")]
    [InlineData(420, "fr")]
    public void Stop_everything_in_the_header_keeps_the_title_and_the_header_s_height_and_says_what_it_did_below_inside_the_panel(int width, string language) => Sta.Run(() =>
    {
        var strings = UiStrings.For(new System.Globalization.CultureInfo(language));
        FadenstackAgent? running = null;
        var model = new StopEverythingViewModel(() => running is null ? Array.Empty<FadenstackAgent>() : new[] { running }, new WpfDispatcher(), () => strings,
            clearAfter: TimeSpan.Zero);
        var stop = new StopEverythingButton { DataContext = model, Theme = ChatTheme.Light };
        using var pane = Open(width, 560, language, headerToolbar: stop);
        running = pane.Agent;
        var header = Named<Border>(pane.View, "Header");
        var title = Named<TextBlock>(pane.View, "HeaderTitle");
        var line = Named<Border>(stop, "ResultLine");
        var (height, titleWidth) = (header.ActualHeight, title.ActualWidth);
        Assert.False(line.IsVisible); // nothing said before the first press

        model.StopCommand.Execute(null);
        Settle(() => model.Result is not null && !model.IsBusy && line.IsVisible && line.ActualWidth > 0);
        pane.View.UpdateLayout();

        Near(height, header.ActualHeight, "the header's height");
        Near(titleWidth, title.ActualWidth, "the title's width");
        Assert.Equal(model.ResultText, Named<TextBlock>(stop, "ResultLabel").Text);
        var button = Box(Named<FrameworkElement>(stop, "StopButton"), pane.View);
        var l = Box(line, pane.View);
        Assert.True(l.Top >= button.Bottom, $"the line {l} is below the button {button}");
        Near(button.Right, l.Right, "the line's end edge, under the button's");
        Assert.True(l.Left >= 8 - 0.5, $"the line {l} stays 8 in from the panel's start edge");
        NotCut(line, pane.View); // nothing between the line and the panel hides it
        NotCut(Named<FrameworkElement>(pane.View, "SettingsButton"), pane.View);
        Render(pane.View, $"wpf-stop-in-header-{language}-{width}");
    });

    [Theory]
    [InlineData(300, 420)]
    [InlineData(360, 480)]
    public void A_short_pane_keeps_the_greeting_s_top_and_every_suggestion_can_be_reached(int width, int height) => Sta.Run(() =>
    {
        using var pane = Open(width, height);
        Assert.True(pane.Chat.IsEmpty);
        Assert.Equal(6, pane.Chat.Suggestions.Count);
        var avatar = Descendants(pane.View).OfType<AgentAvatar>().Single(a => a.Name != "HeaderAvatar" && a.IsVisible);
        var scroller = Ancestor<ScrollViewer>(avatar);
        Assert.True(scroller.ExtentHeight > scroller.ViewportHeight, $"the greeting ({scroller.ExtentHeight}) is taller than the pane's room ({scroller.ViewportHeight})");
        var a = Box(avatar, scroller);
        Assert.True(a.Top >= 0 && a.Bottom <= scroller.ViewportHeight, $"the avatar {a} shows at the top");
        var title = Descendants(scroller).OfType<TextBlock>().First(t => t.Text == pane.Chat.Title);
        Assert.True(Box(title, scroller).Bottom <= scroller.ViewportHeight, "the title shows");
        Render(pane.View, $"wpf-empty-short-{width}x{height}");

        var suggestions = Descendants(scroller).OfType<Button>().ToList();
        Assert.Equal(6, suggestions.Count);
        Assert.All(suggestions, s => Assert.True(s.Focusable && s.IsTabStop && s.IsEnabled));
        var last = suggestions[^1];
        last.BringIntoView(); // what a button does when it gets the keyboard
        pane.View.UpdateLayout();
        var b = Box(last, scroller);
        Assert.True(scroller.VerticalOffset > 0 && b.Top >= -0.5 && b.Bottom <= scroller.ViewportHeight + 0.5, $"the last suggestion {b} scrolled into view");
    });

    [Fact]
    public void A_tall_pane_keeps_the_greeting_centred_with_no_scrolling() => Sta.Run(() =>
    {
        using var pane = Open(420, 900);
        var avatar = Descendants(pane.View).OfType<AgentAvatar>().Single(a => a.Name != "HeaderAvatar" && a.IsVisible);
        var scroller = Ancestor<ScrollViewer>(avatar);
        var greeting = Ancestor<StackPanel>(avatar);
        var g = Box(greeting, scroller);
        Near(scroller.ViewportHeight, scroller.ExtentHeight, "no scrolling");
        Near(g.Top, scroller.ViewportHeight - g.Bottom, "the room below the greeting");
        Assert.True(g.Top > 24, $"centred, not at the top ({g})");
    });

    [Theory]
    [MemberData(nameof(Each))]
    public void The_tool_mode_is_named_once_by_its_composer_button_which_says_what_it_means(string language) => Sta.Run(() =>
    {
        using var pane = Open(360, 560, language);
        var chat = pane.Chat;
        var mode = Named<ToggleButton>(pane.View, "ModeButton");
        Assert.Equal(chat.Strings.ToolModeMenu, AutomationProperties.GetName(mode));
        foreach (var option in chat.ToolModes.Where(o => o.IsAvailable && o.Mode != Fadenstack.Tools.ToolMode.Bypass))
        {
            chat.SelectToolModeCommand.Execute(option);
            pane.View.UpdateLayout();
            Assert.Equal(option.Description, chat.ToolModeHint);
            Assert.Equal(chat.ToolModeHint, mode.ToolTip);
            Assert.Equal(chat.ToolModeHint, AutomationProperties.GetHelpText(mode));
            // No line under the message box repeats it.
            Assert.DoesNotContain(Descendants(pane.View).OfType<TextBlock>(), t => t.IsVisible && t.Text.Contains(option.Description, StringComparison.Ordinal));
        }
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_control_with_its_own_theme_in_a_slot_follows_its_theme_when_both_change(bool chatFirst) => Sta.Run(() =>
    {
        // Office binds both to its theme; which one hears the change first is up to WPF.
        var stop = new StopEverythingButton { Theme = ChatTheme.Dark };
        var view = new ChatView { Theme = ChatTheme.Dark, HeaderToolbar = stop };
        var light = (SolidColorBrush)new ResourceDictionary { Source = ChatView.PaletteUri(ChatTheme.Light) }["Fadenstack.Surface"];
        var dark = (SolidColorBrush)new ResourceDictionary { Source = ChatView.PaletteUri(ChatTheme.Dark) }["Fadenstack.Surface"];
        Assert.NotEqual(light.Color, dark.Color);
        Assert.Equal(dark.Color, ((SolidColorBrush)stop.FindResource("Fadenstack.Surface")).Color);

        if (chatFirst)
        {
            view.Theme = ChatTheme.Light;
            stop.Theme = ChatTheme.Light;
        }
        else
        {
            stop.Theme = ChatTheme.Light;
            view.Theme = ChatTheme.Light;
        }

        Assert.Equal(light.Color, ((SolidColorBrush)stop.FindResource("Fadenstack.Surface")).Color);
        Assert.Equal(light.Color, ((SolidColorBrush)view.FindResource("Fadenstack.Surface")).Color);
    });
}
