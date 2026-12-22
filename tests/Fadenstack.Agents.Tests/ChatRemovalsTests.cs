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
        Assert.True(ChatRemovals.Write(_folder, "a", before, () => { }));

        ChatRemovals.Removing(_folder + Path.DirectorySeparatorChar, null); // the same folder, written another way

        Assert.False(ChatRemovals.Write(_folder, "a", before, () => Assert.Fail("written after the removal")));
        Assert.True(ChatRemovals.Write(_folder, "a", ChatRemovals.Count(_folder, "a"), () => { }));
    }

    [Fact]
    public void What_no_single_app_owns_goes_only_with_the_whole_folder()
    {
        var before = ChatRemovals.Count(_folder, null);

        ChatRemovals.Removing(_folder, new[] { "a" }); // "this app", beside another one
        Assert.True(ChatRemovals.Write(_folder, null, before, () => { }));

        ChatRemovals.Removing(_folder, null);
        Assert.False(ChatRemovals.Write(_folder, null, before, () => Assert.Fail("written after the removal")));
    }

    [Fact]
    public async Task A_store_of_the_hosts_own_has_no_folder_and_is_always_written()
    {
        var written = 0;
        Assert.Equal(0, ChatRemovals.Count(null, "a"));
        Assert.True(ChatRemovals.Write(null, "a", 0, () => written++));
        Assert.True(await ChatRemovals.WriteAsync(null, "a", 0, () => { written++; return Task.CompletedTask; }));
        Assert.Equal(2, written);
    }

    [Fact]
    public async Task A_write_that_fails_does_not_hold_up_the_next_removal()
    {
        await Assert.ThrowsAsync<IOException>(() => ChatRemovals.WriteAsync(_folder, "a", ChatRemovals.Count(_folder, "a"), () => throw new IOException()));
        Assert.Throws<IOException>(() => ChatRemovals.Write(_folder, "a", ChatRemovals.Count(_folder, "a"), () => throw new IOException()));

        var watch = System.Diagnostics.Stopwatch.StartNew();
        ChatRemovals.Removing(_folder, null);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(4)); // not its patience
    }

    [Fact]
    public void Only_the_agents_and_the_folder_whose_chats_go_are_meant()
    {
        var other = _folder + "-other";
        var (a, b, elsewhere) = (ChatRemovals.Count(_folder, "a"), ChatRemovals.Count(_folder, "b"), ChatRemovals.Count(other, "a"));

        ChatRemovals.Removing(_folder, new[] { "a" });

        Assert.False(ChatRemovals.Write(_folder, "a", a, () => { }));
        Assert.True(ChatRemovals.Write(_folder, "b", b, () => { }));
        Assert.True(ChatRemovals.Write(other, "a", elsewhere, () => { }));
    }

    [Fact]
    public async Task A_removal_waits_for_a_line_that_is_being_written_and_takes_it_too()
    {
        var line = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var writing = ChatRemovals.WriteAsync(_folder, "a", ChatRemovals.Count(_folder, "a"), () => line.Task);
        var removing = Task.Run(() => ChatRemovals.Removing(_folder, null));

        Assert.NotSame(removing, await Task.WhenAny(removing, Task.Delay(300)));
        line.SetResult(true);
        Assert.True(await writing);
        Assert.Same(removing, await Task.WhenAny(removing, Task.Delay(TimeSpan.FromSeconds(4)))); // before its patience ends
        await removing;
    }
}
