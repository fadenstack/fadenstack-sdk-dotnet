using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;

namespace Fadenstack.UI.Wpf.Views;

/// <summary>
/// The AI notice under the message field (AI Act Art. 50(5)): text that a screen reader calls <see cref="RoleName"/> ("note", in
/// the panel's language) where it says a control's type, as a browser says the TypeScript panel's <c>role="note"</c>. Its UI
/// Automation control type stays Text and its name stays the notice, so automation finds it as before.
/// </summary>
public sealed class NoticeText : TextBlock
{
    public static readonly DependencyProperty RoleNameProperty = DependencyProperty.Register(
        nameof(RoleName), typeof(string), typeof(NoticeText), new PropertyMetadata(""));

    /// <summary>What a screen reader calls it (<see cref="UiStrings.NoticeRole"/>); empty: "text", as any text.</summary>
    public string RoleName
    {
        get => (string)GetValue(RoleNameProperty);
        set => SetValue(RoleNameProperty, value);
    }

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
