using System.ComponentModel;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Fadenstack.UI.Parts;

namespace Fadenstack.UI.Avalonia.Behaviors;

/// <summary>
/// Hides the slot of an approval card that folded into its tool row (<see cref="ApprovalPart.IsFolded"/>, sdk 0.3.7):
/// <c>b:FoldedCards.Hide="True"</c> on a turn's parts items control. The card's template hides the card itself; without this its
/// slot would keep the space between parts.
/// </summary>
public static class FoldedCards
{
    public static readonly AttachedProperty<bool> HideProperty =
        AvaloniaProperty.RegisterAttached<ItemsControl, bool>("Hide", typeof(FoldedCards));

    private static readonly ConditionalWeakTable<Control, Follow> Following = new();

    static FoldedCards() => HideProperty.Changed.AddClassHandler<ItemsControl>((items, e) =>
    {
        items.ContainerPrepared -= OnPrepared;
        items.ContainerClearing -= OnClearing;
        if (e.NewValue is true)
        {
            items.ContainerPrepared += OnPrepared;
            items.ContainerClearing += OnClearing;
        }
    });

    public static bool GetHide(ItemsControl element) => element.GetValue(HideProperty);

    public static void SetHide(ItemsControl element, bool value) => element.SetValue(HideProperty, value);

    private static void OnPrepared(object? sender, ContainerPreparedEventArgs e)
    {
        Stop(e.Container);
        if (sender is ItemsControl items && e.Index >= 0 && e.Index < items.ItemCount && items.Items[e.Index] is ApprovalPart card)
        {
            Following.Add(e.Container, new Follow(e.Container, card));
        }
    }

    private static void OnClearing(object? sender, ContainerClearingEventArgs e) => Stop(e.Container);

    private static void Stop(Control container)
    {
        if (Following.TryGetValue(container, out var follow))
        {
            follow.Dispose();
            Following.Remove(container);
        }
    }

    // Follows the card only while the slot is in the visual tree, so a chat that outlives its view keeps no view alive.
    private sealed class Follow : IDisposable
    {
        private readonly Control _slot;
        private readonly ApprovalPart _card;
        private bool _listening;

        public Follow(Control slot, ApprovalPart card)
        {
            _slot = slot;
            _card = card;
            slot.AttachedToVisualTree += OnAttached;
            slot.DetachedFromVisualTree += OnDetached;
            Listen(true);
        }

        public void Dispose()
        {
            _slot.AttachedToVisualTree -= OnAttached;
            _slot.DetachedFromVisualTree -= OnDetached;
            Listen(false);
            _slot.ClearValue(Visual.IsVisibleProperty);
        }

        private void OnAttached(object? sender, VisualTreeAttachmentEventArgs e) => Listen(true);

        private void OnDetached(object? sender, VisualTreeAttachmentEventArgs e) => Listen(false);

        private void Listen(bool on)
        {
            if (on && !_listening)
            {
                _card.PropertyChanged += OnChanged;
                _listening = true;
                Apply();
            }
            else if (!on && _listening)
            {
                _card.PropertyChanged -= OnChanged;
                _listening = false;
            }
        }

        private void OnChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName is null or "" or nameof(ApprovalPart.IsFolded))
            {
                Apply();
            }
        }

        private void Apply() => _slot.IsVisible = !_card.IsFolded;
    }
}
