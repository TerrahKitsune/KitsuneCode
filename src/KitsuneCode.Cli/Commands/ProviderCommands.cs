using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Providers;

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
        using var http = ProviderFactory.CreateHttpClient();
        SingleModel.ProbeAllAsync(app, new ProviderFactory(app, http), CancellationToken.None).GetAwaiter().GetResult();
        string? def = app.DefaultModelName is { } named ? app.CurrentName(named) : null;
        if (json)
        {
            var providers = new JsonArray();
            foreach (var (name, provider) in app.Providers.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                string file = app.ProviderFiles[name];
                var models = new JsonArray();
                foreach (var model in ModelsOf(app, name))
                {
                    var entry = new JsonObject { ["name"] = model.FullName, ["key"] = model.Key, ["id"] = model.Id, ["enabled"] = !model.Disabled, ["default"] = model.FullName == def };
                    if (provider.Type == ProviderType.Single)
                    {
                        entry["online"] = !model.IsOffline;
                        entry["contextWindow"] = model.ContextWindow;
                        entry["maxOutputTokens"] = model.NoOutputLimit ? null : model.MaxOutputTokens;
                        entry["vision"] = model.Vision;
                        entry["reasoningLevels"] = model.ReasoningLevels is { } levels ? new JsonArray([.. levels.Names.Select(l => (JsonNode)l)]) : null;
                    }
                    models.Add(entry);
                }
                providers.Add(new JsonObject
                {
                    ["name"] = name, ["file"] = file, ["readOnly"] = file.EndsWith(".jsonc", StringComparison.OrdinalIgnoreCase),
                    ["type"] = ProviderConfig.TypeName(provider.Type), ["baseUrl"] = provider.BaseUrl, ["models"] = models,
                });
            }
            Console.WriteLine(new JsonObject { ["formatVersion"] = 2, ["defaultModel"] = def, ["providers"] = providers }.ToJsonString(Indented));
            return 0;
        }
        if (app.Providers.Count == 0) Console.WriteLine("No providers. Run kc to add one, or add providers/<name>.json.");
        foreach (var (name, provider) in app.Providers.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            string file = app.ProviderFiles[name];
            Console.WriteLine($"{name}  {ProviderConfig.TypeName(provider.Type)}  {provider.BaseUrl}  ({Path.GetFileName(file)}{(file.EndsWith(".jsonc", StringComparison.OrdinalIgnoreCase) ? ", read only" : "")})");
            foreach (var model in ModelsOf(app, name))
                Console.WriteLine(provider.Type == ProviderType.Single
                    ? $"  {model.FullName,-24} {(model.IsOffline ? "not answering" : ServerDetails(model))}{(model.FullName == def ? "  default" : "")}"
                    : $"  {model.FullName,-24} {model.Id}  {(model.Disabled ? "disabled" : "enabled")}{(model.FullName == def ? "  default" : "")}");
        }
        return 0;
    }

    /// <summary>A provider's models in key order; a <c>single</c> provider's one model as its server described it.</summary>
    static IEnumerable<ModelConfig> ModelsOf(AppConfig app, string provider) =>
        app.Providers[provider].Type == ProviderType.Single
            ? [app.ServerModel(provider)]
            : app.Models.Values.Where(m => m.Provider == provider).OrderBy(m => m.Key, StringComparer.Ordinal);

    /// <summary>What the server reports about its loaded model, for the text listing.</summary>
    static string ServerDetails(ModelConfig model) => string.Join("  ", new[]
    {
        $"ctx {(model.ContextWindow is { } window ? window.ToString("N0", CultureInfo.InvariantCulture) : "?")}",
        $"out {(model.NoOutputLimit ? "none" : model.MaxOutputTokens.ToString("N0", CultureInfo.InvariantCulture))}",
        model.Vision switch { true => "images", false => "no images", null => "images ?" },
        model.ReasoningLevels is { } levels ? $"efforts {string.Join(", ", levels.Names)}" : "no effort levels",
    });
}
