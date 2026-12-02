using System.Text.Json;
using System.Text.Json.Nodes;
using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Tools;
using KitsuneCode.Core.Tools.BuiltIn;
using ModelContextProtocol.Protocol;

namespace KitsuneCode.Core.Control;

/// <summary>
/// The answers to pending input as JSON (what <c>kc answer</c> sends over the pipe), with builders for the text forms
/// the CLI takes and parsers that check an answer fits before it is applied.
/// </summary>
public static class PendingAnswers
{
    // ---- permission: {"decision":"allow"|"always"|"deny"}
    public static JsonObject Permission(string word) => word.ToLowerInvariant() switch
    {
        "allow" or "once" => new JsonObject { ["decision"] = "allow" },
        "always" => new JsonObject { ["decision"] = "always" },
        "deny" => new JsonObject { ["decision"] = "deny" },
        _ => throw new SessionException("A permission is answered with allow, always or deny."),
    };

    /// <summary>A request with nothing to remember (a repeated call, a write in .git) is answered with allow or deny: there is nothing for "always" to grant.</summary>
    public static PermissionAnswer ParsePermission(JsonObject answer, bool nothingToRemember = false) => answer["decision"]?.GetValue<string>() switch
    {
        "allow" => PermissionAnswer.AllowOnce,
        "always" when nothingToRemember => throw new SessionException("This request is answered with allow or deny; always has nothing to remember for it."),
        "always" => PermissionAnswer.AlwaysAllow,
        "deny" => PermissionAnswer.Deny,
        _ => throw new SessionException("A permission is answered with allow, always or deny."),
    };

    // ---- elicitation: {"action":"accept","content":{…}} | {"action":"decline"} | {"action":"cancel"}

    /// <summary><c>decline</c>, <c>cancel</c>, or a JSON object with the form's values.</summary>
    public static JsonObject Elicitation(string text)
    {
        string trimmed = text.Trim();
        if (trimmed is "decline" or "cancel")
        {
            return new JsonObject { ["action"] = trimmed };
        }

        JsonNode? content;
        try
        {
            content = JsonNode.Parse(trimmed);
        }
        catch (JsonException)
        {
            content = null;
        }
        return content is JsonObject values
            ? new JsonObject { ["action"] = "accept", ["content"] = values }
            : throw new SessionException("An elicitation is answered with decline, cancel, or a JSON object of the form's values.");
    }

    public static ElicitResult ParseElicitation(JsonObject answer)
    {
        string action = answer["action"]?.GetValue<string>() ?? string.Empty;
        if (action is "decline" or "cancel")
        {
            return new ElicitResult { Action = action };
        }

        if (action != "accept" || answer["content"] is not JsonObject content)
        {
            throw new SessionException("An elicitation is answered with decline, cancel, or accept with content.");
        }

        return new ElicitResult
        {
            Action = "accept",
            Content = content.ToDictionary(p => p.Key, p => JsonSerializer.SerializeToElement(p.Value)),
        };
    }

    // ---- question: {"declined":true} | {"answers":[{"chosen":[label…],"other":text|null}, one per question]}

    /// <summary>
    /// One value per question: an option label, <c>other:&lt;text&gt;</c> for the user's own answer, or for a multi-select
    /// question several labels joined by <c>|</c>. <c>decline</c> alone declines.
    /// </summary>
    public static JsonObject Question(IReadOnlyList<string> values)
    {
        if (values is ["decline"])
        {
            return new JsonObject { ["declined"] = true };
        }

        var answers = new JsonArray();
        foreach (var value in values)
        {
            if (value.StartsWith("other:", StringComparison.OrdinalIgnoreCase))
            {
                answers.Add(new JsonObject { ["chosen"] = new JsonArray(), ["other"] = value[6..] });
            }
            else
            {
                answers.Add(new JsonObject { ["chosen"] = new JsonArray([.. value.Split('|').Select(l => (JsonNode)JsonValue.Create(l.Trim())!)]), ["other"] = null });
            }
        }
        return new JsonObject { ["answers"] = answers };
    }

    public static IReadOnlyList<QuestionAnswer>? ParseQuestion(IReadOnlyList<Question> questions, JsonObject answer)
    {
        if (answer["declined"]?.GetValue<bool>() == true)
        {
            return null;
        }

        if (answer["answers"] is not JsonArray given)
        {
            throw new SessionException("Questions are answered with one value per question, or decline.");
        }

        if (given.Count != questions.Count)
        {
            throw new SessionException($"The agent asked {questions.Count} question{(questions.Count == 1 ? string.Empty : "s")}; give one value for each, or decline.");
        }

        var result = new List<QuestionAnswer>();
        for (int i = 0; i < questions.Count; i++)
        {
            var q = questions[i];
            var chosen = (given[i]?["chosen"] as JsonArray ?? []).Select(n => n!.GetValue<string>()).ToList();
            string? other = given[i]?["other"]?.GetValue<string>();
            foreach (var label in chosen)
            {
                if (!q.Options.Any(o => o.Label == label))
                {
                    throw new SessionException($"'{label}' is not an option of question {i + 1} ({string.Join(", ", q.Options.Select(o => o.Label))}); give an exact label or other:<text>.");
                }
            }

            if (!q.MultiSelect && chosen.Count > 1)
            {
                throw new SessionException($"Question {i + 1} takes one answer.");
            }

            if (chosen.Count == 0 && string.IsNullOrEmpty(other))
            {
                throw new SessionException($"Question {i + 1} needs an answer.");
            }

            result.Add(new QuestionAnswer(chosen, other));
        }
        return result;
    }

    /// <summary>Builds the answer for a pending item from the CLI's text arguments.</summary>
    public static JsonObject For(PendingInfo pending, IReadOnlyList<string> values, string? stdin = null)
    {
        switch (pending.Kind)
        {
            case PendingInfo.Permission:
                return values.Count == 1 ? Permission(values[0]) : throw new SessionException("A permission is answered with allow, always or deny.");
            case PendingInfo.Elicitation:
                string text = values.Count > 0 ? string.Join(' ', values) : stdin ?? string.Empty;
                return Elicitation(text);
            default:
                return Question(values);
        }
    }
}
