using System.Globalization;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Logging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Fadenstack.Agents;
using Fadenstack.UI.Avalonia.Services;
using Fadenstack.UI.Avalonia.Views;
using Fadenstack.UI.Settings;
using Fadenstack.UI.Tests.Settings;
using Xunit;

namespace Fadenstack.UI.Avalonia.Tests;

/// <summary>
/// The desktop's skin of "Remove my data" across identities (owner, 20 and 21 Nov 2026): the own AI, a server account by its address and
/// an earlier connection are listed, none ticked; what stays is said; only the ticked one goes; no binding error. WPF:
/// <c>MyDataIdentitiesViewTests</c>.
/// </summary>
public class MyDataIdentitiesViewTests
{
    public static TheoryData<string> Each() => new("en", "de", "fr", "es", "zh-Hans");

    private sealed class Errors : ILogSink
    {
        public List<string> Found { get; } = new();

        public bool IsEnabled(LogEventLevel level, string area) => area == LogArea.Binding && level >= LogEventLevel.Warning;

        public void Log(LogEventLevel level, string area, object? source, string messageTemplate)
        {
            if (IsEnabled(level, area))
            {
                Found.Add(messageTemplate);
            }
        }

        public void Log(LogEventLevel level, string area, object? source, string messageTemplate, params object?[] propertyValues) =>
            Log(level, area, source, messageTemplate);
    }

    private static async Task Pump()
    {
        for (var i = 0; i < 6; i++)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            await Task.Delay(5);
        }
    }

    [AvaloniaTheory]
    [MemberData(nameof(Each))]
    public async Task The_confirmation_lists_the_other_identities_none_ticked_and_removes_only_the_ticked(string language)
    {
        var sink = Logger.Sink;
        var errors = new Errors();
        Logger.Sink = errors;
        try
        {
            var data = new FakeMyData { Identities = FakeMyData.ThreeIdentities, Apps = new[] { FakeMyData.ThisApp, FakeMyData.Desktop } };
            var s = UiStrings.For(CultureInfo.GetCultureInfo(language));
            var model = new MyDataSettingsViewModel(data, data, new AvaloniaUiDispatcher(), () => s);
            var view = new MyDataSettingsView { DataContext = model };
            var window = new Window { Width = 560, Height = 900, Content = view };
            window.Show();
            await Pump();
            await model.RemoveCommand.ExecuteAsync(null);
            await Pump();

            var boxes = view.GetVisualDescendants().OfType<CheckBox>().Where(c => c.DataContext is MyDataIdentityChoice && c.IsEffectivelyVisible).ToList();
            Assert.Equal(new[] { s.MyDataOwnAi, "ai.example.test", s.MyDataEarlierServer }, boxes.Select(b => AutomationProperties.GetName(b)));
            Assert.All(boxes, b => Assert.False(b.IsChecked));
            Assert.Contains(view.GetVisualDescendants().OfType<TextBlock>(), t => t.IsEffectivelyVisible && t.Text == model.StaysText);

            boxes[1].IsChecked = true;
            await Pump();
            await model.ConfirmCommand.ExecuteAsync(null);
            await Pump();

            var removed = Assert.Single(data.DeletedWith);
            Assert.Equal(new[] { "u-2" }, removed.Others);
            Assert.Contains(s.MyDataRemovedOthers(1), model.StatusText);
            Assert.Empty(errors.Found);
            window.Close();
        }
        finally
        {
            Logger.Sink = sink;
        }
    }
}
