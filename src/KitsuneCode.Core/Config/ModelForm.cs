namespace KitsuneCode.Core.Config;

/// <summary>
/// The add-model form's rules, apart from the dialog: blank means unset (kc goes on detecting it); a number is a whole number above 0;
/// vision is yes or no; the default level must be one of the levels.
/// </summary>
public static class ModelForm
{
    public const string Context = "context";
    public const string Output = "output";
    public const string Vision = "vision";
    public const string Levels = "levels";
    public const string Effort = "effort";

    public static ModelFormResult Check(string id, string context, string output, string vision, string levels, string effort)
    {
        var errors = new Dictionary<string, string>();
        int? window = Number(context, Context, errors), limit = Number(output, Output, errors);
        bool? sees = null;
        switch (vision.Trim().ToLowerInvariant())
        {
            case "": break;
            case "yes" or "y" or "true":
                sees = true;
                break;
            case "no" or "n" or "false":
                sees = false;
                break;
            default:
                errors[Vision] = "yes, no, or blank";
                break;
        }
        List<string> levelList = [.. levels.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];
        if (levelList.Count != levelList.Distinct().Count())
        {
            errors[Levels] = "each level once";
        }

        string? chosen = effort.Trim().Length > 0 ? effort.Trim() : levelList.FirstOrDefault();
        if (effort.Trim().Length > 0 && levelList.Count == 0)
        {
            errors[Effort] = "give the reasoning levels first";
        }
        else if (chosen is not null && levelList.Count > 0 && !levelList.Contains(chosen))
        {
            errors[Effort] = $"one of: {string.Join(", ", levelList)}";
        }

        if (errors.Count > 0)
        {
            return new ModelFormResult(errors, null);
        }

        return new ModelFormResult(errors, new ModelEntry(id, ContextWindow: window, MaxOutputTokens: limit, Vision: sees, ReasoningLevels: levelList, ReasoningEffort: levelList.Count > 0 ? chosen : null));
    }

    private static int? Number(string text, string field, Dictionary<string, string> errors)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        if (int.TryParse(text.Trim(), out int n) && n > 0)
        {
            return n;
        }

        errors[field] = "a whole number above 0, or blank";
        return null;
    }
}
