using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Providers;

namespace KitsuneCode.Cli.Commands;

/// <summary><c>kc providers [--json]</c> lists the providers and their models; <c>kc models enable|disable &lt;provider/key&gt;</c> toggles a model.</summary>
internal static class ProviderCommands
{
    public const string Usage = """
        Usage:
          kc providers [--json]
          kc models enable <provider/key> | disable <provider/key>
        """;

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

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

    /// <summary>The balance of every provider with an account reader that could be read, by provider; one that could not is left out.</summary>
    internal static async Task<IReadOnlyDictionary<string, AccountBalance>> ReadBalancesAsync(AppConfig app, Func<string, ProviderConfig, IAccountReader?> readerFor)
    {
        var reads = app.Providers.Select(p => (Name: p.Key, Reader: readerFor(p.Key, p.Value))).Where(r => r.Reader is not null)
            .Select(async r => (r.Name, (await AccountReaders.TryReadAsync(r.Reader!, CancellationToken.None)).Balance)).ToList();
        return (await Task.WhenAll(reads)).Where(r => r.Balance is not null).ToDictionary(r => r.Name, r => r.Balance!);
    }

    internal static void Print(TextWriter output, AppConfig app, IReadOnlyDictionary<string, AccountBalance> balances, bool json)
    {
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
                var listed = new JsonObject
                {
                    ["name"] = name, ["file"] = file, ["readOnly"] = file.EndsWith(".jsonc", StringComparison.OrdinalIgnoreCase),
                    ["type"] = ProviderConfig.TypeName(provider.Type), ["baseUrl"] = provider.Address, ["models"] = models,
                };
                if (balances.TryGetValue(name, out var balance))
                {
                    listed["balance"] = new JsonObject
                    {
                        ["available"] = balance.Available,
                        ["amounts"] = new JsonArray([.. balance.Amounts.Select(a => (JsonNode)new JsonObject { ["currency"] = a.Currency, ["total"] = a.Total })]),
                    };
                }

                providers.Add(listed);
            }
            output.WriteLine(new JsonObject { ["formatVersion"] = 2, ["defaultModel"] = def, ["providers"] = providers }.ToJsonString(Indented));
            return;
        }
        if (app.Providers.Count == 0)
        {
            output.WriteLine("No providers. Run kc to add one, or add providers/<name>.json.");
        }

        foreach (var (name, provider) in app.Providers.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            string file = app.ProviderFiles[name];
            string balance = balances.TryGetValue(name, out var read) ? $"  {read.Text}{(read.Available ? string.Empty : " (not enough for calls)")}" : string.Empty;
            output.WriteLine($"{name}  {ProviderConfig.TypeName(provider.Type)}  {provider.Address}  ({Path.GetFileName(file)}{(file.EndsWith(".jsonc", StringComparison.OrdinalIgnoreCase) ? ", read only" : string.Empty)}){balance}");
            foreach (var model in ModelsOf(app, name))
            {
                output.WriteLine(provider.Type == ProviderType.Single
                    ? $"  {model.FullName,-24} {(model.IsOffline ? "not answering" : ServerDetails(model))}{(model.FullName == def ? "  default" : string.Empty)}"
                    : $"  {model.FullName,-24} {model.Id}  {(model.Disabled ? "disabled" : "enabled")}{(model.FullName == def ? "  default" : string.Empty)}");
            }
        }
    }

    private static int List(KitsunePaths paths, bool json)
    {
        var app = ConfigLoader.Load(paths).App;
        using var http = ProviderFactory.CreateHttpClient();
        SingleModel.ProbeAllAsync(app, new ProviderFactory(app, http), CancellationToken.None).GetAwaiter().GetResult();
        var balances = ReadBalancesAsync(app, (name, provider) => AccountReaders.For(name, provider, http)).GetAwaiter().GetResult();
        Print(Console.Out, app, balances, json);
        return 0;
    }

    /// <summary>A provider's models in key order; a <c>single</c> provider's one model as its server described it.</summary>
    private static IEnumerable<ModelConfig> ModelsOf(AppConfig app, string provider) =>
        app.Providers[provider].Type == ProviderType.Single
            ? [app.ServerModel(provider)]
            : app.Models.Values.Where(m => m.Provider == provider).OrderBy(m => m.Key, StringComparer.Ordinal);

    /// <summary>What the server reports about its loaded model, for the text listing.</summary>
    private static string ServerDetails(ModelConfig model) => string.Join("  ", new[]
    {
        $"ctx {(model.ContextWindow is { } window ? window.ToString("N0", CultureInfo.InvariantCulture) : "?")}",
        $"out {(model.NoOutputLimit ? "none" : model.MaxOutputTokens.ToString("N0", CultureInfo.InvariantCulture))}",
        model.Vision switch { true => "images", false => "no images", null => "images ?" },
        model.ReasoningLevels is { } levels ? $"efforts {string.Join(", ", levels.Names)}" : "no effort levels",
    });
}
