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

    [Fact]
    public void Enter_on_a_permission_prompt_allows_once_and_esc_answers_nothing()
    {
        var entered = Press(app => DialogPermissionPrompt.Show(app, "Permission", "The agent wants to run ls.", "Allow once", "Deny"), Key.Enter);
        var escaped = Press(app => DialogPermissionPrompt.Show(app, "Permission", "The agent wants to run ls.", "Allow once", "Deny"), Key.Esc);

        Assert.Equal(0, entered);
        Assert.Null(escaped);
    }

    [Fact]
    public void A_permission_prompt_taller_than_the_screen_opens_at_the_top_and_scrolls_with_the_arrow_keys()
    {
        OnlyOn.Terminal();
        using IApplication app = Application.Create();
        app.Init(null);
        string message = "The agent wants to run edit.\n\n" + string.Join('\n', Enumerable.Range(1, 200).Select(n => $"line {n}"));
        int? topWhenOpened = null;
        int? topAfterTwoDown = null;
        app.AddTimeout(TimeSpan.FromMilliseconds(300), () =>
        {
            var text = app.TopRunnableView!.SubViews.OfType<TextView>().Single();
            topWhenOpened = text.Viewport.Y;
            app.InjectKey(Key.CursorDown);
            app.InjectKey(Key.CursorDown);
            topAfterTwoDown = text.Viewport.Y;
            app.InjectKey(Key.Esc);
            return false;
        });

        DialogPermissionPrompt.Show(app, "Permission", message, "Allow once", "Deny");

        Assert.Equal(0, topWhenOpened);
        Assert.Equal(2, topAfterTwoDown);
    }

    [Fact]
    public void A_question_taller_than_the_screen_keeps_its_choices_in_view_and_scrolls_with_page_down()
    {
        OnlyOn.Terminal();
        using IApplication app = Application.Create();
        app.Init(null);
        var tall = Colour with { Text = string.Join(' ', Enumerable.Range(1, 3000).Select(n => $"word{n}")) };
        int? topWhenOpened = null;
        int? topAfterPageDown = null;
        bool choicesInView = false;
        app.AddTimeout(TimeSpan.FromMilliseconds(300), () =>
        {
            var dialog = app.TopRunnableView!;
            var text = dialog.SubViews.OfType<TextView>().Single();
            choicesInView = dialog.SubViews.Where(v => v is ListView or TextField).All(v => v.Frame.Y >= text.Frame.Bottom && v.Frame.Bottom <= dialog.Viewport.Height);
            topWhenOpened = text.Viewport.Y;
            app.InjectKey(Key.PageDown);
            topAfterPageDown = text.Viewport.Y;
            app.InjectKey(Key.Esc);
            return false;
        });

        new DialogQuestions(app).ShowPage([tall], 0, new DialogQuestions.Draft(), CancellationToken.None);

        Assert.True(choicesInView, "the choices and the field are below the text, inside the dialog");
        Assert.Equal(0, topWhenOpened);
        Assert.True(topAfterPageDown > 0, "Page Down scrolls the text");
    }

    [Theory]
    [InlineData("\"b\"", new[] { 1 })]
    [InlineData("[\"c\", \"a\"]", new[] { 2, 0 })]
    [InlineData("\"unknown\"", new int[0])]
    [InlineData("7", new int[0])]
    [InlineData("[\"a\", 7, null]", new[] { 0 })]
    public void A_choice_field_starts_on_the_rows_its_value_names(string value, int[] rows)
    {
        List<(string Value, string Title)> choices = [("a", "A"), ("b", "B"), ("c", "C")];

        Assert.Equal(rows, DialogElicitation.PickedRows(choices, JsonDocument.Parse(value).RootElement));
        Assert.Empty(DialogElicitation.PickedRows(choices, null));
    }

    [Theory]
    [InlineData(false, null, 0, null)]
    [InlineData(false, "b", 2, "b")]
    [InlineData(true, null, 0, "a")]
    [InlineData(true, "b", 1, "b")]
    public void A_one_answer_field_that_may_be_left_out_starts_on_a_row_that_picks_nothing(bool required, string? given, int startRow, string? answer)
    {
        List<(string Value, string Title)> choices = [("a", "A"), ("b", "B")];
        var field = new DialogElicitation.Field("size", "string", required, "Size", string.Empty, choices, null);
        JsonElement? value = given is null ? null : JsonSerializer.SerializeToElement(given);

        int row = DialogElicitation.StartRow(field, DialogElicitation.PickedRows(choices, value));

        Assert.Equal(!required, DialogElicitation.HasNoChoiceRow(field));
        Assert.Equal(startRow, row);
        Assert.Equal(answer, DialogElicitation.ChoiceAt(field, row)?.GetString());
        Assert.Null(DialogElicitation.ChoiceAt(field, null));
    }

    [Fact]
    public void A_field_with_several_answers_has_no_row_that_picks_nothing()
    {
        var field = new DialogElicitation.Field("sizes", "array", false, "Sizes", string.Empty, [("a", "A")], null);

        Assert.False(DialogElicitation.HasNoChoiceRow(field));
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
