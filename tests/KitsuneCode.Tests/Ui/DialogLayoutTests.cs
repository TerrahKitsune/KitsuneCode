using System.Drawing;
using KitsuneCode.Cli.Ui;
using Terminal.Gui.App;
using Terminal.Gui.Views;

namespace KitsuneCode.Tests.Ui;

/// <summary>
/// Where the dialogs put their controls when they are really laid out (120 x 30): every control must lie inside the dialog's content area,
/// which the border, buttons and shadow take rows from, and no two may overlap. A text field outside it is never drawn.
/// </summary>
[Collection("ui")]
public class DialogLayoutTests
{
    private const string LongMessage = "The server needs to know how you want the release notes written before it goes on, and it will not ask again for the rest of this session.";

    private const string FormSchema = """
        {
          "type": "object",
          "required": ["style"],
          "properties": {
            "style": { "type": "string", "title": "Style", "description": "How the notes are worded. Terse lists one line per change; narrative writes a paragraph per area, which reads better for a large release but takes far longer to produce.", "oneOf": [{ "const": "terse", "title": "Terse" }, { "const": "narrative", "title": "Narrative" }] },
            "count": { "type": "integer", "title": "Count", "default": 5 },
            "draft": { "type": "boolean", "title": "Mark as draft" }
          }
        }
        """;

    private static readonly KitsuneCode.Core.Tools.BuiltIn.Question LongQuestion = new(
        "I have a browser automation tool available. Should I use it to actually launch and test the game after each milestone, or is reading the code enough for you this time?",
        "Verification",
        [
            new("Use browser testing", "Open index.html in a real browser via automation, take screenshots, simulate key presses and check that each milestone really works before moving on"),
            new("Code inspection only", "Verify by code review only; skip browser-based testing"),
            new("Neither", string.Empty),
        ],
        false);

    [Theory]
    [InlineData("File path (opencode config format: opencode.json / .jsonc):", false)]
    [InlineData("Name:", false)]
    [InlineData("API key, or a {file:path} / {env:NAME} reference; blank for none. A pasted key is saved to providers/<name>.key and shown nowhere:", true)]
    public void The_ask_dialog_has_its_field_inside_the_content_below_its_prompt(string prompt, bool secret)
    {
        var (content, controls) = Layout(app => Dialogs.Ask(app, "Ask", prompt, secret: secret));

        AssertFits(content, controls);
        var label = controls.Single(c => c.Kind == "Label" && c.Text == prompt);
        var field = controls.Single(c => c.Kind == "TextField");
        Assert.True(field.Frame.Y >= label.Frame.Bottom, "the field is below the prompt");
        Assert.Equal(2, controls.Count(c => c.Kind == "Label" && c.Text is "[" or "]")); // the brackets are laid out too
    }

    [Fact]
    public void The_field_has_the_focus_when_the_dialog_runs_and_a_paste_goes_into_it()
    {
        OnlyOn.Terminal();
        using IApplication app = Application.Create();
        app.Init(null);
        bool focused = false, handled = false;
        string text = string.Empty;
        app.AddTimeout(TimeSpan.FromMilliseconds(500), () =>
        {
            if (app.TopRunnableView is Dialog dialog && dialog.SubViews.OfType<TextField>().SingleOrDefault() is { } field)
            {
                focused = field.HasFocus;
                handled = Dialogs.HandlePaste("/pasted/example.txt");
                text = field.Text;
            }
            else
            {
                app.RequestStop();
            }

            (app.TopRunnableView as Dialog)?.RequestStop();
            return false;
        });

        string? answer = Dialogs.Ask(app, "Import providers", "File path:", "ab");

        Assert.True(focused, "the text field has the focus when the dialog is up");
        Assert.True(handled);
        Assert.Equal("ab/pasted/example.txt", text);
        Assert.False(Dialogs.OpenDialogs.Count > 0);
        Assert.Null(answer); // closed by the test, not answered
    }

    [Fact]
    public void The_wait_dialog_shows_its_message()
    {
        var (content, controls) = Layout(app => Dialogs.Wait<int>(app, "Wait", "Listing models… (Esc cancels)", async ct =>
        {
            await Task.Delay(System.Threading.Timeout.Infinite, ct);
            return 0;
        }));
        AssertFits(content, controls);
        Assert.Contains(controls, c => c.Text.StartsWith("Listing models"));
    }

    [Fact]
    public void The_add_model_form_has_all_five_fields_inside_the_content_with_their_error_labels_when_nothing_is_known()
    {
        var (content, controls) = AddModelForm(KitsuneCode.Core.Providers.KnownModel.Of(null, null));

        AssertFits(content, controls);
        Assert.Equal(5, controls.Count(c => c.Kind == "TextField"));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(1)]
    public void The_add_model_form_fits_with_fewer_than_five_fields_and_shows_only_the_unknown_ones(int fields)
    {
        var known = fields == 2
            ? KitsuneCode.Core.Providers.KnownModel.Of(new KitsuneCode.Core.Providers.ListedModel(1048576, 393216, true), null)
            : KitsuneCode.Core.Providers.KnownModel.Of(null, new KitsuneCode.Core.Providers.LoadedModelInfo("x", true, 229376, 1, ["low", "high"]));
        var (content, controls) = AddModelForm(known);

        AssertFits(content, controls);
        Assert.Equal(fields, controls.Count(c => c.Kind == "TextField"));
        Assert.All(controls.Where(c => c.Kind == "TextField"), c => Assert.Equal(string.Empty, c.Text));
        Assert.DoesNotContain(controls, c => c.Text.Contains("detected"));
    }

    [Fact]
    public void A_question_page_shows_the_question_and_every_explanation_in_full_inside_the_dialog()
    {
        var (content, controls) = Layout(app => new DialogQuestions(app).ShowPage([LongQuestion, LongQuestion], 1, new DialogQuestions.Draft(), CancellationToken.None));

        AssertFits(content, controls);
        var text = controls.First(c => c.Kind == "Label");
        var lines = text.Text.Split('\n');
        Assert.All(lines, line => Assert.True(line.Length <= content.Width, $"'{line}' is wider than the content ({content.Width})"));
        string joined = string.Join(' ', lines.Select(l => l.Trim()));
        Assert.Contains(LongQuestion.Text, joined);
        Assert.Contains("Use browser testing: " + LongQuestion.Options[0].Description, joined);
        Assert.Contains("Code inspection only: " + LongQuestion.Options[1].Description, joined);
        Assert.Equal(lines.Length, text.Frame.Height);
        Assert.Single(controls, c => c.Kind == "ListView");
        Assert.Single(controls, c => c.Kind == "TextField");
    }

    [Theory]
    [InlineData(0, "ListView")]
    [InlineData(1, "TextField")]
    [InlineData(2, "")]
    public void A_form_page_shows_the_message_and_one_field_with_its_description_in_full_inside_the_dialog(int page, string control)
    {
        var fields = DialogElicitation.Fields(System.Text.Json.JsonDocument.Parse(FormSchema).RootElement);
        var (content, controls) = Layout(app => new DialogElicitation(app).ShowPage("server asks", LongMessage, fields, page, [], CancellationToken.None));

        AssertFits(content, controls);
        var text = controls.First(c => c.Kind == "Label");
        var lines = text.Text.Split('\n');
        Assert.All(lines, line => Assert.True(line.Length <= content.Width, $"'{line}' is wider than the content ({content.Width})"));
        string joined = string.Join(' ', lines.Select(l => l.Trim()));
        Assert.Contains(LongMessage, joined);
        Assert.Contains(fields[page].Title, joined);
        Assert.Contains(fields[page].Description, joined);
        Assert.DoesNotContain(fields[(page + 1) % 3].Title, joined);

        // A check box is neither a list nor a text field.
        Assert.Equal(control, controls.SingleOrDefault(c => c.Kind is "ListView" or "TextField")?.Kind ?? string.Empty);
        if (page == 1)
        {
            Assert.Equal("5", controls.Single(c => c.Kind == "TextField").Text);
        }
    }

    [Fact]
    public void The_fields_of_a_form_keep_their_order_titles_and_which_are_required()
    {
        var fields = DialogElicitation.Fields(System.Text.Json.JsonDocument.Parse(FormSchema).RootElement);

        Assert.Equal(["style", "count", "draft"], fields.Select(f => f.Name));
        Assert.Equal([true, false, false], fields.Select(f => f.Required));
        Assert.Equal(["terse", "narrative"], fields[0].Choices!.Select(c => c.Value));
        Assert.Null(fields[1].Choices);
    }

    [Fact]
    public void The_answers_are_the_labels_picked_on_each_page_and_what_was_typed()
    {
        var some = LongQuestion with { MultiSelect = true };
        var answers = DialogQuestions.Answers([LongQuestion, some, LongQuestion],
            [new() { Chosen = [1] }, new() { Chosen = [0, 2], Other = "and this" }, new() { Chosen = [0], Other = "my own" }]);

        Assert.Equal(["Code inspection only"], answers[0].Chosen);
        Assert.Null(answers[0].Other);
        Assert.Equal(["Use browser testing", "Neither"], answers[1].Chosen);
        Assert.Equal("and this", answers[1].Other);
        Assert.Equal("my own", answers[2].Other);
    }

    [Fact]
    public void The_pick_list_fits_its_dialog()
    {
        var (content, controls) = Layout(app => Dialogs.Pick(app, "Pick", "Enter opens.", ["one", "two"]));
        AssertFits(content, controls);
    }

    /// <summary>Runs <paramref name="show"/> (which opens a dialog), looks at the open dialog after it has been laid out, and closes it.</summary>
    private static (Rectangle Content, List<Seen> Controls) Layout(Action<IApplication> show)
    {
        OnlyOn.Terminal();
        using IApplication app = Application.Create();
        app.Init(null);
        Rectangle content = default;
        var controls = new List<Seen>();
        bool dialogUp = false;
        app.AddTimeout(TimeSpan.FromMilliseconds(300), () =>
        {
            if (app.TopRunnableView is Dialog dialog)
            {
                dialogUp = true;
                content = dialog.Viewport;
                foreach (var view in dialog.SubViews.Where(v => v is Label or TextField or ListView))
                {
                    controls.Add(new Seen(view.GetType().Name, view is Label l ? l.Text : view is TextField t ? t.Text : string.Empty, view.Frame));
                }

                dialog.RequestStop();
            }
            else
            {
                app.RequestStop(); // no dialog came up: the show below must not wait for ever
            }

            return false;
        });
        show(app);
        Assert.True(dialogUp, "no dialog came up");
        return (content, controls);
    }

    private static void AssertFits(Rectangle content, List<Seen> controls)
    {
        Assert.NotEmpty(controls);
        foreach (var c in controls)
        {
            Assert.True(c.Frame.Y >= 0 && c.Frame.Bottom <= content.Height && c.Frame.Right <= content.Width,
                $"{c.Kind} '{c.Text}' at {c.Frame} is outside the dialog's content area {content}: it is never drawn");
        }
        for (int i = 0; i < controls.Count; i++)
        {
            for (int j = i + 1; j < controls.Count; j++)
            {
                Assert.False(controls[i].Frame.IntersectsWith(controls[j].Frame),
                    $"{controls[i].Kind} '{controls[i].Text}' {controls[i].Frame} overlaps {controls[j].Kind} '{controls[j].Text}' {controls[j].Frame}");
            }
        }
    }

    private static (Rectangle Content, List<Seen> Controls) AddModelForm(KitsuneCode.Core.Providers.KnownModel known) =>
        Layout(app => new ProviderDialogs(app, new KitsuneCode.Core.Config.KitsunePaths(Path.GetTempPath()), new HttpClient(), _ => { }, () => { }).AskModelForm("m", known));

    private sealed record Seen(string Kind, string Text, Rectangle Frame);
}
