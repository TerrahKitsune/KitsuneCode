using System.Globalization;
using KitsuneCode.Core.Config;

namespace KitsuneCode.Core.Providers;

/// <summary>The five things the add-model form can ask about, in the order it asks them.</summary>
public enum ModelField
{
    Context,
    Output,
    Vision,
    Levels,
    Effort
}

/// <summary>
/// What is already known about a model that is being added, and from where. A field is known when the provider's list gives it (it is then
/// written into the entry, because nothing asks for it again) or when the llama.cpp server reports it for its loaded model (it is then
/// left out of the entry, so the entry follows whatever the server has loaded). The form asks for the rest.
/// </summary>
public sealed class KnownModel
{
    private readonly Dictionary<ModelField, string> _listed = [];
    private readonly Dictionary<ModelField, string> _reported = [];

    private KnownModel(ListedModel? listed, LoadedModelInfo? server)
    {
        if (listed?.ContextWindow is { } window)
        {
            _listed[ModelField.Context] = window.ToString(CultureInfo.InvariantCulture);
        }

        if (listed?.MaxOutputTokens is { } limit)
        {
            _listed[ModelField.Output] = limit.ToString(CultureInfo.InvariantCulture);
        }

        if (listed?.Vision is { } images)
        {
            _listed[ModelField.Vision] = images ? "yes" : "no";
        }

        if (listed?.ReasoningLevels is { Count: > 0 } levels)
        {
            var distinct = levels.Distinct().ToList();
            _listed[ModelField.Levels] = string.Join(",", distinct);
            if (listed.DefaultLevel is { } fallback && distinct.Contains(fallback))
            {
                _listed[ModelField.Effort] = fallback;
            }
        }

        if (!_listed.ContainsKey(ModelField.Context) && server?.ContextWindow is { } served)
        {
            _reported[ModelField.Context] = served.ToString(CultureInfo.InvariantCulture);
        }

        if (!_listed.ContainsKey(ModelField.Vision) && server?.Vision is { } sees)
        {
            _reported[ModelField.Vision] = sees ? "yes" : "no";
        }

        // The server names no default level, so with its levels known there is nothing left to ask: no level is sent unless the entry says one.
        if (!_listed.ContainsKey(ModelField.Levels) && server?.ReasoningLevels is { Count: > 0 } reported)
        {
            _reported[ModelField.Levels] = string.Join(",", reported);
            _reported[ModelField.Effort] = string.Empty;
        }

        Unknown = [.. Enum.GetValues<ModelField>().Where(f => !_listed.ContainsKey(f) && !_reported.ContainsKey(f))];
    }

    /// <summary>The fields nothing has told: what the form asks for, in order. Empty means there is no form.</summary>
    public IReadOnlyList<ModelField> Unknown { get; }

    public static KnownModel Of(ListedModel? listed, LoadedModelInfo? server) => new(listed, server);

    /// <summary>The entry to write: the list's values and what was typed for the unknown fields (a field not typed is blank); values the server reports are not written.</summary>
    public ModelFormResult Check(string id, IReadOnlyDictionary<ModelField, string> typed)
    {
        string Text(ModelField field) => _listed.TryGetValue(field, out var value) ? value : Unknown.Contains(field) ? typed.GetValueOrDefault(field, string.Empty) : string.Empty;
        return ModelForm.Check(id, Text(ModelField.Context), Text(ModelField.Output), Text(ModelField.Vision), Text(ModelField.Levels), Text(ModelField.Effort));
    }

    /// <summary>What was taken and from where, for the notice after the model is added; just the key when nothing was known.</summary>
    public string Notice(string key)
    {
        var sources = new List<string>();
        if (Words(_listed) is { Count: > 0 } fromList)
        {
            sources.Add($"{string.Join(", ", fromList)}, from the provider's list");
        }

        if (Words(_reported) is { Count: > 0 } fromServer)
        {
            sources.Add($"{string.Join(", ", fromServer)}, from the llama.cpp server (followed, not saved)");
        }

        return sources.Count == 0 ? $"Added model {key}." : $"Added {key}: {string.Join("; ", sources)}.";
    }

    private static List<string> Words(Dictionary<ModelField, string> values)
    {
        var words = new List<string>();
        if (values.TryGetValue(ModelField.Context, out var context))
        {
            words.Add($"context {context}");
        }

        if (values.TryGetValue(ModelField.Output, out var output))
        {
            words.Add($"output {output}");
        }

        if (values.TryGetValue(ModelField.Vision, out var vision))
        {
            words.Add(vision == "yes" ? "takes images" : "no images");
        }

        if (values.TryGetValue(ModelField.Levels, out var levels))
        {
            words.Add($"levels {levels.Replace(",", "/")}" + (values.TryGetValue(ModelField.Effort, out var effort) && effort.Length > 0 ? $" (default {effort})" : string.Empty));
        }

        return words;
    }
}
