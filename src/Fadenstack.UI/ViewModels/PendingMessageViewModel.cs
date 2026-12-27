namespace Fadenstack.UI.ViewModels;

/// <summary>How a message the person sends while a turn runs goes out (steering, sdk 0.3.7, after VS Code Copilot).</summary>
public enum PendingKind
{
    /// <summary>After the turn's current step: the turn ends there and the message goes next (<see cref="Agents.ChatSession.RequestYield"/>).</summary>
    Steer,

    /// <summary>When the turn has ended by itself.</summary>
    Queue,
}

/// <summary>
/// A message the person sent while the chat was busy, waiting to go out (<see cref="AgentChatViewModel.Pending"/>). Only its text
/// waits: attachments and picked skills stay in the composer, and those there when the message goes out go with it.
/// </summary>
public sealed class PendingMessageViewModel
{
    private readonly Func<UiStrings> _strings;

    internal PendingMessageViewModel(string text, PendingKind kind, Func<UiStrings> strings)
    {
        Text = text;
        Kind = kind;
        _strings = strings;
    }

    /// <summary>The message as the person wrote it.</summary>
    public string Text { get; }

    public PendingKind Kind { get; }

    /// <summary>When it goes out: after the current step, or when the answer is finished.</summary>
    public string Hint => Kind == PendingKind.Steer ? _strings().PendingAfterStep : _strings().PendingWhenFinished;
}
