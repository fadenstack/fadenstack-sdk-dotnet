using Avalonia;
using Avalonia.Automation.Peers;
using Avalonia.Controls;

namespace Fadenstack.UI.Avalonia.Controls;

/// <summary>
/// The AI notice under the message field (AI Act Art. 50(5)): text that a screen reader calls <see cref="RoleName"/> ("note", in
/// the panel's language) where it says a control's type, as a browser says the TypeScript panel's <c>role="note"</c>. Its
/// automation control type stays Text and its name stays the notice, so automation finds it as before. Styled as a TextBlock.
/// </summary>
public class NoticeText : TextBlock
{
    public static readonly StyledProperty<string?> RoleNameProperty = AvaloniaProperty.Register<NoticeText, string?>(nameof(RoleName));

    /// <summary>What a screen reader calls it (<see cref="UiStrings.NoticeRole"/>); empty: "text", as any text.</summary>
    public string? RoleName
    {
        get => GetValue(RoleNameProperty);
        set => SetValue(RoleNameProperty, value);
    }

    protected override Type StyleKeyOverride => typeof(TextBlock);

    protected override AutomationPeer OnCreateAutomationPeer() => new NoticeTextAutomationPeer(this);

    private sealed class NoticeTextAutomationPeer : TextBlockAutomationPeer
    {
        public NoticeTextAutomationPeer(NoticeText owner)
            : base(owner)
        {
        }

        protected override string GetLocalizedControlTypeCore() =>
            ((NoticeText)Owner).RoleName is { Length: > 0 } role ? role : base.GetLocalizedControlTypeCore();
    }
}
