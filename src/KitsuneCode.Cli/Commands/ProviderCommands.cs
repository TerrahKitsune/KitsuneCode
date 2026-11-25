using System.Text.Json;
using System.Text.Json.Nodes;
using KitsuneCode.Core.Config;

namespace KitsuneCode.Cli.Commands;

/// <summary><c>kc providers [--json]</c> lists the providers and their models; <c>kc models enable|disable &lt;provider/key&gt;</c> toggles a model.</summary>
static class ProviderCommands
{
    public const string Usage = """
        Usage:
          kc providers [--json]
          kc models enable <provider/key> | disable <provider/key>
        """;

    static readonly JsonSerializerOptions Indented = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static int Run(KitsunePaths paths, string[] args)
    {
        try
        {
            switch (args)
            {
                case ["providers"]: return List(paths, json: false);
                case ["providers", "--json"]: return List(paths, json: true);
                case ["models", "enable", var key]:
                    new ProviderStore(paths).SetDisabled(key, false);
                    Console.WriteLine($"Enabled {key}.");
                    return 0;
                case ["models", "disable", var key]:
                    new ProviderStore(paths).SetDisabled(key, true);
                    Console.WriteLine($"Disabled {key}.");
                    return 0;
                default:
                    Console.Error.WriteLine(Usage);
                    return 2;
            }
        }
        catch (ConfigException e)
        {
            Console.Error.WriteLine($"kc: {e.Message}");
            return 2;
        }
        catch (ProviderStoreException e)
        {
            Console.Error.WriteLine($"kc: {e.Message}");
            return 1;
        }
    }

    static int List(KitsunePaths paths, bool json)
    {
        var app = ConfigLoader.Load(paths).App;
        string? def = app.DefaultModelName;
        if (json)
        {
            var providers = new JsonArray();
            foreach (var (name, provider) in app.Providers.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                string file = app.ProviderFiles[name];
                var models = new JsonArray();
                foreach (var (key, model) in app.Models.Where(m => m.Value.Provider == name).OrderBy(m => m.Key, StringComparer.Ordinal))
                    models.Add(new JsonObject { ["name"] = key, ["key"] = model.Key, ["id"] = model.Id, ["enabled"] = !model.Disabled, ["default"] = key == def });
                providers.Add(new JsonObject
                {
                    ["name"] = name, ["file"] = file, ["readOnly"] = file.EndsWith(".jsonc", StringComparison.OrdinalIgnoreCase),
                    ["type"] = provider.Type == ProviderType.Anthropic ? "anthropic" : "openai", ["baseUrl"] = provider.BaseUrl, ["models"] = models,
                });
            }
            Console.WriteLine(new JsonObject { ["formatVersion"] = 2, ["defaultModel"] = def, ["providers"] = providers }.ToJsonString(Indented));
            return 0;
        }
        if (app.Providers.Count == 0) Console.WriteLine("No providers. Run kc to add one, or add providers/<name>.json.");
        foreach (var (name, provider) in app.Providers.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            string file = app.ProviderFiles[name];
            Console.WriteLine($"{name}  {(provider.Type == ProviderType.Anthropic ? "anthropic" : "openai")}  {provider.BaseUrl}  ({Path.GetFileName(file)}{(file.EndsWith(".jsonc", StringComparison.OrdinalIgnoreCase) ? ", read only" : "")})");
            foreach (var (key, model) in app.Models.Where(m => m.Value.Provider == name).OrderBy(m => m.Key, StringComparer.Ordinal))
                Console.WriteLine($"  {key,-24} {model.Id}  {(model.Disabled ? "disabled" : "enabled")}{(key == def ? "  default" : "")}");
        }
        return 0;
    }
}
