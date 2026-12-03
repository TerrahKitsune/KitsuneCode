using System.Text.Json;
using KitsuneCode.Cli.Ui;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Providers;
using KitsuneCode.Core.Tools.BuiltIn;
using Terminal.Gui.App;
using Terminal.Gui.Input;
using Terminal.Gui.Testing;
using Terminal.Gui.Views;

namespace KitsuneCode.Tests.Ui;

/// <summary>What Enter and Esc do in the dialogs that ask the user something.</summary>
[Collection("ui")]
public class DialogKeysTests
{
    private static readonly Question Colour = new("Which colour?", "Colour", [new QuestionOption("Red", "Warm"), new QuestionOption("Blue", "Cold")], false);

    [Fact]
    public void Enter_on_a_question_page_goes_on_with_the_highlighted_choice()
    {
        var draft = new DialogQuestions.Draft();

        var step = Press(app => new DialogQuestions(app).ShowPage([Colour], 0, draft, CancellationToken.None), Key.CursorDown, Key.Enter);

        Assert.Equal(DialogQuestions.Step.Next, step);
        Assert.Equal([1], draft.Chosen);
    }

    [Fact]
    public void Enter_in_the_text_field_of_a_question_page_goes_on_with_what_was_typed()
    {
        var draft = new DialogQuestions.Draft();

        var step = Press(app => new DialogQuestions(app).ShowPage([Colour], 0, draft, CancellationToken.None), Key.Tab, new Key('g'), new Key('o'), Key.Enter);

        Assert.Equal(DialogQuestions.Step.Next, step);
        Assert.Equal("go", draft.Other);
    }

    [Fact]
    public void Esc_on_a_question_page_declines()
    {
        var step = Press(app => new DialogQuestions(app).ShowPage([Colour], 0, new DialogQuestions.Draft(), CancellationToken.None), Key.Esc);

        Assert.Equal(DialogQuestions.Step.Declined, step);
    }

    [Fact]
    public void Enter_on_a_form_page_goes_on_with_what_was_typed_and_esc_cancels()
    {
        var fields = DialogElicitation.Fields(JsonDocument.Parse("""{ "type": "object", "properties": { "name": { "type": "string", "title": "Name" } } }""").RootElement);
        var typed = new Dictionary<string, JsonElement>();

        var entered = Press(app => new DialogElicitation(app).ShowPage("server asks", "Your name?", fields, 0, typed, CancellationToken.None), new Key('f'), new Key('o'), new Key('x'), Key.Enter);
        var escaped = Press(app => new DialogElicitation(app).ShowPage("server asks", "Your name?", fields, 0, [], CancellationToken.None), Key.Esc);

        Assert.Equal(DialogElicitation.Step.Next, entered);
        Assert.Equal("fox", typed["name"].GetString());
        Assert.Equal(DialogElicitation.Step.Cancel, escaped);
    }

    [Fact]
    public void Enter_on_the_add_model_form_adds_with_what_was_typed_and_esc_cancels()
    {
        var known = KnownModel.Of(null, null);

        var entered = Press(app => AddModelForm(app).AskModelForm("m", known), new Key('9'), new Key('0'), new Key('0'), new Key('0'), Key.Enter);
        var escaped = Press(app => AddModelForm(app).AskModelForm("m", known), Key.Esc);

        Assert.Equal(9000, entered?.ContextWindow);
        Assert.Null(escaped);
    }

    private static ProviderDialogs AddModelForm(IApplication app) =>
        new(app, new KitsunePaths(Path.GetTempPath()), new HttpClient(), _ => { }, () => { });

    /// <summary>Runs <paramref name="show"/> (which opens a dialog) and presses <paramref name="keys"/> once it is up; a dialog the keys did not close is a failure.</summary>
    private static T Press<T>(Func<IApplication, T> show, params Key[] keys)
    {
        OnlyOn.Terminal();
        using IApplication app = Application.Create();
        app.Init(null);
        bool leftOpen = false;
        app.AddTimeout(TimeSpan.FromMilliseconds(300), () =>
        {
            foreach (var key in keys)
            {
                app.InjectKey(key);
            }

            return false;
        });
        app.AddTimeout(TimeSpan.FromSeconds(3), () =>
        {
            if (app.TopRunnableView is Dialog dialog)
            {
                leftOpen = true;
                dialog.RequestStop();
            }

            return false;
        });
        var result = show(app);
        Assert.False(leftOpen, "the keys did not close the dialog");
        return result;
    }
}
