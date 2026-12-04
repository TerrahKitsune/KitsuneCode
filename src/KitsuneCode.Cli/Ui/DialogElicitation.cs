using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json;
using KitsuneCode.Core.Mcp;
using ModelContextProtocol.Protocol;
using Terminal.Gui.App;
using Terminal.Gui.ViewBase;
using Terminal.Gui.Views;

namespace KitsuneCode.Cli.Ui;

/// <summary>Shows an MCP server's form as a dialog; the answer (accept with content, decline, cancel) goes back.</summary>
internal sealed class DialogElicitation(IApplication app) : IElicitationHandler
{
    /// <summary>The row of a list that picks none of its answers.</summary>
    internal const string NoChoice = "(none)";

    internal enum Step
    {
        Back,
        Next,
        Decline,
        Cancel
    }

    public ValueTask<ElicitResult> ElicitAsync(string server, ElicitRequestParams request, CancellationToken cancellationToken) =>
        new(AskAsync($"{server} asks", request.Message, JsonSerializer.SerializeToElement(request.RequestedSchema), cancellationToken));

    /// <summary>Shows a form described by a JSON schema (the elicitation subset) as a dialog and returns what was answered.</summary>
    public Task<ElicitResult> AskAsync(string heading, string message, JsonElement schema, CancellationToken cancellationToken)
    {
        var answer = new TaskCompletionSource<ElicitResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        app.Invoke(() =>
        {
            if (!answer.Task.IsCompleted)
            {
                answer.TrySetResult(Show(heading, message, schema, cancellationToken));
            }
        });
        var registration = cancellationToken.Register(() => answer.TrySetResult(new ElicitResult { Action = "cancel" }));
        _ = answer.Task.ContinueWith(_ => registration.Dispose(), TaskScheduler.Default);
        return answer.Task;
    }

    internal static List<Field> Fields(JsonElement schema)
    {
        var required = schema.TryGetProperty("required", out var r) && r.ValueKind == JsonValueKind.Array ? r.EnumerateArray().Select(x => x.GetString()).ToHashSet() : [];
        var fields = new List<Field>();
        if (!schema.TryGetProperty("properties", out var properties) || properties.ValueKind != JsonValueKind.Object)
        {
            return fields;
        }

        foreach (var property in properties.EnumerateObject())
        {
            var p = property.Value;
            fields.Add(new Field(property.Name,
                p.TryGetProperty("type", out var t) ? t.GetString() ?? "string" : "string",
                required.Contains(property.Name),
                p.TryGetProperty("title", out var ti) ? ti.GetString() ?? property.Name : property.Name,
                p.TryGetProperty("description", out var d) ? d.GetString() ?? string.Empty : string.Empty,
                Choices(p),
                p.TryGetProperty("default", out var def) ? def : null));
        }
        return fields;
    }

    /// <summary>The page's text above the control: the form's message, then the field's title and description, wrapped to <paramref name="width"/>.</summary>
    internal static List<string> PageText(string message, Field? field, int width)
    {
        List<string> lines = [.. TranscriptView.Wrap(message, width)];
        if (field is null)
        {
            return lines;
        }

        lines.Add(string.Empty);
        lines.AddRange(TranscriptView.Wrap(field.Title + (field.Required ? " *" : string.Empty), width));
        if (field.Description.Length > 0)
        {
            lines.AddRange(TranscriptView.Wrap(field.Description, width - 2).Select(line => "  " + line));
        }

        if (field is { Type: "array", Choices: not null })
        {
            lines.Add("  Space ticks an answer; several may be ticked.");
        }

        return lines;
    }

    /// <summary>The choices of an enum field: <c>oneOf</c> const/title, <c>enum</c> (+ <c>enumNames</c>), or the same under <c>items</c>.</summary>
    internal static List<(string Value, string Title)>? Choices(JsonElement p)
    {
        if (p.TryGetProperty("items", out var items))
        {
            p = items;
        }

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
            if (constants.Count > 0)
            {
                return constants;
            }
        }
        if (p.TryGetProperty("enum", out var e))
        {
            var names = p.TryGetProperty("enumNames", out var n) ? n.EnumerateArray().Select(x => x.GetString()!).ToList() : null;
            return [.. e.EnumerateArray().Select((v, i) => (v.GetString()!, names is not null && i < names.Count ? names[i] : v.GetString()!))];
        }
        return null;
    }

    /// <summary>The rows of <paramref name="choices"/> that <paramref name="value"/> names: one value, or a list of them.</summary>
    internal static List<int> PickedRows(List<(string Value, string Title)> choices, JsonElement? value)
    {
        if (value is not { } given)
        {
            return [];
        }

        List<JsonElement> values = given.ValueKind == JsonValueKind.Array ? [.. given.EnumerateArray()] : [given];
        return
        [
            .. values
                .Where(v => v.ValueKind == JsonValueKind.String)
                .Select(v => choices.FindIndex(c => c.Value == v.GetString()))
                .Where(row => row >= 0),
        ];
    }

    /// <summary>Whether a field's list starts with a row that picks nothing: a field with one answer that may be left out. Without it, such a field could not be left empty once the list is shown.</summary>
    internal static bool HasNoChoiceRow(Field field) => field is { Required: false, Type: not "array", Choices: not null };

    /// <summary>The row a one-answer list starts on: the one <paramref name="picked"/> names, else the first.</summary>
    internal static int StartRow(Field field, List<int> picked)
    {
        int offset = HasNoChoiceRow(field) ? 1 : 0;
        return picked.Count > 0 ? picked[0] + offset : 0;
    }

    /// <summary>The value of the row picked in a one-answer list; none for the row that picks nothing.</summary>
    internal static JsonElement? ChoiceAt(Field field, int? row)
    {
        int index = (row ?? -1) - (HasNoChoiceRow(field) ? 1 : 0);
        return index >= 0 && index < field.Choices!.Count ? JsonSerializer.SerializeToElement(field.Choices[index].Value) : null;
    }

    internal Step ShowPage(string heading, string message, IReadOnlyList<Field> fields, int page, Dictionary<string, JsonElement> content, CancellationToken cancellationToken)
    {
        var field = page < fields.Count ? fields[page] : null;
        var screen = Dialogs.ScreenSize(app);
        int width = Math.Max(40, screen.Width * 85 / 100);
        var text = PageText(message, field, width - 6);
        var (control, controlRows) = field is null ? (null, 0) : Control(field, content.TryGetValue(field.Name, out var answered) ? answered : null);

        // The control stays in view: a text taller than what is left above it scrolls.
        int textRows = Math.Min(text.Count, Math.Max(1, screen.Height - Dialogs.ChromeRows - controlRows - 2));
        int controlRow = textRows + 1;
        using var dialog = new Dialog
        {
            Title = fields.Count > 1 ? $"{heading} ({page + 1} of {fields.Count})" : heading,
            Width = width, Height = Math.Min(controlRow + controlRows + 1 + Dialogs.ChromeRows, screen.Height),
        };
        Dialogs.AddPageText(dialog, text, textRows, control);
        if (control is not null)
        {
            control.Y = controlRow;
            dialog.Add(control);
            if (control is TextField typed)
            {
                Dialogs.Bracket(dialog, typed);
            }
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
                if (problem is null && value is { } answer)
                {
                    content[field.Name] = answer;
                }
                else
                {
                    content.Remove(field.Name);
                }
            }
            step = to;
            dialog.RequestStop();
        }
        if (page > 0)
        {
            var back = new Button { Text = "Back" };
            back.Accepting += (_, e) =>
            {
                e.Handled = true;
                Leave(Step.Back);
            };
            dialog.AddButton(back);
        }
        var next = new Button { Text = page >= fields.Count - 1 ? "Submit" : "Next", IsDefault = true };
        next.Accepting += (_, e) =>
        {
            e.Handled = true;
            Leave(Step.Next);
        };
        var decline = new Button { Text = "Decline" };
        decline.Accepting += (_, e) =>
        {
            e.Handled = true;
            step = Step.Decline;
            dialog.RequestStop();
        };
        var cancel = new Button { Text = "Cancel" };
        cancel.Accepting += (_, e) =>
        {
            e.Handled = true;
            dialog.RequestStop();
        };

        // Enter presses the button that was added last, whatever IsDefault says, so the one that goes on comes last.
        dialog.AddButton(decline);
        dialog.AddButton(cancel);
        dialog.AddButton(next);

        // Cancelled by the run, or answered through kc answer: the dialog closes too.
        using var closeOnCancel = Dialogs.CloseWhenCancelled(app, cancellationToken, () => dialog);
        TextField[] pasteInto = control is TextField field1 ? [field1] : [];
        Dialogs.Run(app, dialog, control, pasteInto);
        return cancellationToken.IsCancellationRequested ? Step.Cancel : step;
    }

    /// <summary>The control for a field and the rows it takes, showing <paramref name="answered"/> (what an earlier visit to the page left) or else the field's default.</summary>
    private static (View Control, int Rows) Control(Field field, JsonElement? answered)
    {
        if (field.Type == "boolean")
        {
            bool ticked = (answered ?? field.Default) is { ValueKind: JsonValueKind.True };
            return (new CheckBox { Text = field.Title, X = 2, Value = ticked ? CheckState.Checked : CheckState.UnChecked }, 1);
        }
        if (field.Choices is { } choices)
        {
            bool multiple = field.Type == "array";
            var titles = choices.Select(c => c.Title);
            if (HasNoChoiceRow(field))
            {
                titles = titles.Prepend(NoChoice);
            }

            int rows = Math.Min(titles.Count(), 8);
            var list = new ListView { X = 2, Width = Dim.Fill(), Height = rows, MarkMultiple = multiple, ShowMarks = multiple };
            list.SetSource(new ObservableCollection<string>(titles));
            var indexes = PickedRows(choices, answered ?? field.Default);
            if (multiple)
            {
                foreach (int index in indexes)
                {
                    list.Source?.SetMark(index, true);
                }
            }

            list.SelectedItem = multiple ? 0 : StartRow(field, indexes);
            return (list, rows);
        }
        return (new TextField { Text = (answered ?? field.Default)?.ToString() ?? string.Empty, X = 1, Width = Dim.Fill(1) }, 1);
    }

    /// <summary>What a field's control holds: the value (none for a field left empty), or what is wrong with it.</summary>
    private static (JsonElement? Value, string? Problem) Read(Field field, View control)
    {
        switch (control)
        {
            case CheckBox box:
                return (JsonSerializer.SerializeToElement(box.Value == CheckState.Checked), null);
            case ListView list when field.Type == "array":
                var marked = list.GetAllMarkedItems().Select(i => field.Choices![i].Value).ToList();
                if (marked.Count == 0)
                {
                    return (null, field.Required ? $"Pick at least one answer for {field.Name}." : null);
                }

                return (JsonSerializer.SerializeToElement(marked), null);
            case ListView list:
                return (ChoiceAt(field, list.SelectedItem), null);
            case TextField typed:
                string text = typed.Text.Trim();
                if (text.Length == 0)
                {
                    return (null, field.Required ? $"{field.Name} is required." : null);
                }

                if (field.Type == "integer")
                {
                    return long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var whole) ? (JsonSerializer.SerializeToElement(whole), null) : (null, $"{field.Name} must be a whole number.");
                }

                if (field.Type == "number")
                {
                    return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ? (JsonSerializer.SerializeToElement(number), null) : (null, $"{field.Name} must be a number.");
                }

                return (JsonSerializer.SerializeToElement(text), null);
            default:
                return (null, null);
        }
    }

    /// <summary>One page per field, so each field's description is written out in full. Back keeps what was answered.</summary>
    private ElicitResult Show(string heading, string message, JsonElement schema, CancellationToken cancellationToken)
    {
        var fields = Fields(schema);
        var content = new Dictionary<string, JsonElement>();

        // A form without fields still shows its message, to be answered with Submit, Decline or Cancel.
        int pages = Math.Max(1, fields.Count);
        for (int page = 0; page < pages;)
        {
            switch (ShowPage(heading, message, fields, page, content, cancellationToken))
            {
                case Step.Back:
                    page--;
                    break;
                case Step.Next:
                    page++;
                    break;
                case Step.Decline: return new ElicitResult { Action = "decline" };
                default: return new ElicitResult { Action = "cancel" };
            }
        }
        return new ElicitResult { Action = "accept", Content = content };
    }

    internal sealed record Field(string Name, string Type, bool Required, string Title, string Description, List<(string Value, string Title)>? Choices, JsonElement? Default);
}
