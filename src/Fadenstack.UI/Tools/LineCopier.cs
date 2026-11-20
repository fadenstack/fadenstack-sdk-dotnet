using Fadenstack.Logging;
using Fadenstack.UI.Services;

namespace Fadenstack.UI.Tools;

/// <summary>
/// A line a person copies out to send, such as a test's result on the add sheet or in a server's details: it goes on the clipboard
/// with the user's profile folder masked (<see cref="DiagnosticText.MaskUserPaths"/>, as "Copy details" does), and "Copied" shows for a
/// few seconds. TypeScript: <c>LineCopier</c> (<c>@fadenstack/ui</c>, localTools).
/// </summary>
internal sealed class LineCopier
{
    /// <summary>How long "Copied" shows (as "Report a problem" shows it).</summary>
    internal const int CopiedMilliseconds = 3000;

    private int _copies;

    /// <summary>
    /// Copies <paramref name="text"/> and says <paramref name="copied"/> through <paramref name="status"/>; the status is empty again after
    /// <see cref="CopiedMilliseconds"/> unless the line was copied once more meanwhile.
    /// </summary>
    public void Copy(IClipboard clipboard, IUiDispatcher dispatcher, string text, string copied, Action<string> status)
    {
        clipboard.SetText(DiagnosticText.MaskUserPaths(text));
        status(copied);
        var copy = ++_copies;
        _ = Task.Delay(CopiedMilliseconds).ContinueWith(_ => dispatcher.Post(() =>
        {
            if (copy == _copies)
            {
                status("");
            }
        }), TaskScheduler.Default);
    }

    /// <summary>A new line: "Copied" was about the old one.</summary>
    public void Forget(Action<string> status)
    {
        _copies++;
        status("");
    }
}
