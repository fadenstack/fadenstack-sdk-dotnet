using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Fadenstack.Agents;

namespace Fadenstack.UI.ViewModels;

/// <summary>
/// Context waiting in the composer to go with the next message: a chip the user can remove. Its content is
/// read when the message is sent (off the UI thread), so "the current selection" is what is selected then.
/// An <see cref="IsImplicit"/> chip (the current selection or document, as Copilot offers the current file)
/// stays between messages and can be switched off. A <see cref="IsPinnable"/> one can be kept
/// (<see cref="AgentChatViewModel.PinAttachmentAsync"/>): its content as it is then becomes a chip of its own, so the
/// host can move the selection on and the person collects several items.
/// </summary>
public sealed class AttachmentViewModel : ObservableObject
{
    private readonly Func<CancellationToken, Task<MessageAttachment?>> _resolve;
    private string _title;
    private string? _subtitle;
    private bool _isIncluded = true;
    private string? _id;
    private bool _isPinning;
    private bool _isPinned;

    public AttachmentViewModel(string title, string? subtitle, Func<CancellationToken, Task<MessageAttachment?>> resolve, bool isImplicit = false)
    {
        _title = title;
        _subtitle = subtitle;
        _resolve = resolve ?? throw new ArgumentNullException(nameof(resolve));
        IsImplicit = isImplicit;
        ToggleCommand = new RelayCommand(() => IsIncluded = !IsIncluded, () => IsImplicit);
    }

    /// <summary>An attachment whose content is already known; a picture shows small on its chip.</summary>
    public static AttachmentViewModel FromContent(MessageAttachment attachment) =>
        new(attachment.Title, attachment.Kind, _ => Task.FromResult<MessageAttachment?>(attachment))
        {
            Image = attachment.IsPicture ? attachment.Content : null,
        };

    /// <summary>A picture's <c>data:</c> URL: the chip shows it small.</summary>
    public string? Image { get; init; }

    public bool HasImage => Image is not null;

    public string Title
    {
        get => _title;
        set => SetProperty(ref _title, value);
    }

    public string? Subtitle
    {
        get => _subtitle;
        set => SetProperty(ref _subtitle, value);
    }

    /// <summary>Offered by the host (the current selection); it stays until the host replaces it.</summary>
    public bool IsImplicit { get; }

    /// <summary>For an implicit chip: whether it goes with the next message.</summary>
    public bool IsIncluded
    {
        get => _isIncluded;
        set
        {
            if (SetProperty(ref _isIncluded, value))
            {
                OnPropertyChanged(nameof(OffersPin));
            }
        }
    }

    /// <summary>
    /// A stable key of the item (a message id, a document's address and range), only to tell a chip kept already from one not
    /// kept: an explicit chip with the same non-empty key is never added twice, and an implicit chip with it is not sent twice.
    /// Set it when the chip is made; a host that points the chip at another item changes it with <see cref="Update"/>.
    /// </summary>
    public string? Id
    {
        get => _id;
        init => _id = value;
    }

    /// <summary>
    /// Points the chip at another item (the host's selection moved on): its title, subtitle and <see cref="Id"/> change together. A
    /// subtitle or Id that is left out is cleared, not kept: the Id of the item before would make the chat think the new item is kept
    /// (the "+" hides) or send it only once. Without an Id the chip is never taken for a kept item.
    /// </summary>
    public void Update(string title, string? subtitle = null, string? id = null)
    {
        Title = title;
        Subtitle = subtitle;
        SetProperty(ref _id, id, nameof(Id)); // the chat hears it and tells every chip whether its item is kept
    }

    /// <summary>
    /// For an implicit chip: the skins offer "Keep attached", which turns what it holds now into an explicit chip
    /// (<see cref="AgentChatViewModel.PinAttachmentAsync"/>). Off by default.
    /// </summary>
    public bool IsPinnable { get; init; }

    /// <summary>A keep is in progress: the chip's content is being read.</summary>
    public bool IsPinning
    {
        get => _isPinning;
        internal set => SetProperty(ref _isPinning, value);
    }

    /// <summary>The chat holds an explicit chip with this chip's non-empty <see cref="Id"/>; the skins hide "Keep attached" then.</summary>
    public bool IsPinned
    {
        get => _isPinned;
        internal set
        {
            if (SetProperty(ref _isPinned, value))
            {
                OnPropertyChanged(nameof(OffersPin));
            }
        }
    }

    /// <summary>The skins show "Keep attached": an implicit chip that is on, can be kept and is not kept yet.</summary>
    public bool OffersPin => IsImplicit && _isIncluded && IsPinnable && !_isPinned;

    public IRelayCommand ToggleCommand { get; }

    internal bool Sends => !IsImplicit || _isIncluded;

    internal Task<MessageAttachment?> ResolveAsync(CancellationToken cancellationToken) => _resolve(cancellationToken);
}

/// <summary>What a sent message had attached, as shown under it: context, a picture, or a skill the user picked.</summary>
public sealed record AttachmentChip(string Title, string? Subtitle)
{
    /// <summary>A picture: its <c>data:</c> URL, shown small.</summary>
    public string? Image { get; init; }

    /// <summary>A skill the user picked for the message (the chip shows its name).</summary>
    public bool IsSkill { get; init; }

    public bool HasImage => Image is not null;
}
