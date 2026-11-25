using System.Drawing;
using KitsuneCode.Cli.Ui;
using Terminal.Gui.App;
using Terminal.Gui.Views;

namespace KitsuneCode.Tests.Ui;

/// <summary>
/// Where the dialogs put their controls when they are really laid out (120 x 30): every control must lie inside the dialog's content area,
/// which the border, buttons and shadow take rows from, and no two may overlap. A text field outside it is never drawn.
/// </summary>
public class DialogLayoutTests
{
    sealed record Seen(string Kind, string Text, Rectangle Frame);

    /// <summary>Runs <paramref name="show"/> (which opens a dialog), looks at the open dialog after it has been laid out, and closes it.</summary>
    static (Rectangle Content, List<Seen> Controls) Layout(Action<IApplication> show)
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
                    controls.Add(new Seen(view.GetType().Name, view is Label l ? l.Text : view is TextField t ? t.Text : "", view.Frame));
                dialog.RequestStop();
            }
            else app.RequestStop(); // no dialog came up: the show below must not wait for ever
            return false;
        });
        show(app);
        Assert.True(dialogUp, "no dialog came up");
        return (content, controls);
    }

    static void AssertFits(Rectangle content, List<Seen> controls)
    {
        Assert.NotEmpty(controls);
        foreach (var c in controls)
        {
            Assert.True(c.Frame.Y >= 0 && c.Frame.Bottom <= content.Height && c.Frame.Right <= content.Width,
                $"{c.Kind} '{c.Text}' at {c.Frame} is outside the dialog's content area {content}: it is never drawn");
        }
        for (int i = 0; i < controls.Count; i++)
            for (int j = i + 1; j < controls.Count; j++)
                Assert.False(controls[i].Frame.IntersectsWith(controls[j].Frame),
                    $"{controls[i].Kind} '{controls[i].Text}' {controls[i].Frame} overlaps {controls[j].Kind} '{controls[j].Text}' {controls[j].Frame}");
    }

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
        string text = "";
        app.AddTimeout(TimeSpan.FromMilliseconds(500), () =>
        {
            if (app.TopRunnableView is Dialog dialog && dialog.SubViews.OfType<TextField>().SingleOrDefault() is { } field)
            {
                focused = field.HasFocus;
                handled = Dialogs.HandlePaste("/pasted/example.txt");
                text = field.Text;
            }
            else app.RequestStop();
            (app.TopRunnableView as Dialog)?.RequestStop();
            return false;
        });

        string? answer = Dialogs.Ask(app, "Import providers", "File path:", "ab");

        Assert.True(focused, "the text field has the focus when the dialog is up");
        Assert.True(handled);
        Assert.Equal("ab/pasted/example.txt", text);
        Assert.False((Dialogs.OpenDialogs.Count > 0));
        Assert.Null(answer); // closed by the test, not answered
    }
    [Fact]
    public void The_wait_dialog_shows_its_message()
    {
        var (content, controls) = Layout(app => Dialogs.Wait<int>(app, "Wait", "Listing models… (Esc cancels)", async ct => { await Task.Delay(System.Threading.Timeout.Infinite, ct); return 0; }));
        AssertFits(content, controls);
        Assert.Contains(controls, c => c.Text.StartsWith("Listing models"));
    }

    [Fact]
    public void The_add_model_form_has_all_five_fields_inside_the_content_with_their_error_labels()
    {
        var (content, controls) = Layout(app => new ProviderDialogs(app, new KitsuneCode.Core.Config.KitsunePaths(Path.GetTempPath()), new HttpClient(), _ => { }, () => { })
            .AskModelForm("m", new KitsuneCode.Core.Providers.LoadedModelInfo("x", true, 229376)));

        AssertFits(content, controls);
        Assert.Equal(5, controls.Count(c => c.Kind == "TextField"));
        Assert.Contains(controls, c => c.Text.Contains("detected: 229376 per slot"));
    }

    [Fact]
    public void The_add_model_form_is_filled_in_with_what_the_providers_list_says()
    {
        var (content, controls) = Layout(app => new ProviderDialogs(app, new KitsuneCode.Core.Config.KitsunePaths(Path.GetTempPath()), new HttpClient(), _ => { }, () => { })
            .AskModelForm("m", null, new KitsuneCode.Core.Providers.ListedModel(1048576, 393216, true, ["low", "high", "max"], "high")));

        AssertFits(content, controls);
        Assert.Equal(["1048576", "393216", "yes", "low,high,max", "high"], controls.Where(c => c.Kind == "TextField").Select(c => c.Text));
        Assert.Contains(controls, c => c.Text.StartsWith("Filled in from the provider's list"));
    }

    [Fact]
    public void The_pick_list_fits_its_dialog()
    {
        var (content, controls) = Layout(app => Dialogs.Pick(app, "Pick", "Enter opens.", ["one", "two"]));
        AssertFits(content, controls);
    }
}
