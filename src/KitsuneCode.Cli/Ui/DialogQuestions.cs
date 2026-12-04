using System.Collections.ObjectModel;
using KitsuneCode.Core.Tools.BuiltIn;
using Terminal.Gui.App;
using Terminal.Gui.ViewBase;
using Terminal.Gui.Views;

namespace KitsuneCode.Cli.Ui;

/// <summary>
/// The <c>question</c> tool's dialog: one page per question, with the question and what each choice means written out in full.
/// Enter goes on to the next page and submits on the last; Esc on any page declines them all.
/// </summary>
internal sealed class DialogQuestions(IApplication app) : IQuestionAsker
{
    internal enum Step
    {
        Back,
        Next,
        Declined
    }

    public Task<IReadOnlyList<QuestionAnswer>?> AskAsync(IReadOnlyList<Question> questions, CancellationToken cancellationToken)
    {
        var answer = new TaskCompletionSource<IReadOnlyList<QuestionAnswer>?>(TaskCreationOptions.RunContinuationsAsynchronously);
        app.Invoke(() =>
        {
            if (!answer.Task.IsCompleted)
            {
                answer.TrySetResult(Show(questions, cancellationToken));
            }
        });
        var registration = cancellationToken.Register(() => answer.TrySetResult(null));
        _ = answer.Task.ContinueWith(_ => registration.Dispose(), TaskScheduler.Default);
        return answer.Task;
    }

    internal static IReadOnlyList<QuestionAnswer> Answers(IReadOnlyList<Question> questions, IReadOnlyList<Draft> drafts) =>
        [.. questions.Select((q, i) => new QuestionAnswer([.. drafts[i].Chosen.Select(c => q.Options[c].Label)], drafts[i].Other.Length > 0 ? drafts[i].Other : null))];

    /// <summary>The page's text above the choices: the question, then each choice that has an explanation, wrapped to <paramref name="width"/>.</summary>
    internal static List<string> PageText(Question question, int width)
    {
        List<string> lines = [.. TranscriptView.Wrap(question.Text, width)];
        foreach (var option in question.Options.Where(o => o.Description.Length > 0))
        {
            lines.Add(string.Empty);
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
        string keys = last ? "Enter submits · Esc declines" : "Enter goes to the next question · Esc declines them all";
        string hint = (question.MultiSelect ? "Space ticks an answer; several may be ticked" : "Pick one") + " · " + keys;
        string otherHint = question.MultiSelect ? "Or add an answer of your own:" : "Or type your own answer instead:";

        // The hint, the choices and the field of one's own stay in view: a text taller than what is left above them scrolls.
        int rowsBelowText = question.Options.Count + 6;
        int textRows = Math.Min(text.Count, Math.Max(1, screen.Height - Dialogs.ChromeRows - rowsBelowText));
        int listRow = textRows + 3;
        int otherRow = listRow + question.Options.Count + 1;
        using var dialog = new Dialog
        {
            Title = questions.Count > 1 ? $"{question.Header} ({page + 1} of {questions.Count})" : question.Header,
            Width = width, Height = Math.Min(otherRow + 2 + Dialogs.ChromeRows, screen.Height),
        };
        var list = new ListView { X = 2, Y = listRow, Width = Dim.Fill(), Height = question.Options.Count, MarkMultiple = question.MultiSelect, ShowMarks = question.MultiSelect };
        list.SetSource(new ObservableCollection<string>(question.Options.Select(o => o.Label)));
        if (question.MultiSelect)
        {
            foreach (int chosen in draft.Chosen)
            {
                list.Source?.SetMark(chosen, true);
            }
        }

        list.SelectedItem = question.MultiSelect ? 0 : draft.Chosen.FirstOrDefault();
        var other = new TextField { Text = draft.Other, X = 1, Y = otherRow + 1, Width = Dim.Fill(1) };
        Dialogs.AddPageText(dialog, text, textRows, list, other);
        dialog.Add(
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
            back.Accepting += (_, e) =>
            {
                e.Handled = true;
                Leave(Step.Back);
            };
            dialog.AddButton(back);
        }
        var next = new Button { Text = last ? "Submit" : "Next", IsDefault = true };
        next.Accepting += (_, e) =>
        {
            e.Handled = true;
            Leave(Step.Next);
        };
        dialog.AddButton(next);

        // Cancelled by the run, or answered through kc answer: the dialog closes too.
        using var closeOnCancel = Dialogs.CloseWhenCancelled(app, cancellationToken, () => dialog);
        Dialogs.Run(app, dialog, list, [other]);
        return cancellationToken.IsCancellationRequested ? Step.Declined : step;
    }

    private IReadOnlyList<QuestionAnswer>? Show(IReadOnlyList<Question> questions, CancellationToken cancellationToken)
    {
        var drafts = questions.Select(_ => new Draft()).ToList();
        for (int page = 0; page < questions.Count;)
        {
            var step = ShowPage(questions, page, drafts[page], cancellationToken);
            if (step == Step.Declined)
            {
                return null;
            }

            page += step == Step.Next ? 1 : -1;
        }
        return Answers(questions, drafts);
    }

    /// <summary>What has been answered on a page so far, kept while the user moves between pages.</summary>
    internal sealed class Draft
    {
        public List<int> Chosen { get; set; } = [];
        public string Other { get; set; } = string.Empty;
    }
}
