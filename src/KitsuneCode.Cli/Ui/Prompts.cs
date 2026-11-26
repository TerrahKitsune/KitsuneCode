using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json;
using KitsuneCode.Core.Mcp;
using KitsuneCode.Core.Tools;
using KitsuneCode.Core.Tools.BuiltIn;
using ModelContextProtocol.Protocol;
using Terminal.Gui.App;
using Terminal.Gui.ViewBase;
using Terminal.Gui.Views;

namespace KitsuneCode.Cli.Ui;

/// <summary>Asks the user about an <c>ask</c> tool call: Allow once, Always allow (this session), Deny.</summary>
sealed class DialogPermissionPrompt(IApplication app) : IPermissionPrompt
{
    public Task<PermissionAnswer> AskAsync(PermissionRequest request, CancellationToken cancellationToken)
    {
        var answer = new TaskCompletionSource<PermissionAnswer>(TaskCreationOptions.RunContinuationsAsynchronously);
        var registration = cancellationToken.Register(() => answer.TrySetResult(PermissionAnswer.Deny));
        _ = answer.Task.ContinueWith(_ => registration.Dispose(), TaskScheduler.Default);
        app.Invoke(() =>
        {
            if (answer.Task.IsCompleted) return;
            string input = PermissionText.Describe(request.Tool, request.Input, Directory.GetCurrentDirectory());
            input = PermissionText.Fit(input);
            // Cancelled by the run, or answered through kc answer: the dialog closes too.
            using var closeOnCancel = Dialogs.CloseWhenCancelled(app, cancellationToken, () => app.TopRunnableView as Dialog);
            if (request.RepeatedCalls is { } times)
            {
                int? repeat = Dialogs.Choose(app, "Repeated call", $"The model has made the same {request.Tool} call {times} times and was told to stop.\n\n{input}", "Allow", "Refuse");
                answer.TrySetResult(repeat == 0 ? PermissionAnswer.AllowOnce : PermissionAnswer.Deny);
                return;
            }
            if (request.Remembers is not { } r)
            {
                int? once = Dialogs.Choose(app, "Permission", $"The agent wants to run {request.Reason}.\n\n{input}", "Allow once", "Deny");
                answer.TrySetResult(once == 0 ? PermissionAnswer.AllowOnce : PermissionAnswer.Deny);
                return;
            }
            int? choice = Dialogs.Choose(app, "Permission", $"The agent wants to run {request.Reason}.\n\n{input}\n\n\"Always allow\" remembers {r} for this session.", "Allow once", "Always allow", "Deny");
            answer.TrySetResult(choice switch { 0 => PermissionAnswer.AllowOnce, 1 => PermissionAnswer.AlwaysAllow, _ => PermissionAnswer.Deny });
        });
        return answer.Task;
    }
}

/// <summary>Shows an MCP server's form as a dialog; the answer (accept with content, decline, cancel) goes back.</summary>
sealed class DialogElicitation(IApplication app) : IElicitationHandler
{
    public ValueTask<ElicitResult> ElicitAsync(string server, ElicitRequestParams request, CancellationToken cancellationToken) =>
        new(AskAsync($"{server} asks", request.Message, JsonSerializer.SerializeToElement(request.RequestedSchema), cancellationToken));

    /// <summary>Shows a form described by a JSON schema (the elicitation subset) as a dialog and returns what was answered.</summary>
    public Task<ElicitResult> AskAsync(string heading, string message, JsonElement schema, CancellationToken cancellationToken)
    {
        var answer = new TaskCompletionSource<ElicitResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        app.Invoke(() => { if (!answer.Task.IsCompleted) answer.TrySetResult(Show(heading, message, schema, cancellationToken)); });
        var registration = cancellationToken.Register(() => answer.TrySetResult(new ElicitResult { Action = "cancel" }));
        _ = answer.Task.ContinueWith(_ => registration.Dispose(), TaskScheduler.Default);
        return answer.Task;
    }

    internal sealed record Field(string Name, string Type, bool Required, string Title, string Description, List<(string Value, string Title)>? Choices, JsonElement? Default);

    internal enum Step { Back, Next, Decline, Cancel }

    /// <summary>One page per field, so each field's description is written out in full. Back keeps what was answered.</summary>
    ElicitResult Show(string heading, string message, JsonElement schema, CancellationToken cancellationToken)
    {
        var fields = Fields(schema);
        var content = new Dictionary<string, JsonElement>();
        // A form without fields still shows its message, to be answered with Submit, Decline or Cancel.
        int pages = Math.Max(1, fields.Count);
        for (int page = 0; page < pages;)
        {
            switch (ShowPage(heading, message, fields, page, content, cancellationToken))
            {
                case Step.Back: page--; break;
                case Step.Next: page++; break;
                case Step.Decline: return new ElicitResult { Action = "decline" };
                default: return new ElicitResult { Action = "cancel" };
            }
        }
        return new ElicitResult { Action = "accept", Content = content };
    }

    internal static List<Field> Fields(JsonElement schema)
    {
        var required = schema.TryGetProperty("required", out var r) && r.ValueKind == JsonValueKind.Array
            ? r.EnumerateArray().Select(x => x.GetString()).ToHashSet() : [];
        var fields = new List<Field>();
        if (!schema.TryGetProperty("properties", out var properties) || properties.ValueKind != JsonValueKind.Object) return fields;
        foreach (var property in properties.EnumerateObject())
        {
            var p = property.Value;
            fields.Add(new Field(property.Name,
                p.TryGetProperty("type", out var t) ? t.GetString() ?? "string" : "string",
                required.Contains(property.Name),
                p.TryGetProperty("title", out var ti) ? ti.GetString() ?? property.Name : property.Name,
                p.TryGetProperty("description", out var d) ? d.GetString() ?? "" : "",
                Choices(p),
                p.TryGetProperty("default", out var def) ? def : null));
        }
        return fields;
    }

    /// <summary>The page's text above the control: the form's message, then the field's title and description, wrapped to <paramref name="width"/>.</summary>
    internal static List<string> PageText(string message, Field? field, int width)
    {
        List<string> lines = [.. TranscriptView.Wrap(message, width)];
        if (field is null) return lines;
        lines.Add("");
        lines.AddRange(TranscriptView.Wrap(field.Title + (field.Required ? " *" : ""), width));
        if (field.Description.Length > 0) lines.AddRange(TranscriptView.Wrap(field.Description, width - 2).Select(line => "  " + line));
        if (field is { Type: "array", Choices: not null }) lines.Add("  Space ticks an answer; several may be ticked.");
        return lines;
    }

    internal Step ShowPage(string heading, string message, IReadOnlyList<Field> fields, int page, Dictionary<string, JsonElement> content, CancellationToken cancellationToken)
    {
        var field = page < fields.Count ? fields[page] : null;
        var screen = Dialogs.ScreenSize(app);
        int width = Math.Max(40, screen.Width * 85 / 100);
        var text = PageText(message, field, width - 6);
        var (control, controlRows) = field is null ? (null, 0) : Control(field, content.TryGetValue(field.Name, out var answered) ? answered : null);

        int controlRow = text.Count + 1;
        using var dialog = new Dialog
        {
            Title = fields.Count > 1 ? $"{heading} ({page + 1} of {fields.Count})" : heading,
            Width = width, Height = Math.Min(controlRow + controlRows + 1 + Dialogs.ChromeRows, screen.Height),
        };
        dialog.Add(new Label { Text = string.Join('\n', text), X = 0, Y = 0, Width = Dim.Fill(), Height = text.Count, HotKeySpecifier = NoHotKey.Specifier });
        if (control is not null)
        {
            control.Y = controlRow;
            dialog.Add(control);
            if (control is TextField typed) Dialogs.Bracket(dialog, typed);
        }

        var step = Step.Cancel;
        // Going back keeps a valid answer and drops one that is not; going on needs a valid one.
        void Leave(Step to)
        {
            if (field is not null && control is not null)
            {
                var (value, problem) = Read(field, control);
                if (problem is not null && to == Step.Next)
                {
                    Dialogs.Choose(app, "Check the form", problem, "OK");
                    return;
                }
                if (problem is null && value is { } answer) content[field.Name] = answer;
                else content.Remove(field.Name);
            }
            step = to;
            dialog.RequestStop();
        }
        if (page > 0)
        {
            var back = new Button { Text = "Back" };
            back.Accepting += (_, e) => { e.Handled = true; Leave(Step.Back); };
            dialog.AddButton(back);
        }
        var next = new Button { Text = page >= fields.Count - 1 ? "Submit" : "Next", IsDefault = true };
        next.Accepting += (_, e) => { e.Handled = true; Leave(Step.Next); };
        var decline = new Button { Text = "Decline" };
        decline.Accepting += (_, e) => { e.Handled = true; step = Step.Decline; dialog.RequestStop(); };
        var cancel = new Button { Text = "Cancel" };
        cancel.Accepting += (_, e) => { e.Handled = true; dialog.RequestStop(); };
        dialog.AddButton(next);
        dialog.AddButton(decline);
        dialog.AddButton(cancel);

        // Cancelled by the run, or answered through kc answer: the dialog closes too.
        using var closeOnCancel = Dialogs.CloseWhenCancelled(app, cancellationToken, () => dialog);
        TextField[] pasteInto = control is TextField field1 ? [field1] : [];
        Dialogs.Run(app, dialog, control, pasteInto);
        return cancellationToken.IsCancellationRequested ? Step.Cancel : step;
    }

    /// <summary>The control for a field and the rows it takes, showing <paramref name="answered"/> (what an earlier visit to the page left) or else the field's default.</summary>
    static (View Control, int Rows) Control(Field field, JsonElement? answered)
    {
        if (field.Type == "boolean")
        {
            bool ticked = (answered ?? field.Default) is { ValueKind: JsonValueKind.True };
            return (new CheckBox { Text = field.Title, X = 2, Value = ticked ? CheckState.Checked : CheckState.UnChecked }, 1);
        }
        if (field.Choices is { } choices)
        {
            bool multiple = field.Type == "array";
            int rows = Math.Min(choices.Count, 8);
            var list = new ListView { X = 2, Width = Dim.Fill(), Height = rows, MarkMultiple = multiple, ShowMarks = multiple };
            list.SetSource(new ObservableCollection<string>(choices.Select(c => c.Title)));
            List<string?> picked = answered is not { } a ? [] : a.ValueKind == JsonValueKind.Array ? [.. a.EnumerateArray().Select(v => v.GetString())] : [a.GetString()];
            var indexes = picked.Select(value => choices.FindIndex(c => c.Value == value)).Where(i => i >= 0).ToList();
            if (multiple) foreach (int index in indexes) list.Source?.SetMark(index, true);
            list.SelectedItem = multiple ? 0 : indexes.FirstOrDefault();
            return (list, rows);
        }
        return (new TextField { Text = (answered ?? field.Default)?.ToString() ?? "", X = 1, Width = Dim.Fill(1) }, 1);
    }

    /// <summary>The choices of an enum field: <c>oneOf</c> const/title, <c>enum</c> (+ <c>enumNames</c>), or the same under <c>items</c>.</summary>
    internal static List<(string Value, string Title)>? Choices(JsonElement p)
    {
        if (p.TryGetProperty("items", out var items)) p = items;
        if (p.TryGetProperty("oneOf", out var oneOf) || p.TryGetProperty("anyOf", out oneOf))
        {
            // anyOf also holds type alternatives (pydantic's Optional is [{type: string}, {type: null}]): only entries with a const are choices.
            var constants = oneOf.EnumerateArray()
                .Where(o => o.ValueKind == JsonValueKind.Object && o.TryGetProperty("const", out var c) && c.ValueKind == JsonValueKind.String)
                .Select(o =>
                {
                    string value = o.GetProperty("const").GetString()!;
                    return (value, o.TryGetProperty("title", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString()! : value);
                }).ToList();
            if (constants.Count > 0) return constants;
        }
        if (p.TryGetProperty("enum", out var e))
        {
            var names = p.TryGetProperty("enumNames", out var n) ? n.EnumerateArray().Select(x => x.GetString()!).ToList() : null;
            return [.. e.EnumerateArray().Select((v, i) => (v.GetString()!, names is not null && i < names.Count ? names[i] : v.GetString()!))];
        }
        return null;
    }

    /// <summary>What a field's control holds: the value (none for a field left empty), or what is wrong with it.</summary>
    static (JsonElement? Value, string? Problem) Read(Field field, View control)
    {
        switch (control)
        {
            case CheckBox box:
                return (JsonSerializer.SerializeToElement(box.Value == CheckState.Checked), null);
            case ListView list when field.Type == "array":
                var marked = list.GetAllMarkedItems().Select(i => field.Choices![i].Value).ToList();
                if (marked.Count == 0) return (null, field.Required ? $"Pick at least one answer for {field.Name}." : null);
                return (JsonSerializer.SerializeToElement(marked), null);
            case ListView list:
                return (list.SelectedItem is { } index ? JsonSerializer.SerializeToElement(field.Choices![index].Value) : null, null);
            case TextField typed:
                string text = typed.Text.Trim();
                if (text.Length == 0) return (null, field.Required ? $"{field.Name} is required." : null);
                if (field.Type == "integer")
                    return long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var whole)
                        ? (JsonSerializer.SerializeToElement(whole), null) : (null, $"{field.Name} must be a whole number.");
                if (field.Type == "number")
                    return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
                        ? (JsonSerializer.SerializeToElement(number), null) : (null, $"{field.Name} must be a number.");
                return (JsonSerializer.SerializeToElement(text), null);
            default:
                return (null, null);
        }
    }
}

/// <summary>
/// The <c>question</c> tool's dialog: one page per question, with the question and what each choice means written out in full.
/// Esc or Decline on any page declines them all.
/// </summary>
sealed class DialogQuestions(IApplication app) : IQuestionAsker
{
    internal enum Step { Back, Next, Declined }

    /// <summary>What has been answered on a page so far, kept while the user moves between pages.</summary>
    internal sealed class Draft
    {
        public List<int> Chosen { get; set; } = [];
        public string Other { get; set; } = "";
    }

    public Task<IReadOnlyList<QuestionAnswer>?> AskAsync(IReadOnlyList<Question> questions, CancellationToken cancellationToken)
    {
        var answer = new TaskCompletionSource<IReadOnlyList<QuestionAnswer>?>(TaskCreationOptions.RunContinuationsAsynchronously);
        app.Invoke(() => { if (!answer.Task.IsCompleted) answer.TrySetResult(Show(questions, cancellationToken)); });
        var registration = cancellationToken.Register(() => answer.TrySetResult(null));
        _ = answer.Task.ContinueWith(_ => registration.Dispose(), TaskScheduler.Default);
        return answer.Task;
    }

    IReadOnlyList<QuestionAnswer>? Show(IReadOnlyList<Question> questions, CancellationToken cancellationToken)
    {
        var drafts = questions.Select(_ => new Draft()).ToList();
        for (int page = 0; page < questions.Count;)
        {
            var step = ShowPage(questions, page, drafts[page], cancellationToken);
            if (step == Step.Declined) return null;
            page += step == Step.Next ? 1 : -1;
        }
        return Answers(questions, drafts);
    }

    internal static IReadOnlyList<QuestionAnswer> Answers(IReadOnlyList<Question> questions, IReadOnlyList<Draft> drafts) =>
        [.. questions.Select((q, i) => new QuestionAnswer([.. drafts[i].Chosen.Select(c => q.Options[c].Label)], drafts[i].Other.Length > 0 ? drafts[i].Other : null))];

    /// <summary>The page's text above the choices: the question, then each choice that has an explanation, wrapped to <paramref name="width"/>.</summary>
    internal static List<string> PageText(Question question, int width)
    {
        List<string> lines = [.. TranscriptView.Wrap(question.Text, width)];
        foreach (var option in question.Options.Where(o => o.Description.Length > 0))
        {
            lines.Add("");
            var wrapped = TranscriptView.Wrap($"{option.Label}: {option.Description}", width - 4).ToList();
            lines.AddRange(wrapped.Select((line, i) => (i == 0 ? "  " : "    ") + line));
        }
        return lines;
    }

    internal Step ShowPage(IReadOnlyList<Question> questions, int page, Draft draft, CancellationToken cancellationToken)
    {
        var question = questions[page];
        bool last = page == questions.Count - 1;
        var screen = Dialogs.ScreenSize(app);
        int width = Math.Max(40, screen.Width * 85 / 100);
        var text = PageText(question, width - 6);
        string hint = question.MultiSelect ? "Space ticks an answer; several may be ticked." : "Pick one:";
        string otherHint = question.MultiSelect ? "Or add an answer of your own:" : "Or type your own answer instead:";

        int listRow = text.Count + 3, otherRow = listRow + question.Options.Count + 1;
        using var dialog = new Dialog
        {
            Title = questions.Count > 1 ? $"{question.Header} ({page + 1} of {questions.Count})" : question.Header,
            Width = width, Height = Math.Min(otherRow + 2 + Dialogs.ChromeRows, screen.Height),
        };
        var list = new ListView { X = 2, Y = listRow, Width = Dim.Fill(), Height = question.Options.Count, MarkMultiple = question.MultiSelect, ShowMarks = question.MultiSelect };
        list.SetSource(new ObservableCollection<string>(question.Options.Select(o => o.Label)));
        if (question.MultiSelect) foreach (int chosen in draft.Chosen) list.Source?.SetMark(chosen, true);
        list.SelectedItem = question.MultiSelect ? 0 : draft.Chosen.FirstOrDefault();
        var other = new TextField { Text = draft.Other, X = 1, Y = otherRow + 1, Width = Dim.Fill(1) };
        dialog.Add(
            new Label { Text = string.Join('\n', text), X = 0, Y = 0, Width = Dim.Fill(), Height = text.Count, HotKeySpecifier = NoHotKey.Specifier },
            new Label { Text = hint, X = 0, Y = listRow - 1, Width = Dim.Fill(), HotKeySpecifier = NoHotKey.Specifier },
            list,
            new Label { Text = otherHint, X = 0, Y = otherRow, Width = Dim.Fill(), HotKeySpecifier = NoHotKey.Specifier },
            other);
        Dialogs.Bracket(dialog, other);

        var step = Step.Declined;
        void Leave(Step to)
        {
            draft.Chosen = question.MultiSelect ? [.. list.GetAllMarkedItems()] : [list.SelectedItem ?? 0];
            draft.Other = other.Text.Trim();
            step = to;
            dialog.RequestStop();
        }
        if (page > 0)
        {
            var back = new Button { Text = "Back" };
            back.Accepting += (_, e) => { e.Handled = true; Leave(Step.Back); };
            dialog.AddButton(back);
        }
        var next = new Button { Text = last ? "Submit" : "Next", IsDefault = true };
        next.Accepting += (_, e) => { e.Handled = true; Leave(Step.Next); };
        var decline = new Button { Text = "Decline" };
        decline.Accepting += (_, e) => { e.Handled = true; dialog.RequestStop(); };
        dialog.AddButton(next);
        dialog.AddButton(decline);

        // Cancelled by the run, or answered through kc answer: the dialog closes too.
        using var closeOnCancel = Dialogs.CloseWhenCancelled(app, cancellationToken, () => dialog);
        Dialogs.Run(app, dialog, list, [other]);
        return cancellationToken.IsCancellationRequested ? Step.Declined : step;
    }
}
