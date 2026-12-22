using Xunit;

namespace Fadenstack.Agents.Tests;

/// <summary>"Remove my data" while chats are being written (<see cref="ChatRemovals"/>): what belongs to before the removal is not written after it.</summary>
public class ChatRemovalsTests
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "faden-chat-removals-" + Guid.NewGuid());

    [Fact]
    public void What_began_before_a_removal_is_not_written_after_it_and_what_begins_later_is()
    {
        var before = ChatRemovals.Count(_folder, "a");
        Assert.True(ChatRemovals.Begin(_folder, "a", before));
        ChatRemovals.End(_folder);

        ChatRemovals.Removing(_folder + Path.DirectorySeparatorChar, null); // the same folder, written another way

        Assert.False(ChatRemovals.Begin(_folder, "a", before));
        Assert.True(ChatRemovals.Begin(_folder, "a", ChatRemovals.Count(_folder, "a")));
        ChatRemovals.End(_folder);
        Assert.True(ChatRemovals.Begin(_folder, "a", null)); // belongs to no turn: the start of a new chat
        ChatRemovals.End(_folder);
    }

    [Fact]
    public void Only_the_agents_and_the_folder_whose_chats_go_are_meant()
    {
        var other = _folder + "-other";
        var (a, b, elsewhere) = (ChatRemovals.Count(_folder, "a"), ChatRemovals.Count(_folder, "b"), ChatRemovals.Count(other, "a"));

        ChatRemovals.Removing(_folder, new[] { "a" });

        Assert.False(ChatRemovals.Begin(_folder, "a", a));
        Assert.True(ChatRemovals.Begin(_folder, "b", b));
        ChatRemovals.End(_folder);
        Assert.True(ChatRemovals.Begin(other, "a", elsewhere));
        ChatRemovals.End(other);
    }

    [Fact]
    public async Task A_removal_waits_for_a_line_that_is_being_written_and_takes_it_too()
    {
        Assert.True(ChatRemovals.Begin(_folder, "a", null));
        var removing = Task.Run(() => ChatRemovals.Removing(_folder, null));

        Assert.NotSame(removing, await Task.WhenAny(removing, Task.Delay(300)));
        ChatRemovals.End(_folder);
        Assert.Same(removing, await Task.WhenAny(removing, Task.Delay(TimeSpan.FromSeconds(4)))); // before its patience ends
        await removing;
    }
}
