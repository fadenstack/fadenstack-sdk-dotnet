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
/// A message the person sent while the chat was busy, waiting to go out (<see cref="AgentChatViewModel.Pending"/>). It takes what the
/// composer held when it was sent: its attachments and picked skills, and the current context (an implicit chip) as read then. What
/// is attached later stays in the composer for the next message.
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

    /// <summary>The composer's attachments it took (not the implicit ones): back into the composer if it does not go.</summary>
    internal IReadOnlyList<AttachmentViewModel> Attachments { get; init; } = Array.Empty<AttachmentViewModel>();

    /// <summary>The implicit chips that were on, read when it was sent.</summary>
    internal IReadOnlyList<AttachmentViewModel> Context { get; init; } = Array.Empty<AttachmentViewModel>();

    internal IReadOnlyList<Fadenstack.Models.SkillOption> Skills { get; init; } = Array.Empty<Fadenstack.Models.SkillOption>();

    /// <summary>The chat it was written in: it never goes to another one.</summary>
    internal int Chat { get; init; }
}
