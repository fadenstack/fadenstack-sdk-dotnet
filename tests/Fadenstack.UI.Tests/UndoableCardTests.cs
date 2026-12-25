using System.Globalization;
using Fadenstack.Agents;
using Fadenstack.Tools;
using Fadenstack.UI.Parts;
using Xunit;

namespace Fadenstack.UI.Tests;

/// <summary>
/// A destructive call the app says can be undone says so on its card, for a while and no more (ApprovalRequest.Undoable); every other
/// card says what it said before.
/// </summary>
public class UndoableCardTests
{
    private static ApprovalPart Card(ToolClass toolClass, bool undoable, string culture = "en-GB") =>
        new(new ApprovalRequest { ToolName = "delete_note", ToolClass = toolClass, Undoable = undoable }, ApprovalState.Pending, 200,
            new UiStrings(CultureInfo.GetCultureInfo(culture)));

    [Fact]
    public void A_deletion_that_can_be_undone_says_so_for_a_while_and_is_still_shown_as_a_deletion()
    {
        var card = Card(ToolClass.Destructive, undoable: true);

        Assert.Equal(("Can be undone for a while", "It deletes something. You can undo this for a while."), (card.ClassLabel, card.Reason));
        Assert.True(card.IsDestructive);
        Assert.Equal("Eine Zeit lang rückgängig zu machen", Card(ToolClass.Destructive, undoable: true, "de-DE").ClassLabel);
    }

    [Fact]
    public void Settings_names_a_choice_to_delete_without_asking_and_says_when_this_agent_does_not_use_it()
    {
        var strings = new UiStrings(CultureInfo.GetCultureInfo("en-GB"));
        var kept = new StoredApproval("delete_note", ToolClass.Destructive, DateTimeOffset.UtcNow) { Source = "host", Kind = StoredApprovalKinds.Destructive };
        var ordinary = new StoredApproval("delete_note", ToolClass.Destructive, DateTimeOffset.UtcNow) { Source = "host" };

        Assert.Equal("delete_note, deletes without asking if it can be undone", strings.SettingsKept(kept, keepsDestructive: true));
        Assert.Equal("delete_note, allowed to delete without asking if it can be undone (not used by this agent)", strings.SettingsKept(kept, keepsDestructive: false));
        Assert.Equal("delete_note, always", strings.SettingsKept(ordinary, keepsDestructive: true));
        Assert.Equal("delete_note, löscht ohne Nachfrage, wenn sich das Löschen rückgängig machen lässt",
            new UiStrings(CultureInfo.GetCultureInfo("de-DE")).SettingsKept(kept, keepsDestructive: true));
    }

    [Theory]
    [InlineData(ToolClass.Destructive, false)]
    [InlineData(ToolClass.Write, true)]
    [InlineData(ToolClass.Read, true)]
    [InlineData(ToolClass.Unknown, true)]
    public void Every_other_card_says_what_its_class_says(ToolClass toolClass, bool undoable)
    {
        var strings = new UiStrings(CultureInfo.GetCultureInfo("en-GB"));
        var card = Card(toolClass, undoable);

        Assert.Equal((strings.ApprovalClassLabel(toolClass), strings.ApprovalWhy(toolClass)), (card.ClassLabel, card.Reason));
    }
}
