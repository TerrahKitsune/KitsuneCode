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

    sealed record Field(string Name, string Type, bool Required, View Control, IReadOnlyList<string>? Values);

    ElicitResult Show(string heading, string message, JsonElement schema, CancellationToken cancellationToken)
    {
        var required = schema.TryGetProperty("required", out var r) && r.ValueKind == JsonValueKind.Array
            ? r.EnumerateArray().Select(x => x.GetString()).ToHashSet() : [];
        var fields = new List<Field>();
        using var dialog = new Dialog { Title = heading, Width = Dim.Percent(80), Height = Dim.Percent(80) };
        var text = new Label { Text = message, X = 0, Y = 0, Width = Dim.Fill(), HotKeySpecifier = NoHotKey.Specifier };
        dialog.Add(text);
        int y = 2;
        if (schema.TryGetProperty("properties", out var properties) && properties.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in properties.EnumerateObject())
            {
                var p = property.Value;
                string type = p.TryGetProperty("type", out var t) ? t.GetString() ?? "string" : "string";
                string title = p.TryGetProperty("title", out var ti) ? ti.GetString() ?? property.Name : property.Name;
                bool isRequired = required.Contains(property.Name);
                dialog.Add(new Label { Text = title + (isRequired ? " *" : ""), X = 0, Y = y, HotKeySpecifier = NoHotKey.Specifier });
                if (p.TryGetProperty("description", out var d) && d.GetString() is { Length: > 0 } description)
                    dialog.Add(new Label { Text = description, X = 2, Y = ++y, HotKeySpecifier = NoHotKey.Specifier });
                y++;
                var values = Choices(p);
                View control;
                if (type == "boolean")
                {
                    control = new CheckBox { Text = title, X = 2, Y = y, Value = p.TryGetProperty("default", out var def) && def.ValueKind == JsonValueKind.True ? CheckState.Checked : CheckState.UnChecked };
                    y += 1;
                }
                else if (values is not null)
                {
                    var list = new ListView { X = 2, Y = y, Width = Dim.Fill(), Height = Math.Min(values.Count, 6), MarkMultiple = type == "array", ShowMarks = type == "array" };
                    list.SetSource(new ObservableCollection<string>(values.Select(v => v.Title)));
                    list.SelectedItem = 0;
                    control = list;
                    y += Math.Min(values.Count, 6);
                }
                else
                {
                    string initial = p.TryGetProperty("default", out var def) ? def.ToString() : "";
                    control = new TextField { Text = initial, X = 2, Y = y, Width = Dim.Fill() };
                    y += 1;
                }
                dialog.Add(control);
                fields.Add(new Field(property.Name, type, isRequired, control, values?.Select(v => v.Value).ToList()));
                y++;
            }
        }

        ElicitResult result = new() { Action = "cancel" };
        var submit = new Button { Text = "Submit", IsDefault = true };
        submit.Accepting += (_, e) =>
        {
            e.Handled = true;
            var (content, problem) = Read(fields);
            if (problem is not null)
            {
                Dialogs.Choose(app, "Check the form", problem, "OK");
                return;
            }
            result = new ElicitResult { Action = "accept", Content = content };
            dialog.RequestStop();
        };
        var decline = new Button { Text = "Decline" };
        decline.Accepting += (_, e) => { e.Handled = true; result = new ElicitResult { Action = "decline" }; dialog.RequestStop(); };
        var cancel = new Button { Text = "Cancel" };
        cancel.Accepting += (_, e) => { e.Handled = true; dialog.RequestStop(); };
        dialog.AddButton(submit);
        dialog.AddButton(decline);
        dialog.AddButton(cancel);
        // Cancelled by the run, or answered through kc answer: the dialog closes too.
        using var closeOnCancel = Dialogs.CloseWhenCancelled(app, cancellationToken, () => dialog);
        Dialogs.Run(app, dialog, [.. fields.Select(f => f.Control).OfType<TextField>()]);
        return result;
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

    static (Dictionary<string, JsonElement> Content, string? Problem) Read(List<Field> fields)
    {
        var content = new Dictionary<string, JsonElement>();
        foreach (var f in fields)
        {
            switch (f.Control)
            {
                case CheckBox box:
                    content[f.Name] = JsonSerializer.SerializeToElement(box.Value == CheckState.Checked);
                    break;
                case ListView list when f.Type == "array":
                    var marked = list.GetAllMarkedItems().Select(i => f.Values![i]).ToList();
                    if (marked.Count == 0 && f.Required) return (content, $"Pick at least one answer for {f.Name}.");
                    if (marked.Count > 0) content[f.Name] = JsonSerializer.SerializeToElement(marked);
                    break;
                case ListView list:
                    if (list.SelectedItem is { } index) content[f.Name] = JsonSerializer.SerializeToElement(f.Values![index]);
                    break;
                case TextField field:
                    string text = field.Text.Trim();
                    if (text.Length == 0)
                    {
                        if (f.Required) return (content, $"{f.Name} is required.");
                        continue;
                    }
                    if (f.Type == "integer")
                    {
                        if (!long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)) return (content, $"{f.Name} must be a whole number.");
                        content[f.Name] = JsonSerializer.SerializeToElement(n);
                    }
                    else if (f.Type == "number")
                    {
                        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var n)) return (content, $"{f.Name} must be a number.");
                        content[f.Name] = JsonSerializer.SerializeToElement(n);
                    }
                    else content[f.Name] = JsonSerializer.SerializeToElement(text);
                    break;
            }
        }
        return (content, null);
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
        // The text is wrapped here, so the dialog needs its size in cells; a screen that has not been sized yet reports none.
        var screen = app.Screen is { Width: > 0, Height: > 0 } sized ? sized.Size : new System.Drawing.Size(80, 25);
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
