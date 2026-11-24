using System.Text.Json;
using System.Text.Json.Nodes;

namespace KitsuneCode.Core.Config;

/// <summary>The file isn't an opencode config kc can read; the message says why and goes to the user as it is.</summary>
public sealed class OpencodeImportException(string message) : Exception(message);

/// <summary>A provider of an opencode config, mapped to kc's shape. Its <c>apiKey</c> is never read: the user gives the key.</summary>
public sealed record ImportedProvider(string Name, ProviderType Type, string BaseUrl, IReadOnlyList<ModelEntryWithKey> Models);

public sealed record ModelEntryWithKey(string Key, ModelEntry Entry);

/// <summary>What an opencode file holds: the providers kc can use, and a note for each it can't.</summary>
public sealed record OpencodeImportPlan(IReadOnlyList<ImportedProvider> Providers, IReadOnlyList<string> Skipped);

/// <summary>What importing one provider did.</summary>
public sealed record OpencodeImportResult(IReadOnlyList<string> Added, IReadOnlyList<string> Skipped);

/// <summary>
/// Import from opencode's config format (<c>opencode.json</c> / <c>.jsonc</c>, read leniently). The top-level <c>provider</c> object must
/// hold entries with <c>options.baseURL</c> and <c>models</c>; anything else is refused. Per provider: the key is the name; <c>npm</c>
/// <c>@ai-sdk/anthropic</c> is <c>anthropic</c>, <c>@ai-sdk/openai-compatible</c> and <c>@ai-sdk/openai</c> are <c>openai</c>, any other package
/// is skipped; <c>baseURL</c> is the address; a model's key (or its <c>id</c>) is its key and id, <c>limit.context</c> and <c>limit.output</c>
/// are its context window and output limit, and <c>modalities.input</c> with <c>"image"</c> is vision. Every imported model is written <c>disabled</c>: the user enables the ones they want. Dropped: <c>name</c>,
/// <c>modalities.output</c>, <c>$schema</c>, reasoning options (set the levels by hand) and the <c>apiKey</c>, which is never read.
/// </summary>
public static class OpencodeImport
{
    static readonly JsonDocumentOptions Lenient = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    /// <summary>The path as typed or pasted: Windows' "Copy as path" wraps it in double quotes, so surrounding quotes and spaces go.</summary>
    public static string CleanPath(string text)
    {
        string path = text.Trim();
        while (path.Length >= 2 && (path[0] == '"' && path[^1] == '"' || path[0] == '\'' && path[^1] == '\'')) path = path[1..^1].Trim();
        return path;
    }

    public static OpencodeImportPlan Parse(string text)
    {
        JsonNode? root;
        try { root = JsonNode.Parse(text, documentOptions: Lenient); }
        catch (JsonException e) { throw new OpencodeImportException($"Not JSON: {e.Message}"); }
        if (root is not JsonObject top || top["provider"] is not JsonObject providers || providers.Count == 0)
            throw new OpencodeImportException("Not an opencode config: it has no \"provider\" object with providers in it.");

        var imported = new List<ImportedProvider>();
        var skipped = new List<string>();
        foreach (var (name, node) in providers)
        {
            if (node is not JsonObject entry) throw new OpencodeImportException($"Not an opencode config: the provider '{name}' isn't an object.");
            var type = (string?)entry["npm"] switch
            {
                "@ai-sdk/anthropic" => (ProviderType?)ProviderType.Anthropic,
                "@ai-sdk/openai-compatible" or "@ai-sdk/openai" => ProviderType.OpenAI,
                _ => null,
            };
            if (type is null)
            {
                skipped.Add($"{name}: the package {(string?)entry["npm"] ?? "(none)"} isn't one kc speaks; kc only speaks the openai and anthropic formats.");
                continue;
            }
            // Only a provider kc will import has to be complete.
            if (entry["options"] is not JsonObject options || options["baseURL"] is not JsonValue baseUrl
                || baseUrl.GetValueKind() != JsonValueKind.String || entry["models"] is not JsonObject models)
                throw new OpencodeImportException($"Not an opencode config: the provider '{name}' needs options.baseURL and models.");
            imported.Add(new ImportedProvider(name, type.Value, ((string)baseUrl!).Trim(), [.. models.Select(m => Model(name, m.Key, m.Value))]));
        }
        return new OpencodeImportPlan(imported, skipped);
    }

    static ModelEntryWithKey Model(string provider, string key, JsonNode? node)
    {
        if (node is not JsonObject model) throw new OpencodeImportException($"Not an opencode config: the model '{key}' of '{provider}' isn't an object.");
        string id = model["id"] is JsonValue v && v.GetValueKind() == JsonValueKind.String ? (string)v! : key;
        var limit = model["limit"] as JsonObject;
        bool image = model["modalities"]?["input"] is JsonArray input && input.Any(i => i is JsonValue s && s.GetValueKind() == JsonValueKind.String && (string?)s == "image");
        return new ModelEntryWithKey(id, new ModelEntry(id, ContextWindow: Positive(limit?["context"]), MaxOutputTokens: Positive(limit?["output"]), Vision: image ? true : null, Disabled: true));
    }

    static int? Positive(JsonNode? node) => node is JsonValue v && v.TryGetValue<int>(out int n) && n > 0 ? n : null;

    /// <summary>
    /// Writes one provider and its models. The provider's name is refused when taken (nothing is overwritten). A model key already used is
    /// offered to <paramref name="onKeyClash"/>, which returns another key, or null to skip the model.
    /// </summary>
    public static OpencodeImportResult Apply(ProviderStore store, KitsunePaths paths, ImportedProvider provider, string name, string? keyReference, string? pastedKey, Func<string, string?> onKeyClash)
    {
        store.AddProvider(name, provider.Type, provider.BaseUrl, keyReference, pastedKey);
        var added = new List<string>();
        var skipped = new List<string>();
        foreach (var (key, entry) in provider.Models)
        {
            string? use = key;
            var taken = ConfigLoader.Load(paths).App.Models;
            while (use is not null && taken.ContainsKey(use))
            {
                use = onKeyClash(use);
                if (string.IsNullOrWhiteSpace(use)) use = null;
            }
            if (use is null) { skipped.Add(key); continue; }
            store.AddModel(name, use.Trim(), entry);
            added.Add(use.Trim());
        }
        return new OpencodeImportResult(added, skipped);
    }
}
