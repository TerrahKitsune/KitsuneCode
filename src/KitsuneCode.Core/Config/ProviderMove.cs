using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace KitsuneCode.Core.Config;

/// <summary>
/// The one-time move of an older config: each <c>providers</c> entry of the config file becomes <c>providers\&lt;name&gt;.json</c>
/// with its models (minus their <c>provider</c>), and <c>providers</c> and <c>models</c> leave the config. A <c>.json</c> config is
/// copied to <c>.bak</c> and rewritten (kc owns it); a <c>.jsonc</c> one is read only, so it is left as it is and the move stops with
/// a message. A kc home that has been moved has nothing left to move.
/// </summary>
static class ProviderMove
{
    internal static readonly JsonSerializerOptions Indented = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    static readonly JsonDocumentOptions Lenient = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    public static void Run(KitsunePaths paths)
    {
        if (KitsunePaths.Existing(paths.Root, "config") is not { } file) return;
        JsonNode? root;
        try { root = JsonNode.Parse(File.ReadAllText(file), documentOptions: Lenient); }
        catch (JsonException) { return; } // the normal read reports it, naming the line
        if (root is not JsonObject config || (!config.ContainsKey("providers") && !config.ContainsKey("models"))) return;

        var providers = config["providers"] as JsonObject ?? [];
        var models = config["models"] as JsonObject ?? [];
        foreach (var (key, model) in models)
            if ((model as JsonObject)?["provider"]?.GetValue<string>() is not { } owner || !providers.ContainsKey(owner))
                throw new ConfigException(file, $"models.{key}.provider", "names a provider that is not in providers");

        Directory.CreateDirectory(paths.ProvidersDir);
        foreach (var (name, connection) in providers)
        {
            if (KitsunePaths.Existing(paths.ProvidersDir, name) is not null) continue; // moved before
            var mine = new JsonObject();
            foreach (var (key, model) in models)
            {
                var copy = JsonNode.Parse(model!.ToJsonString())!.AsObject();
                if (copy["provider"]!.GetValue<string>() != name) continue;
                copy.Remove("provider");
                mine[key] = copy;
            }
            var moved = new JsonObject { ["connection"] = JsonNode.Parse(connection!.ToJsonString()), ["models"] = mine };
            File.WriteAllText(Path.Combine(paths.ProvidersDir, name + ".json"), moved.ToJsonString(Indented) + "\n");
        }

        if (file.EndsWith(".jsonc", StringComparison.OrdinalIgnoreCase))
            throw new ConfigException(file, null, $"providers and models now live in providers\\ ({paths.ProvidersDir}); remove them from {Path.GetFileName(file)}");

        File.Copy(file, UniqueBackup(file));
        config.Remove("providers");
        config.Remove("models");
        File.WriteAllText(file, config.ToJsonString(Indented) + "\n");
    }

    static string UniqueBackup(string file)
    {
        string backup = file + ".bak";
        for (int n = 2; File.Exists(backup); n++) backup = $"{file}.bak{n}";
        return backup;
    }
}
