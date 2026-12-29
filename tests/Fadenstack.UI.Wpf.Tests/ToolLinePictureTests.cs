using System.Collections;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Fadenstack.UI.Parts;
using Xunit;

namespace Fadenstack.UI.Wpf.Tests;

/// <summary>
/// The picture a tool returned shows small under its line. Its brush is the border's own binding: a binding inside the
/// brush (a Freezable) has no element to resolve against while its line is taken down, and reports a binding error then.
/// </summary>
public class ToolLinePictureTests
{
    [Fact]
    public void A_tool_lines_picture_shows_and_taking_the_line_down_reports_no_binding_error() => Sta.Run(() =>
    {
        var (turn, _, tool) = ApprovalFoldTests.Turn();
        typeof(ToolCallPart).GetProperty(nameof(ToolCallPart.Picture))!.SetValue(tool, Png(64, 36));
        if (Application.Current is null)
        {
            _ = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        }
        var resources = new ResourceDictionary();
        resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/Fadenstack.UI.Wpf;component/Themes/Colors.Light.xaml") });
        resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/Fadenstack.UI.Wpf;component/Themes/Chat.xaml") });
        var trace = new Errors();
        PresentationTraceSources.Refresh();
        PresentationTraceSources.DataBindingSource.Listeners.Add(trace);
        PresentationTraceSources.DataBindingSource.Switch.Level = SourceLevels.Warning;
        try
        {
            var list = new ItemsControl { ItemsSource = (IEnumerable)turn.Parts, Width = 480 };
            list.Resources.MergedDictionaries.Add(resources);
            var window = new Window
            {
                Content = list, WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false,
                ShowActivated = false, Left = -20000, Top = -20000, Width = 500, Height = 600,
            };
            window.Show();
            list.UpdateLayout();

            var frame = Visual(list).OfType<Border>().Single(b => b.Background is ImageBrush && ReferenceEquals(b.DataContext, tool));
            Assert.True(frame.IsVisible);
            var brush = (ImageBrush)frame.Background;
            Assert.Equal(Stretch.Uniform, brush.Stretch);
            Assert.Equal(64, ((BitmapSource)brush.ImageSource).PixelWidth);

            window.Close();
            list.ItemsSource = null;
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);

            Assert.Empty(trace.Lines);
        }
        finally
        {
            PresentationTraceSources.DataBindingSource.Listeners.Remove(trace);
            PresentationTraceSources.DataBindingSource.Switch.Level = SourceLevels.Off;
        }
    });

    [Fact]
    public void Bytes_that_are_no_picture_give_no_brush()
    {
        var convert = new Converters.PictureToBrushConverter();
        Assert.Null(convert.Convert(new byte[] { 1, 2, 3 }, typeof(Brush), null!, System.Globalization.CultureInfo.InvariantCulture));
        Assert.Null(convert.Convert(null!, typeof(Brush), null!, System.Globalization.CultureInfo.InvariantCulture));
        Assert.Same(Binding.DoNothing, convert.ConvertBack(null!, typeof(byte[]), null!, System.Globalization.CultureInfo.InvariantCulture));
    }

    private static byte[] Png(int width, int height)
    {
        var pixels = new byte[width * height * 4];
        Array.Fill(pixels, (byte)0x80);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4)));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    private static IEnumerable<DependencyObject> Visual(DependencyObject root) =>
        new[] { root }.Concat(Enumerable.Range(0, VisualTreeHelper.GetChildrenCount(root)).Select(i => VisualTreeHelper.GetChild(root, i)).SelectMany(Visual));

    private sealed class Errors : TraceListener
    {
        private string _line = "";

        public List<string> Lines { get; } = new();

        public override void Write(string? message) => _line += message;

        public override void WriteLine(string? message)
        {
            Lines.Add(_line + message);
            _line = "";
        }
    }
}
