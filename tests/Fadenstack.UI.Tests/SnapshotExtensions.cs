namespace Fadenstack.UI.Tests;

/// <summary>
/// A copy of a list the agent may be adding to while a test looks. The tests run the chat with <c>InlineDispatcher</c>, so a part
/// is added on the agent's thread, not on a UI thread as in an app, and <c>ToArray</c> on a list that grows meanwhile can throw
/// ("Destination array was not long enough"). The copy is taken again until it succeeds.
/// </summary>
internal static class SnapshotExtensions
{
    internal static T[] ToSnapshot<T>(this IEnumerable<T> items)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return items.ToArray();
            }
            catch (Exception e) when (attempt < 100 && e is ArgumentException or InvalidOperationException)
            {
                Thread.Yield();
            }
        }
    }
}
