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
