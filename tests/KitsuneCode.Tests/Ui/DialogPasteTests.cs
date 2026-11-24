using KitsuneCode.Cli.Ui;

namespace KitsuneCode.Tests.Ui;

public class DialogPasteTests
{
    [Fact]
    public void With_no_dialog_open_a_paste_is_left_for_the_chat_input()
    {
        Assert.False(Dialogs.AnyOpen);
        Assert.False(Dialogs.HandlePaste("/some/pasted/path.txt"));
    }
}
