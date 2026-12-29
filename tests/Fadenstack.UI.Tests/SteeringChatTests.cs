using System.ComponentModel;
using System.Text.Json;
using Fadenstack.Agents;
using Fadenstack.Agents.Tests;
using Fadenstack.Client.Tests;
using Fadenstack.Models;
using Fadenstack.Tools;
using Fadenstack.UI.Services;
using Fadenstack.UI.ViewModels;
using Xunit;

namespace Fadenstack.UI.Tests;

/// <summary>
/// Steering in the chat (sdk 0.3.7, after VS Code Copilot): a message written while a turn runs waits in
/// <see cref="AgentChatViewModel.Pending"/>. Enter sends it after the turn's current step, "Send when the answer is finished"
/// queues it, "Stop and send now" stops the turn and sends it; after a plain Stop it goes back into the composer.
/// </summary>
public class SteeringChatTests
{
    /// <summary>A read tool that holds its call until the test lets it go, as a long step the person writes during.</summary>
    public sealed class SlowSheet
    {
        private readonly TaskCompletionSource<bool> _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ManualResetEventSlim _release = new();

        public List<int> Ran { get; } = new();

        public Task Reached => _reached.Task;

        public void Release() => _release.Set();

        [AgentTool(ToolClass.Read), Description("Reads a sheet of the workbook.")]
        public string ReadSheet([Description("Sheet number")] int sheet)
        {
            Ran.Add(sheet);
            _reached.TrySetResult(true);
            _release.Wait(TimeSpan.FromSeconds(10));
            return $"Sheet {sheet} has 12 rows.";
        }
    }

    private const string SheetContract = """[{"name":"read_sheet","risk":"read"}]""";

    private sealed class Rig : IDisposable
    {
        public Gateway Gateway = null!;
        public AgentChatViewModel Chat = null!;
        public FadenstackAgent Agent = null!;
        public SlowSheet Tools = new();

        public void Dispose()
        {
            Tools.Release();
            Chat.Dispose();
            Agent.Dispose();
        }
    }

    private static async Task<Rig> Fixture(Gateway gateway, Action<AgentChatOptions>? configure = null)
    {
        var rig = new Rig { Gateway = gateway };
        var broker = new ApprovalBroker();
        rig.Agent = gateway.Builder().AddTools(rig.Tools).UseApprovals(broker).Build();
        var options = new AgentChatOptions { RenderInterval = TimeSpan.Zero };
        configure?.Invoke(options);
        rig.Chat = new AgentChatViewModel(rig.Agent, broker, InlineDispatcher.Instance, options);
        await rig.Chat.InitializeAsync();
        rig.Chat.SelectedToolMode = rig.Chat.ToolModes.First(m => m.Mode == ToolMode.Auto);
        return rig;
    }

    private static Gateway ReadsASheetFirst() => new Gateway(contract: SheetContract).Calls(("call-1", "read_sheet", """{"sheet":1}"""));

    // Enter starts the turn and waits in the tool: the chat is busy.
    private static async Task<Task> StartAndHold(Rig rig, string text)
    {
        rig.Chat.Input = text;
        var running = rig.Chat.SubmitCommand.ExecuteAsync(null);
        await rig.Tools.Reached.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(rig.Chat.IsBusy);
        return running;
    }

    // The first send has ended; what it started from Pending runs on until the chat is idle with this many turns.
    private static async Task Settled(AgentChatViewModel chat, int turns)
    {
        for (var i = 0; i < 1000 && (chat.IsBusy || chat.Turns.Count < turns); i++)
        {
            await Task.Delay(10);
        }
        Assert.False(chat.IsBusy);
        Assert.Equal(turns, chat.Turns.Count);
    }

    private static List<JsonElement> Messages(Recorded request) => request.Json.GetProperty("messages").EnumerateArray().ToList();

    private static string? LastUserText(Recorded request) => Messages(request).Last(m => m.GetProperty("role").GetString() == "user").GetProperty("content").GetString();

    [Fact]
    public async Task Enter_while_a_turn_runs_sends_the_message_after_the_current_step_with_the_steps_calls_in_the_history()
    {
        using var rig = await Fixture(ReadsASheetFirst().Says("Sheet 3 then."));
        var running = await StartAndHold(rig, "Sum up every sheet.");

        rig.Chat.Input = "Only sheet 3, please.";
        Assert.True(rig.Chat.CanSteer);
        Assert.True(rig.Chat.SubmitCommand.CanExecute(null)); // the Enter that started the turn is still running
        rig.Chat.SubmitCommand.Execute(null);
        var waiting = Assert.Single(rig.Chat.Pending);
        Assert.Equal(("Only sheet 3, please.", PendingKind.Steer, "", true), (waiting.Text, waiting.Kind, rig.Chat.Input, rig.Chat.HasPending));
        rig.Tools.Release();
        await running;
        await Settled(rig.Chat, 2);

        Assert.Equal(new[] { 1 }, rig.Tools.Ran); // the step ran to its end
        Assert.Equal(2, rig.Gateway.ChatRequests.Count); // and the model was not asked again before the steer
        var sent = Messages(rig.Gateway.ChatRequests[1]);
        Assert.Equal(new[] { "user", "assistant", "tool", "user" }, sent.Select(m => m.GetProperty("role").GetString()));
        Assert.Equal("Only sheet 3, please.", LastUserText(rig.Gateway.ChatRequests[1]));
        Assert.Equal(("Only sheet 3, please.", TurnState.Completed), (rig.Chat.Turns[1].UserText, rig.Chat.Turns[1].State));
        Assert.Equal(TurnState.Completed, rig.Chat.Turns[0].State);
        Assert.Empty(rig.Chat.Pending);
        Assert.False(rig.Chat.HasPending);
    }

    [Fact]
    public async Task A_queued_message_waits_until_the_answer_is_finished_and_then_goes_as_the_next_turn()
    {
        using var rig = await Fixture(ReadsASheetFirst().Says("Every sheet has 12 rows.").Says("Saved."));
        var running = await StartAndHold(rig, "Sum up every sheet.");

        rig.Chat.Input = "Then save the workbook.";
        rig.Chat.QueueCommand.Execute(null);
        Assert.Equal(PendingKind.Queue, Assert.Single(rig.Chat.Pending).Kind);
        rig.Tools.Release();
        await running;
        await Settled(rig.Chat, 2);

        Assert.Equal(3, rig.Gateway.ChatRequests.Count); // the first turn asked the model again and answered
        Assert.Equal("Every sheet has 12 rows.", rig.Chat.Turns[0].AnswerText);
        Assert.Equal("Then save the workbook.", LastUserText(rig.Gateway.ChatRequests[2]));
        Assert.Equal(("Then save the workbook.", "Saved."), (rig.Chat.Turns[1].UserText, rig.Chat.Turns[1].AnswerText));
        Assert.Empty(rig.Chat.Pending);
    }

    [Fact]
    public async Task Steers_go_ahead_of_queued_messages_and_go_together_as_one_message()
    {
        using var rig = await Fixture(ReadsASheetFirst().Says("Sheets 2 and 3.").Says("Saved."));
        var running = await StartAndHold(rig, "Sum up every sheet.");

        rig.Chat.Input = "Then save the workbook.";
        rig.Chat.QueueCommand.Execute(null);
        rig.Chat.Input = "Only sheet 2";
        rig.Chat.SteerCommand.Execute(null);
        rig.Chat.Input = "and sheet 3.";
        rig.Chat.SubmitCommand.Execute(null);
        Assert.Equal(new[] { "Only sheet 2", "and sheet 3.", "Then save the workbook." }, rig.Chat.Pending.Select(p => p.Text));
        rig.Tools.Release();
        await running;
        await Settled(rig.Chat, 3);

        Assert.Equal(3, rig.Gateway.ChatRequests.Count);
        Assert.Equal("Only sheet 2\n\nand sheet 3.", LastUserText(rig.Gateway.ChatRequests[1]));
        Assert.Equal("Then save the workbook.", LastUserText(rig.Gateway.ChatRequests[2]));
        Assert.Equal(new[] { "Sum up every sheet.", "Only sheet 2\n\nand sheet 3.", "Then save the workbook." }, rig.Chat.Turns.Select(t => t.UserText));
        Assert.Empty(rig.Chat.Pending);
    }

    [Fact]
    public async Task After_a_plain_stop_the_waiting_messages_and_the_draft_go_back_into_the_composer_and_nothing_is_sent()
    {
        using var rig = await Fixture(ReadsASheetFirst().Says("Never asked."));
        var running = await StartAndHold(rig, "Sum up every sheet.");

        rig.Chat.Input = "Then save the workbook.";
        rig.Chat.QueueCommand.Execute(null);
        rig.Chat.Input = "Only sheet 3.";
        rig.Chat.SubmitCommand.Execute(null);
        rig.Chat.Input = "And close it";
        rig.Chat.StopCommand.Execute(null);
        rig.Tools.Release();
        await running;
        await Settled(rig.Chat, 1);

        Assert.Equal(TurnState.Stopped, rig.Chat.Turns[0].State);
        Assert.Equal("Only sheet 3.\n\nThen save the workbook.\n\nAnd close it", rig.Chat.Input);
        Assert.Empty(rig.Chat.Pending);
        Assert.Single(rig.Gateway.ChatRequests);
    }

    [Fact]
    public async Task Stop_and_send_stops_the_turn_and_sends_the_message_at_once_and_a_queued_one_follows()
    {
        using var rig = await Fixture(ReadsASheetFirst().Says("Sheet 3 has 12 rows.").Says("Saved."));
        var running = await StartAndHold(rig, "Sum up every sheet.");

        rig.Chat.Input = "Then save the workbook.";
        rig.Chat.QueueCommand.Execute(null);
        rig.Chat.Input = "Only sheet 3.";
        rig.Chat.StopAndSendCommand.Execute(null);
        rig.Tools.Release();
        await running;
        await Settled(rig.Chat, 3);

        Assert.Equal(TurnState.Stopped, rig.Chat.Turns[0].State);
        Assert.Equal(new[] { "Sum up every sheet.", "Only sheet 3.", "Then save the workbook." }, rig.Chat.Turns.Select(t => t.UserText));
        Assert.Equal(3, rig.Gateway.ChatRequests.Count);
        // As after any stop: the stopped question carries the app's note, its step's calls and results are not kept, and the message follows.
        var afterStop = LastUserText(rig.Gateway.ChatRequests[1])!;
        Assert.StartsWith("Sum up every sheet.", afterStop);
        Assert.Contains("the person stopped your answer", afterStop);
        Assert.EndsWith("Only sheet 3.", afterStop);
        Assert.DoesNotContain(Messages(rig.Gateway.ChatRequests[1]), m => m.GetProperty("role").GetString() == "tool");
        Assert.Equal("Then save the workbook.", LastUserText(rig.Gateway.ChatRequests[2]));
        Assert.Equal("", rig.Chat.Input);
    }

    [Fact]
    public async Task A_removed_message_is_not_sent()
    {
        using var rig = await Fixture(ReadsASheetFirst().Says("Sheet 3 then."));
        var running = await StartAndHold(rig, "Sum up every sheet.");

        rig.Chat.Input = "Then save the workbook.";
        rig.Chat.QueueCommand.Execute(null);
        rig.Chat.Input = "Only sheet 3.";
        rig.Chat.SubmitCommand.Execute(null);
        rig.Chat.RemovePendingCommand.Execute(rig.Chat.Pending.Single(p => p.Kind == PendingKind.Queue));
        rig.Tools.Release();
        await running;
        await Settled(rig.Chat, 2);

        Assert.Equal(2, rig.Gateway.ChatRequests.Count);
        Assert.Equal("Only sheet 3.", LastUserText(rig.Gateway.ChatRequests[1]));
        Assert.Empty(rig.Chat.Pending);
    }

    [Fact]
    public async Task Enter_while_an_approval_card_waits_answers_no_card_and_the_message_goes_after_the_approved_step()
    {
        var broker = new ApprovalBroker();
        var gateway = new Gateway().Calls(("call-1", "add_comment", """{"page":2,"text":"ok"}""")).Says("Page 3 then.");
        var tools = new PageTools();
        using var agent = gateway.Builder().AddTools(tools).UseApprovals(broker).Build();
        using var chat = new AgentChatViewModel(agent, broker, InlineDispatcher.Instance, new AgentChatOptions { RenderInterval = TimeSpan.Zero });
        await chat.InitializeAsync();
        chat.SelectedToolMode = chat.ToolModes.First(m => m.Mode == ToolMode.Ask);
        var running = chat.SendAsync("Comment page 2.");
        var card = await Card(chat);

        chat.Input = "Only page 3.";
        chat.SubmitCommand.Execute(null);

        Assert.Single(chat.Pending);
        Assert.True(card.AllowCommand.CanExecute(null)); // still waiting: Enter answered nothing
        Assert.Empty(tools.Ran);
        card.AllowCommand.Execute(null);
        await running;
        await Settled(chat, 2);
        Assert.Equal(new[] { "add_comment 2 ok" }, tools.Ran);
        Assert.Equal("Only page 3.", LastUserText(gateway.ChatRequests[1]));
    }

    private static async Task<Fadenstack.UI.Parts.ApprovalPart> Card(AgentChatViewModel chat)
    {
        for (var i = 0; i < 500; i++)
        {
            var card = chat.Turns.ToSnapshot().SelectMany(t => t.Parts.ToSnapshot()).OfType<Fadenstack.UI.Parts.ApprovalPart>()
                .FirstOrDefault(p => p.AllowCommand.CanExecute(null));
            if (card is not null)
            {
                return card;
            }
            await Task.Delay(10);
        }
        throw new TimeoutException("No approval card.");
    }

    [Fact]
    public async Task Enter_sends_at_once_when_idle_and_nothing_waits_without_text_or_without_a_running_turn()
    {
        using var rig = await Fixture(new Gateway(contract: SheetContract).Says("Hello."));

        Assert.False(rig.Chat.CanSteer);
        Assert.False(rig.Chat.SubmitCommand.CanExecute(null)); // no text
        rig.Chat.Input = "Hi";
        Assert.False(rig.Chat.CanSteer); // idle: Enter sends, nothing waits
        Assert.False(rig.Chat.SteerCommand.CanExecute(null));
        Assert.False(rig.Chat.QueueCommand.CanExecute(null));
        Assert.False(rig.Chat.StopAndSendCommand.CanExecute(null));
        await rig.Chat.SubmitCommand.ExecuteAsync(null);

        Assert.Empty(rig.Chat.Pending);
        Assert.Equal(("Hi", "Hello."), (rig.Chat.Turns.Single().UserText, rig.Chat.Turns.Single().AnswerText));
        Assert.Single(rig.Gateway.ChatRequests);
    }

    [Fact]
    public async Task While_a_turn_runs_an_empty_composer_sends_nothing()
    {
        using var rig = await Fixture(ReadsASheetFirst().Says("Done."));
        var running = await StartAndHold(rig, "Sum up every sheet.");

        rig.Chat.Input = "   ";
        Assert.False(rig.Chat.CanSteer);
        Assert.False(rig.Chat.SubmitCommand.CanExecute(null));
        rig.Chat.SteerCommand.Execute(null);
        Assert.Empty(rig.Chat.Pending);
        rig.Tools.Release();
        await running;
        await Settled(rig.Chat, 1);

        Assert.Equal(2, rig.Gateway.ChatRequests.Count); // no steer: the turn asked the model again and answered
        Assert.Equal("Done.", rig.Chat.Turns[0].AnswerText);
    }

    private static readonly SkillOption Summary = new() { Slug = "summary", Name = "Short summary" };

    private static AttachmentViewModel Chip(string title, string content) =>
        AttachmentViewModel.FromContent(new MessageAttachment { Title = title, Content = content, Kind = "sheet" });

    private static string Content(Recorded request) => LastUserText(request) ?? "";

    [Fact]
    public async Task A_second_Enter_while_the_host_prepares_the_send_keeps_no_copy_of_the_message()
    {
        var prepared = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var rig = await Fixture(new Gateway(contract: SheetContract).Says("Ok."), o => o.BeforeSend = async (_, _) =>
        {
            prepared.TrySetResult();
            await go.Task;
        });

        rig.Chat.Input = "Summarise the file.";
        var running = rig.Chat.SubmitCommand.ExecuteAsync(null);
        await prepared.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(rig.Chat.IsBusy);
        Assert.False(rig.Chat.CanSteer); // the text in the composer is the message being sent
        rig.Chat.SubmitCommand.Execute(null);
        rig.Chat.QueueCommand.Execute(null);
        Assert.Empty(rig.Chat.Pending);
        go.SetResult();
        await running;
        await Settled(rig.Chat, 1);

        Assert.Single(rig.Gateway.ChatRequests);
        Assert.Equal(("", false), (rig.Chat.Input, rig.Chat.HasPending));
    }

    [Fact]
    public async Task A_waiting_message_takes_the_composers_chips_skills_and_context_at_Enter_and_a_later_chip_stays()
    {
        using var rig = await Fixture(ReadsASheetFirst().Says("Sheet 3 then."));
        var running = await StartAndHold(rig, "Sum up every sheet.");
        var selection = "A1:B2";
        var selected = new AttachmentViewModel("Selection", "range", _ =>
            Task.FromResult<MessageAttachment?>(new MessageAttachment { Title = selection, Content = $"cells {selection}", Kind = "selection" }), isImplicit: true);
        rig.Chat.Attachments.Add(selected);
        rig.Chat.Attachments.Add(Chip("Sheet2", "whole sheet two"));
        rig.Chat.PickedSkills.Add(Summary);

        rig.Chat.Input = "Only sheet 3, please.";
        rig.Chat.SubmitCommand.Execute(null);
        Assert.Single(rig.Chat.Pending);
        Assert.Same(selected, Assert.Single(rig.Chat.Attachments)); // the implicit chip stays, read now for the message
        Assert.Empty(rig.Chat.PickedSkills);
        selection = "C3:D4";
        var later = Chip("Notes", "the notes");
        rig.Chat.Attachments.Add(later);
        rig.Tools.Release();
        await running;
        await Settled(rig.Chat, 2);

        var sent = Content(rig.Gateway.ChatRequests[1]);
        Assert.Contains("whole sheet two", sent);
        Assert.Contains("cells A1:B2", sent); // what was selected when the person sent it
        Assert.DoesNotContain("C3:D4", sent);
        Assert.DoesNotContain("the notes", sent);
        Assert.Equal(new[] { "summary" }, rig.Gateway.ChatRequests[1].Json.GetProperty("skills").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(new[] { "Short summary", "Sheet2", "Selection" }, rig.Chat.Turns[1].Attachments.Select(a => a.Title));
        Assert.Equal(new[] { selected, later }, rig.Chat.Attachments);
    }

    [Fact]
    public async Task A_waiting_message_takes_a_kept_item_once_and_a_stop_gives_it_back_once()
    {
        using var rig = await Fixture(ReadsASheetFirst().Says("Sheet 3 then."));
        var running = await StartAndHold(rig, "Sum up every sheet.");
        var selected = new AttachmentViewModel("Selection", "range", _ =>
            Task.FromResult<MessageAttachment?>(new MessageAttachment { Title = "A1:B2", Content = "cells A1:B2", Kind = "selection" }), isImplicit: true)
        { Id = "A1:B2", IsPinnable = true };
        rig.Chat.Attachments.Add(selected);
        var kept = await rig.Chat.PinAttachmentAsync(selected);
        Assert.NotNull(kept);

        rig.Chat.Input = "Only sheet 3, please.";
        rig.Chat.SubmitCommand.Execute(null);
        Assert.Single(rig.Chat.Pending);
        Assert.Same(selected, Assert.Single(rig.Chat.Attachments)); // the kept chip went with the waiting message
        Assert.False(selected.IsPinned);
        rig.Tools.Release();
        await running;
        await Settled(rig.Chat, 2);

        var sent = Content(rig.Gateway.ChatRequests[1]);
        Assert.Equal(1, sent.Split("cells A1:B2").Length - 1); // the kept item, not the implicit chip as well
        Assert.Equal(new[] { "Selection" }, rig.Chat.Turns[1].Attachments.Select(a => a.Title));
    }

    [Fact]
    public async Task A_stop_puts_a_kept_chip_back_unless_the_item_was_kept_again_meanwhile()
    {
        using var rig = await Fixture(ReadsASheetFirst());
        var running = await StartAndHold(rig, "Sum up every sheet.");
        var selected = new AttachmentViewModel("Selection", "range", _ =>
            Task.FromResult<MessageAttachment?>(new MessageAttachment { Title = "A1:B2", Content = "cells A1:B2", Kind = "selection" }), isImplicit: true)
        { Id = "A1:B2", IsPinnable = true };
        rig.Chat.Attachments.Add(selected);
        var kept = await rig.Chat.PinAttachmentAsync(selected);
        rig.Chat.Input = "Then save the workbook.";
        rig.Chat.QueueCommand.Execute(null);
        Assert.Same(selected, Assert.Single(rig.Chat.Attachments));
        var again = await rig.Chat.PinAttachmentAsync(selected); // the same item, kept again while the message waits
        Assert.NotSame(kept, again);

        rig.Chat.StopCommand.Execute(null);
        Assert.Equal(new[] { again!, selected }, rig.Chat.Attachments); // not the item twice
        Assert.True(selected.IsPinned);
        rig.Tools.Release();
        await running;
        await Settled(rig.Chat, 1);
    }

    [Fact]
    public async Task A_plain_stop_gives_the_waiting_messages_chips_and_skills_back_to_the_composer_at_once()
    {
        using var rig = await Fixture(ReadsASheetFirst());
        var running = await StartAndHold(rig, "Sum up every sheet.");
        var sheet = Chip("Sheet2", "whole sheet two");
        rig.Chat.Attachments.Add(sheet);
        rig.Chat.PickedSkills.Add(Summary);
        rig.Chat.Input = "Then save the workbook.";
        rig.Chat.QueueCommand.Execute(null);
        Assert.Empty(rig.Chat.Attachments);

        rig.Chat.StopCommand.Execute(null);
        Assert.Equal(("Then save the workbook.", false), (rig.Chat.Input, rig.Chat.HasPending)); // before the step has ended
        Assert.Same(sheet, Assert.Single(rig.Chat.Attachments));
        Assert.Same(Summary, Assert.Single(rig.Chat.PickedSkills));
        rig.Tools.Release();
        await running;
        await Settled(rig.Chat, 1);
        Assert.Single(rig.Gateway.ChatRequests);
        Assert.Equal("Then save the workbook.", rig.Chat.Input);
        Assert.Single(rig.Chat.Attachments);
    }

    [Fact]
    public async Task A_waiting_message_never_goes_into_another_chat()
    {
        AgentChatViewModel chat = null!;
        using var rig = await Fixture(ReadsASheetFirst().Says("Done.").Says("Saved."), o => o.AfterSend = _ => chat.NewChat());
        chat = rig.Chat;
        var running = await StartAndHold(rig, "Sum up every sheet.");
        var sheet = Chip("Sheet2", "whole sheet two");
        chat.Attachments.Add(sheet);
        chat.Input = "Then save the workbook.";
        chat.QueueCommand.Execute(null);
        rig.Tools.Release();
        await running;
        await Settled(chat, 0); // the host opened a new chat after the answer

        Assert.Equal(2, rig.Gateway.ChatRequests.Count);
        Assert.Equal(("Then save the workbook.", false), (chat.Input, chat.HasPending));
        Assert.Same(sheet, Assert.Single(chat.Attachments));
    }

    [Fact]
    public async Task When_the_host_refuses_a_waiting_message_it_goes_back_into_the_composer_with_its_chips()
    {
        using var rig = await Fixture(ReadsASheetFirst().Says("Done.").Says("Saved."), o => o.BeforeSend = (message, _) =>
            message.Text == "Then save the workbook." ? throw new InvalidOperationException("Select a file first.") : Task.CompletedTask);
        var running = await StartAndHold(rig, "Sum up every sheet.");
        var sheet = Chip("Sheet2", "whole sheet two");
        rig.Chat.Attachments.Add(sheet);
        rig.Chat.Input = "Then save the workbook.";
        rig.Chat.QueueCommand.Execute(null);
        rig.Chat.Input = "And close it";
        rig.Tools.Release();
        await running;
        await Settled(rig.Chat, 1);

        Assert.Equal(2, rig.Gateway.ChatRequests.Count);
        Assert.Equal(("Select a file first.", "Then save the workbook.\n\nAnd close it", false),
            (rig.Chat.Error, rig.Chat.Input, rig.Chat.HasPending));
        Assert.Same(sheet, Assert.Single(rig.Chat.Attachments));
    }

    [Fact]
    public async Task What_the_person_attaches_while_the_host_prepares_a_waiting_message_stays_in_the_composer()
    {
        var preparing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        AgentChatViewModel chat = null!;
        using var rig = await Fixture(ReadsASheetFirst().Says("Done.").Says("Saved."), o => o.BeforeSend = async (message, _) =>
        {
            if (message.Text != "Then save the workbook.")
            {
                return;
            }
            preparing.TrySetResult();
            await go.Task;
            chat.Attachments.Add(Chip("Workbook", "what the host read"));
        });
        chat = rig.Chat;
        var running = await StartAndHold(rig, "Sum up every sheet.");
        chat.Input = "Then save the workbook.";
        chat.QueueCommand.Execute(null);
        rig.Tools.Release();
        await running;
        await preparing.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // The person, meanwhile: a chip of their own, and the selection kept.
        var later = Chip("ForLater", "for the next message");
        chat.Attachments.Add(later);
        var selected = new AttachmentViewModel("Selection", "range", _ =>
            Task.FromResult<MessageAttachment?>(new MessageAttachment { Title = "A1:B2", Content = "cells A1:B2", Kind = "selection" }), isImplicit: true)
        { Id = "A1:B2", IsPinnable = true };
        chat.Attachments.Add(selected);
        var kept = await chat.PinAttachmentAsync(selected);
        go.SetResult();
        await Settled(chat, 2);

        Assert.Equal(new[] { "Workbook" }, chat.Turns[1].Attachments.Select(a => a.Title));
        var sent = Content(rig.Gateway.ChatRequests[2]);
        Assert.Contains("what the host read", sent);
        Assert.DoesNotContain("for the next message", sent);
        Assert.DoesNotContain("cells A1:B2", sent);
        Assert.Equal(new[] { later, kept!, selected }, chat.Attachments);
    }

    [Fact]
    public async Task A_host_that_sends_at_once_after_an_answer_keeps_the_waiting_message_for_after_its_own()
    {
        AgentChatViewModel chat = null!;
        var followed = false;
        using var rig = await Fixture(ReadsASheetFirst().Says("Done.").Says("Checked.").Says("Saved."), o => o.AfterSend = _ignored =>
        {
            if (!followed)
            {
                followed = true;
                _ = chat.SendAsync("Check the totals.");
            }
        });
        chat = rig.Chat;
        var running = await StartAndHold(rig, "Sum up every sheet.");
        chat.Attachments.Add(Chip("Sheet2", "whole sheet two"));
        chat.Input = "Then save the workbook.";
        chat.QueueCommand.Execute(null);
        rig.Tools.Release();
        await running;
        await Settled(chat, 3);

        Assert.Equal(new[] { "Sum up every sheet.", "Check the totals.", "Then save the workbook." }, chat.Turns.Select(t => t.UserText));
        Assert.Equal(new[] { "Sheet2" }, chat.Turns[2].Attachments.Select(a => a.Title));
        Assert.Contains("whole sheet two", Content(rig.Gateway.ChatRequests[3]));
        Assert.Equal(("", false, 0), (chat.Input, chat.HasPending, chat.Attachments.Count));
    }

    [Fact]
    public async Task After_stop_everything_a_host_that_sends_at_once_does_not_let_the_waiting_message_go()
    {
        AgentChatViewModel chat = null!;
        var followed = false;
        using var rig = await Fixture(ReadsASheetFirst().Says("Checked.").Says("Never asked."), o => o.AfterSend = _ignored =>
        {
            if (!followed)
            {
                followed = true;
                _ = chat.SendAsync("Check the totals.");
            }
        });
        chat = rig.Chat;
        var running = await StartAndHold(rig, "Sum up every sheet.");
        var sheet = Chip("Sheet2", "whole sheet two");
        chat.Attachments.Add(sheet);
        chat.Input = "Then save the workbook.";
        chat.QueueCommand.Execute(null);
        await rig.Agent.StopAllAsync();
        rig.Tools.Release();
        await running;
        await Settled(chat, 2);

        Assert.Equal(new[] { "Sum up every sheet.", "Check the totals." }, chat.Turns.Select(t => t.UserText));
        Assert.Equal(2, rig.Gateway.ChatRequests.Count);
        Assert.Equal(("Then save the workbook.", false), (chat.Input, chat.HasPending));
        Assert.Same(sheet, Assert.Single(chat.Attachments));
    }
}
