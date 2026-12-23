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
/// The chat's header and composer row as the popular chat apps lay them out (rc3, 20 Nov 2026): the header holds the avatar, the title, the
/// host's badge (TitleBadge, an icon-only chip), history, new chat, the host's slot and settings; the composer's bottom row holds the host's
/// buttons, the tool mode, (space), the thinking pill and Send/Stop. In a 300 px pane nothing is pushed out or cut. Laid out and drawn
/// without a window; when FADEN_WPF_RENDERS names a folder the whole chat is drawn to PNG files there.
/// </summary>
public class HeaderComposerRowTests
{
    private sealed class Profile : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.RequestUri!.AbsolutePath.EndsWith("/profile", StringComparison.Ordinal)
                ? """{"id":"a","slug":"outlook","name":"Outlook assistant","version":1,"host_tool_contract":[],"local_mcp":{"mode":"disable","developer_mode":false},"tool_modes":{"default":"ask","ceiling":null},"ui":{"greeting":"Hello. I help with your mail.","suggestions":["Summarise this mail","Draft a polite reply to this mail","Find the dates in this thread"],"reasoning":{}},"required_client_modules":[],"edition":"community","features":[]}"""
                : "{}";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    private sealed record Pane(ChatView View, AgentChatViewModel Chat, FadenstackAgent Agent, Button Badge, Button AddContext) : IDisposable
    {
        public void Dispose() => Agent.Dispose();
    }

    /// <summary>The chat laid out at the size given, as Office puts it: a small icon button as the title badge, "Stop everything" in the header slot, "+ Context" in the composer's.</summary>
    private static Pane Open(double width, double height, string language, bool badge = true, bool start = true)
    {
        var strings = UiStrings.For(new System.Globalization.CultureInfo(language));
        var broker = new ApprovalBroker();
        var agent = FadenstackAgent.CreateBuilder()
            .UseServer(new Uri("https://demo.invalid"), new StaticTokenProvider("demo"), o => o.HttpClient = new HttpClient(new Profile()))
            .UseAgent("outlook").UseSessionStore(new MemorySessionStore()).UseApprovalStore(new MemoryApprovalStore()).UseApprovals(broker).Build();
        var chat = new AgentChatViewModel(agent, broker, new WpfDispatcher(),
            new AgentChatOptions { AutomaticLanguage = new System.Globalization.CultureInfo(language), Preferences = new MemoryPreferenceStore(), RenderInterval = TimeSpan.Zero });
        if (start)
        {
            chat.InitializeAsync().GetAwaiter().GetResult();
        }
        var chip = new Button
        {
            Content = new TextBlock { Text = "", FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 12 },
            Padding = new Thickness(5), BorderThickness = new Thickness(1), BorderBrush = Brushes.Gray, Background = Brushes.Transparent, ToolTip = "Standalone",
        };
        var addContext = new Button { Content = "+ Context", Padding = new Thickness(6, 3, 6, 3), BorderThickness = new Thickness(0), Background = Brushes.Transparent };
        var stop = new StopEverythingButton
        {
            Theme = ChatTheme.Light,
            DataContext = new StopEverythingViewModel(Array.Empty<FadenstackAgent>, new WpfDispatcher(), () => strings),
        };
        var view = new ChatView
        {
            Theme = ChatTheme.Light, DataContext = chat, Width = width, Height = height,
            HeaderToolbar = stop, ComposerToolbar = addContext,
        };
        if (badge)
        {
            view.TitleBadge = chip;
        }
        view.Measure(new Size(width, height));
        view.Arrange(new Rect(0, 0, width, height));
        view.UpdateLayout();
        return new Pane(view, chat, agent, chip, addContext);
    }

    private static T Named<T>(FrameworkElement root, string name) where T : class => (T)root.FindName(name);

    private static Rect Box(FrameworkElement element, Visual ancestor) => element.TransformToAncestor(ancestor).TransformBounds(new Rect(element.RenderSize));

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

    private static bool IsInside(DependencyObject element, DependencyObject container)
    {
        for (var at = element; at is not null; at = VisualTreeHelper.GetParent(at))
        {
            if (ReferenceEquals(at, container))
            {
                return true;
            }
        }
        return false;
    }

    [Fact]
    public void While_the_chat_starts_Starting_stands_before_the_disabled_Send_button_as_a_polite_live_note_and_goes_once_it_is_ready() => Sta.Run(() =>
    {
        using var pane = Open(360, 560, "en", start: false);
        var note = Named<TextBlock>(pane.View, "StartingNote");
        Assert.Equal(Visibility.Visible, note.Visibility);
        Assert.Equal("Starting", note.Text);
        Assert.Equal("Starting", AutomationProperties.GetName(note));
        Assert.Equal(AutomationLiveSetting.Polite, AutomationProperties.GetLiveSetting(note));

        pane.Chat.InitializeAsync().GetAwaiter().GetResult();
        System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        pane.View.UpdateLayout();

        Assert.Equal(Visibility.Collapsed, note.Visibility);
    });

    [Theory]
    [InlineData("en")]
    [InlineData("de")]
    [InlineData("fr")]
    [InlineData("es")]
    [InlineData("zh-Hans")]
    public void The_tool_mode_and_the_thinking_pill_are_in_the_composer_row_with_their_names_and_tooltips(string language) => Sta.Run(() =>
    {
        using var pane = Open(360, 560, language);
        var header = Named<Border>(pane.View, "Header");
        var mode = Named<ToggleButton>(pane.View, "ModeButton");
        var pill = Named<ToggleButton>(pane.View, "ReasoningButton");

        Assert.False(IsInside(mode, header), "the tool mode is not in the header");
        Assert.False(IsInside(pill, header), "the thinking pill is not in the header");
        var row = Ancestor<GiveWayRow>(mode);
        Assert.Same(row, Ancestor<GiveWayRow>(pill));
        Assert.NotSame(row, Ancestor<GiveWayRow>(Named<TextBlock>(pane.View, "HeaderTitle")));
        var m = Box(mode, pane.View);
        var p = Box(pill, pane.View);
        var host = Box(pane.AddContext, pane.View);
        var send = Box(row.Children.OfType<Grid>().Last(), pane.View);
        Assert.True(m.Top >= header.ActualHeight && p.Top >= header.ActualHeight, $"both are below the header: {m}, {p}");
        // Host buttons, the tool mode, (space), the pill, Send/Stop.
        Assert.True(host.Right <= m.Left + 0.5, $"the host's button {host} comes before the tool mode {m}");
        Assert.True(m.Right <= p.Left, $"the tool mode {m} comes before the pill {p}, with space between");
        Assert.True(p.Right <= send.Left + 0.5, $"the pill {p} sits just before Send/Stop {send}");
        Assert.True(send.Right <= pane.View.ActualWidth + 0.5);

        var chat = pane.Chat;
        Assert.Equal(chat.Strings.ToolModeMenu, AutomationProperties.GetName(mode));
        Assert.Equal(chat.ToolModeHint, mode.ToolTip);
        Assert.Equal(chat.ToolModeHint, AutomationProperties.GetHelpText(mode));
        Assert.Equal(chat.ReasoningAutomationName, AutomationProperties.GetName(pill));
        Assert.Equal(chat.ReasoningToolTip, pill.ToolTip);
        Assert.Equal(chat.ReasoningHint, AutomationProperties.GetHelpText(pill));
    });

    [Theory]
    [InlineData(300, "en")]
    [InlineData(300, "de")]
    [InlineData(420, "en")]
    public void The_title_badge_shows_the_host_s_content_right_after_the_title(int width, string language) => Sta.Run(() =>
    {
        using var pane = Open(width, 560, language);
        var header = Named<Border>(pane.View, "Header");
        var title = Box(Named<TextBlock>(pane.View, "HeaderTitle"), header);
        var badge = Box(pane.Badge, header);

        Assert.True(IsInside(pane.Badge, header), "the badge is in the header");
        Assert.True(pane.Badge.Visibility == Visibility.Visible && badge.Width > 0, "the badge shows");
        Assert.True(badge.Left >= title.Right - 0.5 && badge.Left <= title.Right + 8, $"the badge {badge} is right after the title {title}");
        // The host's content gets the chat's colours, as the other slots' do.
        Assert.Contains(pane.Badge.Resources.MergedDictionaries, d => d.Contains("Fadenstack.Surface"));
    });

    [Fact]
    public void Without_a_badge_the_slot_takes_no_place() => Sta.Run(() =>
    {
        using var pane = Open(360, 560, "en", badge: false);
        Assert.Null(pane.View.TitleBadge);
        Assert.Equal(Visibility.Collapsed, Named<ContentPresenter>(pane.View, "TitleBadgeHost").Visibility);
    });

    [Theory]
    [InlineData(300, "en")]
    [InlineData(300, "de")]
    [InlineData(300, "fr")]
    [InlineData(300, "es")]
    [InlineData(300, "zh-Hans")]
    [InlineData(260, "de")]
    public void In_a_narrow_pane_nothing_in_the_header_or_the_composer_row_is_pushed_out_or_cut(int width, string language) => Sta.Run(() =>
    {
        using var pane = Open(width, 560, language);
        var header = Named<Border>(pane.View, "Header");
        // The header: avatar, title, badge, then history, new chat, the host's Stop everything, settings: in this order, inside, not over each other.
        var parts = new FrameworkElement[]
        {
            Named<FrameworkElement>(pane.View, "HeaderAvatar"), Named<TextBlock>(pane.View, "HeaderTitle"), pane.Badge,
            Named<FrameworkElement>(pane.View, "HistoryButton"), Named<FrameworkElement>(pane.View, "SettingsButton"),
        };
        var boxes = parts.Select(p => Box(p, header)).ToList();
        for (var i = 0; i < boxes.Count; i++)
        {
            Assert.True(boxes[i].Left >= -0.5 && boxes[i].Right <= header.ActualWidth + 0.5, $"{parts[i].GetType().Name} {boxes[i]} is inside the header ({header.ActualWidth} wide)");
            Assert.True(boxes[i].Top >= -0.5 && boxes[i].Bottom <= header.ActualHeight + 0.5, $"{parts[i].GetType().Name} {boxes[i]} is inside the header ({header.ActualHeight} high)");
            if (i > 0)
            {
                Assert.True(boxes[i].Left >= boxes[i - 1].Right - 0.5, $"{parts[i].GetType().Name} {boxes[i]} is after {parts[i - 1].GetType().Name} {boxes[i - 1]}");
            }
        }
        Assert.True(boxes[1].Width > 0, "the title keeps some room");

        // The composer row: the host's button, the tool mode, the pill, Send/Stop: in this order, inside the panel, not over each other.
        var mode = Named<ToggleButton>(pane.View, "ModeButton");
        var pill = Named<ToggleButton>(pane.View, "ReasoningButton");
        var row = Ancestor<GiveWayRow>(mode);
        var send = row.Children.OfType<Grid>().Last();
        var line = new FrameworkElement[] { pane.AddContext, mode, pill, send }.Select(p => Box(p, pane.View)).ToList();
        for (var i = 0; i < line.Count; i++)
        {
            Assert.True(line[i].Left >= -0.5 && line[i].Right <= pane.View.ActualWidth + 0.5, $"composer part {i} {line[i]} is inside the panel ({pane.View.ActualWidth} wide)");
            if (i > 0)
            {
                Assert.True(line[i].Left >= line[i - 1].Right - 0.5, $"composer part {i} {line[i]} is after part {i - 1} {line[i - 1]}");
            }
        }
        Assert.True(line[1].Width >= 28 && line[2].Width >= 28, $"the tool mode ({line[1]}) and the pill ({line[2]}) keep their icons");
        Assert.True(row.ActualHeight < 60, $"the row stays one line ({row.ActualHeight} high)");
    });

    [Fact]
    public void The_tool_mode_s_label_trims_before_the_thinking_pill_s() => Sta.Run(() =>
    {
        using var wide = Open(420, 560, "de");
        var (modeWide, pillWide) = (Named<ToggleButton>(wide.View, "ModeButton").ActualWidth, Named<ToggleButton>(wide.View, "ReasoningButton").ActualWidth);
        // Narrower and narrower: the tool mode shrinks while the pill still has its full width, then the pill shrinks too.
        var shrunk = false;
        foreach (var width in new[] { 380, 350, 330, 310, 290, 270, 250, 230, 210, 190 })
        {
            using var pane = Open(width, 560, "de");
            var (mode, pill) = (Named<ToggleButton>(pane.View, "ModeButton").ActualWidth, Named<ToggleButton>(pane.View, "ReasoningButton").ActualWidth);
            if (pill < pillWide - 0.5)
            {
                Assert.True(mode < modeWide, $"at {width} px the pill is trimmed ({pill} of {pillWide}) only after the tool mode is ({mode} of {modeWide})");
                shrunk = true;
            }
        }
        Assert.True(shrunk, "the pill's label trims too, at the narrowest");
    });

    /// <summary>The whole chat (an empty one) drawn to a PNG file in the folder FADEN_WPF_RENDERS names (none: nothing).</summary>
    private static void RenderTo(Pane pane, string name)
    {
        if (Environment.GetEnvironmentVariable("FADEN_WPF_RENDERS") is not { Length: > 0 } folder)
        {
            return;
        }
        Directory.CreateDirectory(folder);
        var view = pane.View;
        const double pad = 8;
        var w = view.ActualWidth + 2 * pad;
        var h = view.ActualHeight + 2 * pad;
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(Brushes.LightGray, null, new Rect(0, 0, w, h));
            dc.DrawRectangle(new VisualBrush(view), null, new Rect(pad, pad, view.ActualWidth, view.ActualHeight));
        }
        var bitmap = new RenderTargetBitmap((int)(w * 2), (int)(h * 2), 192, 192, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(Path.Combine(folder, name + ".png"));
        encoder.Save(file);
    }

    /// <summary>The whole chat, as built: the renders for the owner's mockup.</summary>
    [Theory]
    [InlineData(320, "en")]
    [InlineData(420, "en")]
    [InlineData(320, "de")]
    [InlineData(420, "de")]
    public void Renders(int width, string language) => Sta.Run(() =>
    {
        using var pane = Open(width, 640, language);
        RenderTo(pane, $"{Environment.GetEnvironmentVariable("FADEN_WPF_RENDER_PREFIX") ?? "new"}-{language}-{width}");
    });
}
