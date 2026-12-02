// Tool name and description follow opencode's question tool (MIT, https://github.com/anomalyco/opencode); the shape
// of the arguments is Claude Code's AskUserQuestion.
using System.Text.Json;

namespace KitsuneCode.Core.Tools.BuiltIn;

/// <summary>Puts questions in front of the user. A null result means the user declined to answer.</summary>
public interface IQuestionAsker
{
    Task<IReadOnlyList<QuestionAnswer>?> AskAsync(IReadOnlyList<Question> questions, CancellationToken cancellationToken);
}

/// <summary>
/// <c>question</c>: asks the user multiple-choice questions. Only offered where someone can answer (the full-screen
/// view), so it is created only when an <see cref="IQuestionAsker"/> exists.
/// </summary>
public sealed class QuestionTool(IQuestionAsker asker) : ITool
{
    public const string Declined = "The user declined to answer.";

    public const string ToolName = "question";

    public string Name => ToolName;

    public string Description => """
        Use this tool when you need to ask the user questions during execution. This allows you to:
        1. Gather user preferences or requirements
        2. Clarify ambiguous instructions
        3. Get decisions on implementation choices as you work
        4. Offer choices to the user about what direction to take.

        This is the same tool that Claude Code skills and instructions call `AskUserQuestion`: when a skill tells you to use AskUserQuestion, use this tool.

        Usage notes:
        - Ask 1 to 4 questions per call; each has a short `header` label, 2 to 4 `options` (a `label` and a `description` each) and `multiSelect`.
        - The user can always type their own answer: an "Other" choice is added automatically, so don't include "Other" or a catch-all option.
        - Set `multiSelect: true` to let the user pick more than one option.
        - If you recommend a specific option, make it the first option in the list and add "(Recommended)" at the end of its label.
        - The answers come back as text, one line per question. If the user declines to answer, you are told so; don't ask again, carry on with a sensible default and say which.
        """;

    public JsonElement Parameters { get; } = ToolArgs.Schema("""
        {
          "type": "object",
          "properties": {
            "questions": {
              "type": "array",
              "description": "Questions to ask the user (1-4)",
              "minItems": 1,
              "maxItems": 4,
              "items": {
                "type": "object",
                "properties": {
                  "question": { "type": "string", "description": "The complete question to ask" },
                  "header": { "type": "string", "description": "Very short label for the question (max 30 characters)" },
                  "options": {
                    "type": "array",
                    "description": "The choices (2-4); don't add an Other option, it is added for you",
                    "minItems": 2,
                    "maxItems": 4,
                    "items": {
                      "type": "object",
                      "properties": {
                        "label": { "type": "string", "description": "Display text for the choice (1-5 words)" },
                        "description": { "type": "string", "description": "What the choice means or leads to" }
                      },
                      "required": ["label", "description"]
                    }
                  },
                  "multiSelect": { "type": "boolean", "description": "Allow more than one choice (default false)" }
                },
                "required": ["question", "header", "options"]
              }
            }
          },
          "required": ["questions"]
        }
        """);

    public async Task<ToolResult> ExecuteAsync(JsonElement input, ToolContext context, CancellationToken cancellationToken)
    {
        var questions = Parse(input);
        var answers = await asker.AskAsync(questions, cancellationToken);
        if (answers is null)
        {
            return new ToolResult(Declined);
        }

        return new ToolResult("The user answered:\n" + string.Join("\n", questions.Select((q, i) => $"- \"{q.Text}\" = \"{AnswerText(q, answers[i])}\"")));
    }

    private static string AnswerText(Question question, QuestionAnswer answer)
    {
        // A typed answer replaces the single choice; for a multi-select it is one more entry.
        if (!string.IsNullOrWhiteSpace(answer.Other) && !question.MultiSelect)
        {
            return answer.Other.Trim();
        }

        var parts = answer.Chosen.ToList();
        if (!string.IsNullOrWhiteSpace(answer.Other))
        {
            parts.Add(answer.Other.Trim());
        }

        return string.Join(", ", parts);
    }

    private static List<Question> Parse(JsonElement input)
    {
        if (input.ValueKind != JsonValueKind.Object || !input.TryGetProperty("questions", out var list) || list.ValueKind != JsonValueKind.Array)
        {
            throw new ToolArgumentException("The required parameter 'questions' is missing; it must be a list of 1 to 4 questions.");
        }

        var items = list.EnumerateArray().ToList();
        if (items.Count is < 1 or > 4)
        {
            throw new ToolArgumentException($"Ask 1 to 4 questions per call; got {items.Count}.");
        }

        var questions = new List<Question>();
        for (int i = 0; i < items.Count; i++)
        {
            string at = $"Question {i + 1}";
            string text = ToolArgs.OptionalString(items[i], "question")?.Trim() ?? string.Empty;
            if (text.Length == 0)
            {
                throw new ToolArgumentException($"{at} has no 'question' text.");
            }

            string header = ToolArgs.OptionalString(items[i], "header")?.Trim() ?? string.Empty;
            if (!items[i].TryGetProperty("options", out var optionList) || optionList.ValueKind != JsonValueKind.Array)
            {
                throw new ToolArgumentException($"{at} needs 'options': a list of 2 to 4 choices.");
            }

            var options = optionList.EnumerateArray().ToList();
            if (options.Count is < 2 or > 4)
            {
                throw new ToolArgumentException($"{at} has {options.Count} options; it needs 2 to 4.");
            }

            var parsed = new List<QuestionOption>();
            foreach (var option in options)
            {
                string label = ToolArgs.OptionalString(option, "label")?.Trim() ?? string.Empty;
                if (label.Length == 0)
                {
                    throw new ToolArgumentException($"{at} has an option with an empty 'label'.");
                }

                parsed.Add(new QuestionOption(label, ToolArgs.OptionalString(option, "description")?.Trim() ?? string.Empty));
            }
            if (parsed.Select(o => o.Label).Distinct(StringComparer.OrdinalIgnoreCase).Count() != parsed.Count)
            {
                throw new ToolArgumentException($"{at} has options with the same label; the labels must differ.");
            }

            questions.Add(new Question(text, header.Length > 0 ? header : at, parsed, ToolArgs.OptionalBool(items[i], "multiSelect")));
        }
        return questions;
    }
}
