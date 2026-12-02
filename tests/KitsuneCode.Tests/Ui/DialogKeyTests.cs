using System.Collections.ObjectModel;
using KitsuneCode.Cli.Ui;
using Terminal.Gui.Input;

namespace KitsuneCode.Tests.Ui;

public class DialogKeyTests
{
    private static readonly Dictionary<char, string> Actions = new() { ['d'] = "delete", ['m'] = "move" };

    [Theory]
    [InlineData('d', "delete")]
    [InlineData('D', "delete")]
    [InlineData('m', "move")]
    [InlineData('M', "move")]
    [InlineData('x', null)]
    public void Action_keys_work_in_either_case(char key, string? expected) =>
        Assert.Equal(expected, Dialogs.ActionFor(new Key(key), Actions));

    [Fact]
    public void Ctrl_and_Alt_combinations_are_not_action_keys() =>
        Assert.Null(Dialogs.ActionFor(Key.D.WithCtrl, Actions));

    [Theory]
    [InlineData('d')]
    [InlineData('D')]
    public void The_pick_list_offers_letter_keys_to_its_owner_before_its_own_jump_to_item_search(char key)
    {
        // The jump-to-item search of a plain ListView took the letter first, so 'd' never reached the dialog.
        var list = new Dialogs.PickList();
        list.SetSource(new ObservableCollection<string>(["delete me", "dull row", "other"]));
        var seen = new List<string>();
        list.Intercept = k =>
        {
            seen.Add(k.ToString());
            return true;
        };

        list.NewKeyDownEvent(new Key(key));

        Assert.Single(seen);
    }
}
