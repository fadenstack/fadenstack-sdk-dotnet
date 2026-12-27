using System.Globalization;
using Fadenstack.Agents;
using Fadenstack.Agents.Tests;
using Fadenstack.Client.Tests;
using Fadenstack.UI.Services;
using Fadenstack.UI.ViewModels;
using Xunit;

namespace Fadenstack.UI.Tests;

/// <summary>
/// "Keep attached" (sdk 0.3.7): an implicit chip (the current selection) is turned into an explicit chip that holds what the chip holds
/// at that moment, so the host can move the selection on and the person collects several items.
/// </summary>
public class PinAttachmentTests
{
    private sealed class Rig : IDisposable
    {
        public Gateway Gateway = null!;
        public FadenstackAgent Agent = null!;
        public AgentChatViewModel Chat = null!;

        public void Dispose()
        {
            Chat.Dispose();
            Agent.Dispose();
        }
    }

    private static async Task<Rig> OpenAsync(Gateway? gateway = null)
    {
        var rig = new Rig { Gateway = gateway ?? new Gateway().Says("Ok.").Says("Ok again.") };
        var broker = new ApprovalBroker();
        rig.Agent = rig.Gateway.Builder().UseApprovals(broker).Build();
        rig.Chat = new AgentChatViewModel(rig.Agent, broker, InlineDispatcher.Instance, new AgentChatOptions { RenderInterval = TimeSpan.Zero });
        await rig.Chat.InitializeAsync();
        return rig;
    }

    /// <summary>The host's selection: what the chips read is what is selected when they are read.</summary>
    private sealed class Selected
    {
        public string Mail = "A";
        public int Reads;

        public MessageAttachment Content() => new() { Title = "Email " + Mail, Content = "body-" + Mail, Kind = "email" };

        /// <summary>A chip for the selection; a host that gives each item an Id replaces the chip when the selection moves on.</summary>
        public AttachmentViewModel Chip(string? id = null, bool pinnable = true, bool isImplicit = true, bool withId = true) =>
            new("Email " + Mail, "Inbox", _ =>
            {
                Reads++;
                return Task.FromResult<MessageAttachment?>(Content());
            }, isImplicit) { Id = withId ? id ?? "mail-" + Mail : null, IsPinnable = pinnable, Image = "data:image/png;base64,AAAA" };
    }

    private static string LastUserText(Recorded request) =>
        request.Json.GetProperty("messages").EnumerateArray().Last(m => m.GetProperty("role").GetString() == "user").GetProperty("content").GetString()!;

    private static int Count(string text, string part)
    {
        var n = 0;
        for (var at = text.IndexOf(part, StringComparison.Ordinal); at >= 0; at = text.IndexOf(part, at + part.Length, StringComparison.Ordinal))
        {
            n++;
        }
        return n;
    }

    private static Task<MessageAttachment?> Read(AttachmentViewModel chip) => chip.ResolveAsync(CancellationToken.None);

    [Fact]
    public async Task A_kept_chip_holds_what_the_selection_was_when_it_was_kept_and_the_implicit_chip_moves_on()
    {
        using var rig = await OpenAsync();
        var host = new Selected();
        var chip = host.Chip(withId: false); // one chip whose resolver follows the selection
        rig.Chat.Attachments.Add(chip);

        var kept = await rig.Chat.PinAttachmentAsync(chip);
        Assert.NotNull(kept);
        Assert.Equal(1, host.Reads); // read now, once

        host.Mail = "B"; // the selection moves on; the chip reads B from now on
        chip.Title = "Email B";
        Assert.Equal("body-A", (await Read(kept!))!.Content); // the kept chip still holds A, however often it is read
        Assert.Equal("body-A", (await Read(kept!))!.Content);
        Assert.Equal("body-B", (await Read(chip))!.Content);
        Assert.Equal(("Email A", "Inbox", "data:image/png;base64,AAAA", null, false), (kept!.Title, kept.Subtitle, kept.Image, kept.Id, kept.IsImplicit));
        Assert.True(kept.HasImage);

        await rig.Chat.SendAsync("Compare them.");
        var sent = LastUserText(rig.Gateway.ChatRequests[0]);
        Assert.Equal((1, 1), (Count(sent, "body-A"), Count(sent, "body-B")));
        Assert.Equal(new[] { "Email A", "Email B" }, rig.Chat.Turns[0].Attachments.Select(a => a.Title));
        Assert.Same(chip, Assert.Single(rig.Chat.Attachments)); // the kept chip went with the message, as an explicit chip does
    }

    [Fact]
    public async Task A_chip_pointed_at_another_item_changes_its_Id_with_it_so_both_items_go_with_the_next_message()
    {
        using var rig = await OpenAsync();
        var host = new Selected();
        var chip = host.Chip(); // Email A, Id mail-A
        rig.Chat.Attachments.Add(chip);
        var kept = await rig.Chat.PinAttachmentAsync(chip);
        Assert.Equal((true, false), (chip.IsPinned, chip.OffersPin));
        var heard = new List<string?>();
        chip.PropertyChanged += (_, e) => heard.Add(e.PropertyName);

        host.Mail = "B"; // the selection moves on: the same chip, now at Email B
        chip.Update("Email B", "Inbox", "mail-B");
        Assert.Equal(("Email B", "Inbox", "mail-B"), (chip.Title, chip.Subtitle, chip.Id));
        Assert.Contains(nameof(AttachmentViewModel.Id), heard);
        Assert.Equal((false, true), (chip.IsPinned, chip.OffersPin)); // B is not kept: its plus shows again
        Assert.True(rig.Chat.PinAttachmentCommand.CanExecute(chip));

        await rig.Chat.SendAsync("Compare them.");
        var sent = LastUserText(rig.Gateway.ChatRequests[0]);
        Assert.Equal((1, 1), (Count(sent, "body-A"), Count(sent, "body-B"))); // B is not skipped as a copy of A
        Assert.Equal(new[] { "Email A", "Email B" }, rig.Chat.Turns[0].Attachments.Select(a => a.Title));
        Assert.Equal(("Email A", "mail-A"), (kept!.Title, kept.Id)); // the kept chip stays at A
    }

    [Fact]
    public async Task Pointing_a_chip_back_at_a_kept_item_hides_the_plus_and_keeping_the_next_item_adds_a_second_chip()
    {
        using var rig = await OpenAsync();
        var host = new Selected();
        var chip = host.Chip();
        rig.Chat.Attachments.Add(chip);
        var keptA = await rig.Chat.PinAttachmentAsync(chip);

        host.Mail = "B";
        chip.Update("Email B", "Inbox", "mail-B");
        var keptB = await rig.Chat.PinAttachmentAsync(chip);
        Assert.Equal(new[] { keptA!, keptB!, chip }, rig.Chat.Attachments);
        Assert.Equal(new[] { "mail-A", "mail-B", "mail-B" }, rig.Chat.Attachments.Select(a => a.Id));
        Assert.True(chip.IsPinned);

        host.Mail = "A";
        chip.Update("Email A", "Inbox", "mail-A"); // back at the first item, which is kept
        Assert.Equal((true, false), (chip.IsPinned, chip.OffersPin));
        Assert.Same(keptA, await rig.Chat.PinAttachmentAsync(chip)); // the kept chip of A, nothing added
        Assert.Equal(3, rig.Chat.Attachments.Count);
    }

    [Fact]
    public async Task An_Id_left_out_of_an_update_is_cleared_so_the_chip_is_never_taken_for_a_kept_item()
    {
        using var rig = await OpenAsync();
        var host = new Selected();
        var chip = host.Chip(); // mail-A
        rig.Chat.Attachments.Add(chip);
        await rig.Chat.PinAttachmentAsync(chip);
        Assert.True(chip.IsPinned);

        host.Mail = "B";
        chip.Update("Email B"); // no subtitle, no Id: both cleared
        Assert.Equal(("Email B", null, null), (chip.Title, chip.Subtitle, chip.Id));
        Assert.False(chip.IsPinned);
        await rig.Chat.SendAsync("Compare them.");
        var sent = LastUserText(rig.Gateway.ChatRequests[0]);
        Assert.Equal((1, 1), (Count(sent, "body-A"), Count(sent, "body-B")));
    }

    [Fact]
    public async Task A_chat_that_is_disposed_no_longer_follows_the_Ids_of_the_chips_a_host_keeps()
    {
        var rig = await OpenAsync();
        var host = new Selected();
        var chip = host.Chip();
        rig.Chat.Attachments.Add(chip);
        await rig.Chat.PinAttachmentAsync(chip);
        Assert.True(chip.IsPinned);

        chip.Update("Email B", null, "mail-B"); // followed: B is not kept
        Assert.False(chip.IsPinned);
        chip.Update("Email A", null, "mail-A");
        Assert.True(chip.IsPinned);
        rig.Chat.Dispose();
        chip.Update("Email B", null, "mail-B"); // the chat is gone: nothing follows the chip, so it keeps the state it had
        Assert.True(chip.IsPinned);
        rig.Agent.Dispose();
    }

    [Fact]
    public async Task The_host_replacing_the_implicit_chip_does_not_lose_the_kept_one()
    {
        using var rig = await OpenAsync();
        var host = new Selected();
        var first = host.Chip();
        rig.Chat.Attachments.Add(first);
        var kept = await rig.Chat.PinAttachmentAsync(first);

        host.Mail = "B";
        rig.Chat.Attachments.Remove(first);
        var second = host.Chip();
        rig.Chat.Attachments.Add(second);
        var keptB = await rig.Chat.PinAttachmentAsync(second);

        Assert.Equal(new[] { kept!, keptB!, second }, rig.Chat.Attachments);
        await rig.Chat.SendAsync("Compare them.");
        var sent = LastUserText(rig.Gateway.ChatRequests[0]);
        Assert.Equal((1, 1), (Count(sent, "body-A"), Count(sent, "body-B")));
    }

    [Fact]
    public async Task Chips_stand_as_explicit_ones_in_the_order_kept_and_then_the_live_ones()
    {
        using var rig = await OpenAsync();
        var picture = AttachmentViewModel.FromContent(new MessageAttachment { Title = "Sheet2", Content = "whole sheet", Kind = "sheet" });
        var one = new Selected { Mail = "1" }.Chip();
        var two = new Selected { Mail = "2" }.Chip();
        rig.Chat.Attachments.Add(picture);
        rig.Chat.Attachments.Add(one);
        rig.Chat.Attachments.Add(two);

        var keptTwo = await rig.Chat.PinAttachmentAsync(two); // kept first, so it stands first
        var keptOne = await rig.Chat.PinAttachmentAsync(one);

        Assert.Equal(new[] { picture, keptTwo!, keptOne!, one, two }, rig.Chat.Attachments);
        Assert.Equal(new[] { false, false, false, true, true }, rig.Chat.Attachments.Select(a => a.IsImplicit));
    }

    [Fact]
    public async Task A_chip_kept_without_an_implicit_one_left_goes_to_the_end()
    {
        using var rig = await OpenAsync();
        var chip = new Selected().Chip();
        var kept = await rig.Chat.PinAttachmentAsync(chip); // not in the composer (the host took it away): still kept
        Assert.Same(kept, Assert.Single(rig.Chat.Attachments));
    }

    [Fact]
    public async Task Keeping_the_same_item_twice_adds_one_chip_and_reads_it_once()
    {
        using var rig = await OpenAsync();
        var host = new Selected();
        var chip = host.Chip();
        rig.Chat.Attachments.Add(chip);

        var first = await rig.Chat.PinAttachmentAsync(chip);
        var second = await rig.Chat.PinAttachmentAsync(chip);
        Assert.Same(first, second);
        Assert.Equal(1, host.Reads);

        host.Mail = "B"; // the host replaced the chip with a new one for the same item: the same Id
        var again = host.Chip(id: "mail-A");
        rig.Chat.Attachments.Add(again);
        Assert.Same(first, await rig.Chat.PinAttachmentAsync(again));
        Assert.Equal(1, host.Reads);
        Assert.Equal(1, rig.Chat.Attachments.Count(a => !a.IsImplicit));
    }

    [Fact]
    public async Task An_implicit_chip_and_a_kept_one_with_the_same_Id_go_once()
    {
        using var rig = await OpenAsync();
        var host = new Selected();
        var chip = host.Chip();
        rig.Chat.Attachments.Add(chip);
        await rig.Chat.PinAttachmentAsync(chip);
        host.Reads = 0;

        await rig.Chat.SendAsync("Summarise it.");
        var sent = LastUserText(rig.Gateway.ChatRequests[0]);
        Assert.Equal(1, Count(sent, "body-A"));
        Assert.Equal(0, host.Reads); // the implicit chip was not even read
        Assert.Equal(new[] { "Email A" }, rig.Chat.Turns[0].Attachments.Select(a => a.Title));

        await rig.Chat.SendAsync("And now?"); // the kept chip is gone with the first message: the implicit one goes alone
        Assert.Equal(1, Count(LastUserText(rig.Gateway.ChatRequests[1]), "body-A"));
        Assert.Equal(1, host.Reads);
    }

    [Fact]
    public async Task Chips_without_an_Id_never_count_as_the_same_item()
    {
        using var rig = await OpenAsync();
        var host = new Selected();
        var chip = new AttachmentViewModel("Selection", null, _ => Task.FromResult<MessageAttachment?>(host.Content()), isImplicit: true) { IsPinnable = true };
        rig.Chat.Attachments.Add(chip);
        var first = await rig.Chat.PinAttachmentAsync(chip);
        var second = await rig.Chat.PinAttachmentAsync(chip);
        Assert.NotSame(first, second);
        Assert.Equal(2, rig.Chat.Attachments.Count(a => !a.IsImplicit));
        Assert.False(chip.IsPinned);
        await rig.Chat.SendAsync("Go");
        Assert.Equal(3, Count(LastUserText(rig.Gateway.ChatRequests[0]), "body-A")); // two kept copies and the live chip
    }

    [Fact]
    public async Task A_chip_that_is_not_implicit_or_not_pinnable_or_gone_is_left_alone()
    {
        using var rig = await OpenAsync();
        var host = new Selected();
        var plain = host.Chip(pinnable: false);
        var explicitChip = host.Chip(id: "other", isImplicit: false); // marked pinnable, but an explicit chip is already kept
        rig.Chat.Attachments.Add(plain);
        rig.Chat.Attachments.Add(explicitChip);

        Assert.Null(await rig.Chat.PinAttachmentAsync(plain));
        Assert.Null(await rig.Chat.PinAttachmentAsync(explicitChip));
        Assert.Null(await rig.Chat.PinAttachmentAsync(null!));
        Assert.Equal(new[] { plain, explicitChip }, rig.Chat.Attachments);
        Assert.Equal(0, host.Reads);
    }

    [Fact]
    public async Task A_read_that_fails_or_returns_nothing_adds_nothing_and_the_chip_stays()
    {
        using var rig = await OpenAsync();
        var failing = new AttachmentViewModel("Email", null, _ => throw new InvalidOperationException("Outlook is busy."), isImplicit: true) { Id = "a", IsPinnable = true };
        var faulting = new AttachmentViewModel("Email", null, _ => Task.FromException<MessageAttachment?>(new InvalidOperationException("Outlook is busy.")), isImplicit: true) { Id = "b", IsPinnable = true };
        var empty = new AttachmentViewModel("Email", null, _ => Task.FromResult<MessageAttachment?>(null), isImplicit: true) { Id = "c", IsPinnable = true };
        rig.Chat.Attachments.Add(failing);
        rig.Chat.Attachments.Add(faulting);
        rig.Chat.Attachments.Add(empty);

        foreach (var chip in new[] { failing, faulting, empty })
        {
            Assert.Null(await rig.Chat.PinAttachmentAsync(chip));
            Assert.False(chip.IsPinning);
            Assert.False(chip.IsPinned);
            Assert.True(chip.OffersPin);
            Assert.True(rig.Chat.PinAttachmentCommand.CanExecute(chip)); // it can be tried again
        }
        Assert.Equal(new[] { failing, faulting, empty }, rig.Chat.Attachments);
        Assert.Null(rig.Chat.Error); // no new text, and nothing of what the read said
    }

    [Fact]
    public async Task While_the_content_is_read_the_chip_is_pinning_and_cannot_be_kept_again()
    {
        using var rig = await OpenAsync();
        var release = new TaskCompletionSource<MessageAttachment?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var chip = new AttachmentViewModel("Email", "Inbox", _ =>
        {
            reached.TrySetResult();
            return release.Task;
        }, isImplicit: true) { Id = "mail-A", IsPinnable = true };
        rig.Chat.Attachments.Add(chip);
        var changed = 0;
        rig.Chat.PinAttachmentCommand.CanExecuteChanged += (_, _) => changed++;
        var seen = new List<bool>();
        chip.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(AttachmentViewModel.IsPinning))
            {
                seen.Add(chip.IsPinning);
            }
        };
        Assert.True(rig.Chat.PinAttachmentCommand.CanExecute(chip));

        var pinning = rig.Chat.PinAttachmentAsync(chip);
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(pinning.IsCompleted);
        Assert.True(chip.IsPinning);
        Assert.False(rig.Chat.PinAttachmentCommand.CanExecute(chip));
        Assert.Null(await rig.Chat.PinAttachmentAsync(chip)); // a second click while it is read does nothing
        Assert.Single(rig.Chat.Attachments);

        release.SetResult(new MessageAttachment { Title = "Email A", Content = "body-A", Kind = "email" });
        var kept = await pinning;
        Assert.NotNull(kept);
        Assert.False(chip.IsPinning);
        Assert.Equal(new[] { true, false }, seen);
        Assert.True(changed >= 2);
        Assert.Equal(new[] { kept!, chip }, rig.Chat.Attachments);
    }

    [Fact]
    public async Task Another_chip_can_be_kept_while_one_is_read()
    {
        using var rig = await OpenAsync();
        var release = new TaskCompletionSource<MessageAttachment?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var slow = new AttachmentViewModel("Slow", null, _ => release.Task, isImplicit: true) { Id = "slow", IsPinnable = true };
        var quick = new Selected().Chip();
        rig.Chat.Attachments.Add(slow);
        rig.Chat.Attachments.Add(quick);

        var pinning = rig.Chat.PinAttachmentCommand.ExecuteAsync(slow);
        Assert.True(slow.IsPinning);
        Assert.True(rig.Chat.PinAttachmentCommand.CanExecute(quick));
        await rig.Chat.PinAttachmentCommand.ExecuteAsync(quick);
        Assert.True(quick.IsPinned);

        release.SetResult(new MessageAttachment { Title = "Slow", Content = "slow", Kind = "email" });
        await pinning;
        Assert.True(slow.IsPinned);
        Assert.Equal(2, rig.Chat.Attachments.Count(a => !a.IsImplicit));
    }

    [Fact]
    public async Task IsPinned_follows_the_kept_chip_when_it_is_added_removed_or_cleared_after_a_send()
    {
        using var rig = await OpenAsync();
        var host = new Selected();
        var chip = host.Chip();
        rig.Chat.Attachments.Add(chip);
        Assert.Equal((false, true), (chip.IsPinned, chip.OffersPin));

        var kept = await rig.Chat.PinAttachmentAsync(chip);
        Assert.Equal((true, false), (chip.IsPinned, chip.OffersPin));
        Assert.True(kept!.IsPinned); // an explicit chip with its Id is there: itself
        Assert.False(rig.Chat.PinAttachmentCommand.CanExecute(chip));

        rig.Chat.RemoveAttachmentCommand.Execute(kept); // removed with its x
        Assert.Equal((false, true), (chip.IsPinned, chip.OffersPin));
        Assert.True(rig.Chat.PinAttachmentCommand.CanExecute(chip));

        rig.Chat.Attachments.Add(new AttachmentViewModel("Email A", null, _ => Task.FromResult<MessageAttachment?>(host.Content())) { Id = "mail-A" }); // the host added one
        Assert.True(chip.IsPinned);
        rig.Chat.Attachments.RemoveAt(1);
        Assert.False(chip.IsPinned);

        kept = await rig.Chat.PinAttachmentAsync(chip);
        Assert.True(chip.IsPinned);
        await rig.Chat.SendAsync("Go"); // the explicit chip is cleared after the send
        Assert.Same(chip, Assert.Single(rig.Chat.Attachments));
        Assert.Equal((false, true), (chip.IsPinned, chip.OffersPin));
        Assert.True(rig.Chat.PinAttachmentCommand.CanExecute(chip));

        await rig.Chat.PinAttachmentAsync(chip);
        rig.Chat.Attachments.Clear();
        rig.Chat.Attachments.Add(chip);
        Assert.False(chip.IsPinned);
    }

    [Fact]
    public async Task A_new_chat_clears_the_kept_chips_and_they_can_be_kept_again()
    {
        using var rig = await OpenAsync();
        var chip = new Selected().Chip();
        rig.Chat.Attachments.Add(chip);
        await rig.Chat.PinAttachmentAsync(chip);
        Assert.True(chip.IsPinned);

        rig.Chat.NewChat();
        Assert.Same(chip, Assert.Single(rig.Chat.Attachments)); // the implicit chip stays
        Assert.False(chip.IsPinned);
        Assert.NotNull(await rig.Chat.PinAttachmentAsync(chip));
    }

    [Fact]
    public async Task The_command_runs_for_an_implicit_chip_that_can_be_kept_and_is_not_kept()
    {
        using var rig = await OpenAsync();
        var host = new Selected();
        var chip = host.Chip();
        var notPinnable = host.Chip(pinnable: false);
        var explicitChip = AttachmentViewModel.FromContent(host.Content());
        rig.Chat.Attachments.Add(chip);
        var command = rig.Chat.PinAttachmentCommand;

        Assert.True(command.CanExecute(chip));
        Assert.False(command.CanExecute(notPinnable));
        Assert.False(command.CanExecute(explicitChip));
        Assert.False(command.CanExecute(null));
        Assert.False(command.CanExecute("not a chip")); // WPF asks with a placeholder for a row that is gone

        chip.IsIncluded = false; // switched off: the chip's own state is not the command's (the skins hide the button by OffersPin)
        Assert.False(chip.OffersPin);
        chip.IsIncluded = true;
        Assert.True(chip.OffersPin);

        await command.ExecuteAsync(chip);
        Assert.False(command.CanExecute(chip));
        Assert.Equal(2, rig.Chat.Attachments.Count);
        await command.ExecuteAsync(chip); // pinned: nothing more
        Assert.Equal(2, rig.Chat.Attachments.Count);
        await command.ExecuteAsync(notPinnable);
        await command.ExecuteAsync(null);
        Assert.Equal(2, rig.Chat.Attachments.Count);
    }

    [Fact]
    public async Task A_new_chat_while_the_content_is_read_keeps_nothing()
    {
        using var rig = await OpenAsync();
        var release = new TaskCompletionSource<MessageAttachment?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reached = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var chip = new AttachmentViewModel("Email", null, token =>
        {
            reached.TrySetResult(token);
            return release.Task; // a host that ignores the token and answers late
        }, isImplicit: true) { Id = "mail-A", IsPinnable = true };
        rig.Chat.Attachments.Add(chip);

        var pinning = rig.Chat.PinAttachmentAsync(chip);
        var token = await reached.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(token.IsCancellationRequested);
        rig.Chat.NewChat();
        Assert.True(token.IsCancellationRequested);
        release.SetResult(new MessageAttachment { Title = "Email A", Content = "body-A", Kind = "email" });

        Assert.Null(await pinning);
        Assert.False(chip.IsPinning);
        Assert.Same(chip, Assert.Single(rig.Chat.Attachments));
    }

    [Fact]
    public async Task Dispose_cancels_the_read_and_a_chat_that_is_disposed_keeps_nothing()
    {
        using var rig = await OpenAsync();
        var reached = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var chip = new AttachmentViewModel("Email", null, async token =>
        {
            reached.TrySetResult(token);
            await Task.Delay(Timeout.Infinite, token);
            return null;
        }, isImplicit: true) { Id = "mail-A", IsPinnable = true };
        rig.Chat.Attachments.Add(chip);

        var pinning = rig.Chat.PinAttachmentAsync(chip);
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(10));
        rig.Chat.Dispose();

        Assert.Null(await pinning.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.False(chip.IsPinning);
        Assert.Null(await rig.Chat.PinAttachmentAsync(new Selected().Chip())); // nothing is kept after Dispose
        Assert.Same(chip, Assert.Single(rig.Chat.Attachments));
    }

    [Theory]
    [InlineData("de", "Angehängt lassen")]
    [InlineData("fr", "Garder en pièce jointe")]
    [InlineData("es", "Mantener adjunto")]
    [InlineData("zh-Hans", "保留为附件")]
    public void Keep_attached_is_in_every_language_and_differs_from_English(string language, string text)
    {
        var english = UiStrings.For(CultureInfo.GetCultureInfo("en")).PinAttachment;
        var translated = UiStrings.For(CultureInfo.GetCultureInfo(language)).PinAttachment;
        Assert.Equal("Keep attached", english);
        Assert.Equal(text, translated);
        Assert.NotEqual(english, translated);
    }
}
