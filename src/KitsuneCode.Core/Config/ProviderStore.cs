using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace KitsuneCode.Core.Config;

/// <summary>
/// Changes to <c>providers\</c> and the default model: add and remove providers and models, enable and disable models. kc writes only
/// <c>.json</c> files (indented); a <c>.jsonc</c> file is the user's and every change to one is refused, never partly made.
/// </summary>
public sealed partial class ProviderStore(KitsunePaths paths)
{
    /// <summary>What a provider's or a new agent's name may hold; it also keeps out anything that could be read as a path.</summary>
    internal const string NameRule = "letters, digits, - and _";

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private LoadedConfig Current => ConfigLoader.Load(paths);

    public static string HandManaged(string file) => $"{Path.GetFileName(file)} has comments: edit it by hand, or rename it to .json to manage it here";

    public void AddProvider(string name, ProviderType type, string baseUrl, string? keyReference, string? pastedKey)
    {
        if (!IsValidName(name))
        {
            throw new ProviderStoreException($"A provider's name is {NameRule}.");
        }

        if (KitsunePaths.Existing(paths.ProvidersDir, name) is { } existing)
        {
            throw new ProviderStoreException($"{Path.GetFileName(existing)} exists already.");
        }

        if (type == ProviderType.DeepSeek && !string.IsNullOrWhiteSpace(baseUrl))
        {
            throw new ProviderStoreException($"A deepseek provider has a fixed address ({ProviderConfig.DeepSeekAddress}); it takes no base URL.");
        }

        if (type == ProviderType.DeepSeek && string.IsNullOrWhiteSpace(keyReference) && string.IsNullOrWhiteSpace(pastedKey))
        {
            throw new ProviderStoreException("A deepseek provider needs an API key.");
        }

        if (type is ProviderType.OpenAI or ProviderType.Single && string.IsNullOrWhiteSpace(baseUrl))
        {
            throw new ProviderStoreException($"{(type == ProviderType.Single ? "A single" : "An openai")} provider needs a base URL.");
        }

        // The loader refuses such an address, and with it the whole config: it must never be written.
        if (!string.IsNullOrWhiteSpace(baseUrl) && !Providers.ProviderHttp.IsValidBaseUrl(baseUrl.Trim()))
        {
            throw new ProviderStoreException("The base URL must start with http:// or https://.");
        }

        if (keyReference is { Length: > 0 } && pastedKey is { Length: > 0 })
        {
            throw new ProviderStoreException("Give a key reference or a key, not both.");
        }

        if (keyReference is { Length: > 0 } && !SecretRef.TryParse(keyReference, out _))
        {
            throw new ProviderStoreException("A key reference is {file:path} or {env:NAME}.");
        }

        Directory.CreateDirectory(paths.ProvidersDir);
        string? apiKey = keyReference is { Length: > 0 } ? keyReference.Trim() : null;
        if (pastedKey is { Length: > 0 })
        {
            string keyPath = Path.Combine(paths.ProvidersDir, name + ".key");
            KeyFile.Write(keyPath, pastedKey);
            apiKey = "{file:" + keyPath.Replace('\\', '/') + "}";
        }
        var connection = new JsonObject { ["type"] = ProviderConfig.TypeName(type) };
        if (!string.IsNullOrWhiteSpace(baseUrl))
        {
            connection["baseUrl"] = baseUrl.Trim();
        }

        if (apiKey is not null)
        {
            connection["apiKey"] = apiKey;
        }

        var file = new JsonObject { ["connection"] = connection };
        if (type != ProviderType.Single)
        {
            file["models"] = new JsonObject();
        }

        Write(Path.Combine(paths.ProvidersDir, name + ".json"), file);
    }

    public void RemoveProvider(string name)
    {
        var app = Current.App;
        if (!app.ProviderFiles.TryGetValue(name, out var file))
        {
            throw new ProviderStoreException($"No provider named '{name}'.");
        }

        ManagedFile(file);
        if (app.DefaultModelName is { } def && app.Find(def) is { } model && model.Provider == name)
        {
            throw new ProviderStoreException($"'{def}', the default model, is in {name}; the provider can't be removed. Pick another default first.");
        }

        if (app.TitleModel is { } title && app.Find(title) is { } titleModel && titleModel.Provider == name)
        {
            throw new ProviderStoreException($"'{title}', the title model, is in {name}; the provider can't be removed. Change titleModel in config.json first.");
        }

        var key = app.Providers[name].ApiKey;
        File.Delete(file);

        // A key file kc wrote for this provider goes with it, unless another provider points at the same file.
        if (key is { Kind: SecretKind.File } secret && IsOurKeyFile(secret, out var keyPath)
            && !app.Providers.Any(p => p.Key != name && p.Value.ApiKey is { Kind: SecretKind.File } other && SamePath(other, keyPath)))
        {
            File.Delete(keyPath);
        }
    }

    public void AddModel(string provider, string key, ModelEntry entry)
    {
        var app = Current.App;
        if (!app.ProviderFiles.TryGetValue(provider, out var file))
        {
            throw new ProviderStoreException($"No provider named '{provider}'.");
        }

        ManagedFile(file);
        if (string.IsNullOrWhiteSpace(key))
        {
            throw new ProviderStoreException("A model needs a key.");
        }

        if (app.Models.ContainsKey(AppConfig.ModelName(provider, key)))
        {
            throw new ProviderStoreException($"The model key '{key}' is already used in {Path.GetFileName(file)}.");
        }

        if (string.IsNullOrWhiteSpace(entry.Id))
        {
            throw new ProviderStoreException("A model needs an id.");
        }

        var node = new JsonObject { ["id"] = entry.Id };
        if (entry.Name is { Length: > 0 })
        {
            node["name"] = entry.Name;
        }

        if (entry.ContextWindow is { } window)
        {
            node["contextWindow"] = window;
        }

        if (entry.MaxOutputTokens is { } output)
        {
            node["maxOutputTokens"] = output;
        }

        if (entry.Vision is { } vision)
        {
            node["vision"] = vision;
        }

        if (entry.ReasoningLevels is { Count: > 0 } levels)
        {
            node["reasoningLevels"] = new JsonArray([.. levels.Select(l => (JsonNode)JsonValue.Create(l)!)]);
        }

        if (entry.ReasoningEffort is { Length: > 0 } effort)
        {
            node["reasoningEffort"] = effort;
        }

        if (entry.Disabled)
        {
            node["disabled"] = true;
        }

        var root = Read(file);
        if (root["models"] is not JsonObject models)
        {
            root["models"] = models = new JsonObject();
        }

        models[key] = node;
        Write(file, root);
    }

    /// <param name="name">The model's name, <c>provider/key</c>.</param>
    public void RemoveModel(string name)
    {
        var app = Current.App;
        var model = Find(app, name);
        NotTheDefault(app, name, "removed");
        string file = ManagedFile(app.ProviderFiles[model.Provider]);
        var root = Read(file);
        (root["models"] as JsonObject)?.Remove(model.Key);
        Write(file, root);
    }

    public void SetDisabled(string name, bool disabled)
    {
        var app = Current.App;
        var model = Find(app, name);
        if (disabled)
        {
            NotTheDefault(app, name, "disabled");
        }

        string file = ManagedFile(app.ProviderFiles[model.Provider]);
        var root = Read(file);
        var entry = (JsonObject)root["models"]![model.Key]!;
        if (disabled)
        {
            entry["disabled"] = true;
        }
        else
        {
            entry.Remove("disabled");
        }

        Write(file, root);
    }

    /// <summary>Sets <c>defaults.model</c> in <c>config.json</c> (kc's file); a <c>.jsonc</c> config is the user's and is refused.</summary>
    public void SetDefaultModel(string name)
    {
        var app = Current.App;
        if (!app.IsAvailable(name))
        {
            throw new ProviderStoreException($"'{name}' is not an available model.{app.FullNameHint(name)}");
        }

        string file = ManagedFile(KitsunePaths.Existing(paths.Root, "config") ?? Path.Combine(paths.Root, "config.json"));
        var root = File.Exists(file) ? Read(file) : new JsonObject();
        if (root["defaults"] is not JsonObject defaults)
        {
            root["defaults"] = defaults = new JsonObject();
        }

        defaults["model"] = name;
        Write(file, root);
    }

    internal static bool HasComments(string json)
    {
        try
        {
            var reader = new Utf8JsonReader(System.Text.Encoding.UTF8.GetBytes(json), new JsonReaderOptions { CommentHandling = JsonCommentHandling.Allow, AllowTrailingCommas = true });
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.Comment)
                {
                    return true;
                }
            }
        }
        catch (JsonException) { }
        return false;
    }

    internal static void Write(string file, JsonObject root) => AtomicFile.WriteAllText(file, root.ToJsonString(Indented) + "\n");

    internal static bool IsValidName(string name) => NamePattern().IsMatch(name);

    private static string ManagedFile(string? file)
    {
        if (file is null)
        {
            throw new ProviderStoreException("That provider has no file.");
        }

        if (file.EndsWith(".jsonc", StringComparison.OrdinalIgnoreCase))
        {
            throw new ProviderStoreException(HandManaged(file));
        }

        // kc writes the file again from its JSON, which has no place for comments.
        if (File.Exists(file) && HasComments(File.ReadAllText(file)))
        {
            throw new ProviderStoreException($"{Path.GetFileName(file)} has comments that a change here would lose: edit it by hand, or rename it to .jsonc");
        }

        return file;
    }

    /// <summary>The default model can't go: not removed, not disabled, and not by taking its provider away.</summary>
    private static void NotTheDefault(AppConfig app, string key, string what)
    {
        if (app.DefaultModelName == key)
        {
            throw new ProviderStoreException($"'{key}' is the default model; it can't be {what}. Pick another default first.");
        }

        if (app.TitleModel == key)
        {
            throw new ProviderStoreException($"'{key}' is the title model; it can't be {what}. Change titleModel in config.json first.");
        }
    }

    private static bool SamePath(SecretRef secret, string path) => Path.GetFullPath(KitsunePaths.Expand(secret.Target)).Equals(path, StringComparison.OrdinalIgnoreCase);

    private static ModelConfig Find(AppConfig app, string name) =>
        app.Models.TryGetValue(name, out var model) ? model : throw new ProviderStoreException($"No model named '{name}'.{app.FullNameHint(name)}");

    private static JsonObject Read(string file) =>
        JsonNode.Parse(File.ReadAllText(file), documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) as JsonObject
        ?? throw new ProviderStoreException($"{Path.GetFileName(file)} is not a JSON object.");

    [GeneratedRegex(@"^[A-Za-z0-9_-]+$")]
    private static partial Regex NamePattern();

    private bool IsOurKeyFile(SecretRef secret, out string path)
    {
        path = Path.GetFullPath(KitsunePaths.Expand(secret.Target));
        string folder = Path.GetFullPath(Path.GetDirectoryName(path)!).TrimEnd('\\', '/');
        return path.EndsWith(".key", StringComparison.OrdinalIgnoreCase)
            && folder.Equals(Path.GetFullPath(paths.ProvidersDir).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase) && File.Exists(path);
    }
}
