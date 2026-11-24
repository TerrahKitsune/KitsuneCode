using KitsuneCode.Core.Config;
using KitsuneCode.Core.Providers;
using Terminal.Gui.App;

namespace KitsuneCode.Cli.Ui;

/// <summary>
/// <c>/providers</c>: the providers, and per provider its models in three groups (enabled, disabled, the rest of what the provider
/// lists), with add, remove, enable and disable; and the first-run walk through add provider, add model and set default. Everything is
/// written through <see cref="ProviderStore"/>, so the rules it keeps (only <c>.json</c> files, never the default model) hold here too.
/// </summary>
sealed class ProviderDialogs(IApplication app, KitsunePaths paths, HttpClient http, Action<string> say, Action changed)
{
    static readonly Dictionary<char, string> ProviderKeys = new() { ['a'] = "add", ['r'] = "remove" };
    static readonly Dictionary<char, string> ModelKeys = new() { ['a'] = "add", ['r'] = "remove", ['e'] = "enable", ['d'] = "disable", ['l'] = "list" };
    const string AddRow = "+ Add a provider";
    const string AddModelRow = "+ Add a model by id";

    readonly ProviderStore _store = new(paths);

    /// <summary>Runs a change; what the store refuses (a <c>.jsonc</c> file, the default model) is told to the user, not thrown.</summary>
    bool Try(Action change)
    {
        try
        {
            change();
            changed();
            return true;
        }
        catch (ProviderStoreException e) { say(e.Message); }
        catch (ConfigException e) { say(e.Message); }
        catch (IOException e) { say($"Could not write the file: {e.Message}"); }
        return false;
    }

    // ---- /providers

    public void Menu()
    {
        int selected = 0;
        while (true)
        {
            var app_ = ConfigLoader.Load(paths).App;
            var names = app_.Providers.Keys.Order(StringComparer.Ordinal).ToList();
            var rows = names.Select(n => $"{n,-16} {(app_.Providers[n].Type == ProviderType.Anthropic ? "anthropic" : "openai"),-10} {app_.Providers[n].BaseUrl}  ({Path.GetFileName(app_.ProviderFiles[n])}{(app_.ProviderFiles[n].EndsWith(".jsonc", StringComparison.OrdinalIgnoreCase) ? ", read only" : "")}, {app_.Models.Count(m => m.Value.Provider == n)} models)")
                .Append(AddRow).ToList();
            var pick = Dialogs.Pick(app, "Providers", "Enter opens a provider · a adds one · r removes the picked one · Esc closes", rows, ProviderKeys, selected);
            if (pick is not var (action, index)) return;
            selected = index;
            if (index == names.Count || action == "add") { AddProvider(); continue; }
            if (action == "remove")
            {
                if (Dialogs.Confirm(app, "Remove provider", $"Remove {names[index]} and its models? A key file kc wrote for it goes too.", "Remove"))
                    Try(() => _store.RemoveProvider(names[index]));
                continue;
            }
            ProviderMenu(names[index]);
        }
    }

    /// <summary>Adds a provider: its name, type, base URL and key; then shows its model list at once, so the user sees that the connection works.</summary>
    public string? AddProvider()
    {
        string? name = Dialogs.Ask(app, "Add provider", "Name (the file providers/<name>.json):");
        if (string.IsNullOrWhiteSpace(name)) return null;
        int? type = Dialogs.Choose(app, "Add provider", "The provider's API format:", "openai", "anthropic");
        if (type is null) return null;
        var kind = type == 1 ? ProviderType.Anthropic : ProviderType.OpenAI;
        string? baseUrl = Dialogs.Ask(app, "Add provider", kind == ProviderType.Anthropic ? "Base URL (blank for Anthropic's):" : "Base URL (for example http://127.0.0.1:9931/v1):");
        if (baseUrl is null) return null;
        string? key = Dialogs.Ask(app, "Add provider", "API key, or a {file:path} / {env:NAME} reference; blank for none. A pasted key is saved to providers/<name>.key and shown nowhere:", secret: true);
        if (key is null) return null;
        key = key.Trim();
        bool reference = SecretRef.TryParse(key, out _);
        if (!Try(() => _store.AddProvider(name.Trim(), kind, baseUrl.Trim(), reference ? key : null, !reference && key.Length > 0 ? key : null))) return null;
        say($"Added provider {name.Trim()}.");
        ShowList(name.Trim());
        return name.Trim();
    }

    // ---- one provider's models

    void ProviderMenu(string name)
    {
        var list = FetchList(name);
        int selected = 0;
        while (true)
        {
            var current = ConfigLoader.Load(paths).App;
            if (!current.Providers.ContainsKey(name)) return;
            var mine = current.Models.Where(m => m.Value.Provider == name).OrderBy(m => m.Key, StringComparer.Ordinal).ToList();
            var rows = new List<(string Text, string? Key, string? Id)>();
            rows.AddRange(mine.Where(m => !m.Value.Disabled).Select(m => ($"enabled   {m.Key,-22} {m.Value.Id}{(current.DefaultModelName == m.Key ? "  (default)" : "")}", (string?)m.Key, (string?)null)));
            rows.AddRange(mine.Where(m => m.Value.Disabled).Select(m => ($"disabled  {m.Key,-22} {m.Value.Id}", (string?)m.Key, (string?)null)));
            var configuredIds = mine.Select(m => m.Value.Id).ToHashSet();
            rows.AddRange((list.Ids ?? []).Where(id => !configuredIds.Contains(id)).Select(id => ($"listed    {id}", (string?)null, (string?)id)));
            rows.Add((AddModelRow, null, null));
            string help = list.Ids is null
                ? $"{name} doesn't list models ({list.Problem}); add by id. a adds · r removes · e enables · d disables · l lists again · Esc closes"
                : $"{name}: configured models, then the rest of its list. a adds the picked one · r removes · e enables · d disables · l lists again · Esc closes";
            var pick = Dialogs.Pick(app, $"Models of {name}", help, [.. rows.Select(r => r.Text)], ModelKeys, selected);
            if (pick is not var (action, index)) return;
            selected = index;
            var (_, key, id) = rows[index];
            switch (action)
            {
                case "list": list = FetchList(name); break;
                case "add" or "open" when key is null: AddModel(name, id); break;
                case "remove" when key is not null:
                    if (Dialogs.Confirm(app, "Remove model", $"Remove the model {key}?", "Remove")) Try(() => _store.RemoveModel(key));
                    break;
                case "disable" when key is not null: Try(() => _store.SetDisabled(key, true)); break;
                case "enable" when key is not null: Try(() => _store.SetDisabled(key, false)); break;
            }
        }
    }

    /// <summary>The provider's model list, fetched off the UI thread with a "listing models…" dialog; Esc cancels it.</summary>
    ModelList FetchList(string provider)
    {
        var config = ConfigLoader.Load(paths).App.Providers[provider];
        var (finished, list) = Dialogs.Wait(app, provider, "Listing models… (Esc cancels)", ct => ModelLister.ListAsync(http, config, ct));
        return finished && list is not null ? list : new ModelList(null, "cancelled");
    }

    void ShowList(string provider)
    {
        var list = FetchList(provider);
        say(list.Ids is null ? $"{provider} doesn't list models ({list.Problem}). Add them by id." : $"{provider} lists {list.Ids.Count} models.");
    }

    /// <summary>
    /// Adds a model. The id is filled in from the list, and the key defaults to the id. What the server reports is shown but left unset in
    /// the file, so a change on the server is picked up; only what nothing can probe is asked for, all of it optional.
    /// </summary>
    /// <param name="listedId">An id picked from the provider's list, used as it is; null to ask for one ("add by id").</param>
    /// <param name="prefill">What the id prompt starts with when it is asked.</param>
    public string? AddModel(string provider, string? listedId, string? prefill = null)
    {
        string? id = listedId ?? Dialogs.Ask(app, "Add model", "The model's id on the provider:", prefill ?? "");
        if (string.IsNullOrWhiteSpace(id)) return null;
        id = id.Trim();
        // The key is the id; it is asked for only when another model has it already.
        string? key = id;
        while (ConfigLoader.Load(paths).App.Models.TryGetValue(key, out var taken))
        {
            key = Dialogs.Ask(app, "Add model", $"The key '{key}' is used by a model of {taken.Provider}. Another key (the name /model and agents use):", key);
            if (string.IsNullOrWhiteSpace(key)) return null;
            key = key.Trim();
        }
        string probe = Probe(provider);
        string note = probe.Length > 0 ? probe + "\nLeave the values below blank to keep detecting them.\n" : "";
        int? window = AskNumber($"{note}Context window in tokens (blank: unset):");
        int? output = AskNumber("Output limit in tokens (blank: the default, 32768):");
        string? vision = Dialogs.Ask(app, "Add model", "Takes images? yes / no (blank: unset, detected where the provider says):");
        string? levels = Dialogs.Ask(app, "Add model", "Reasoning levels, comma separated, e.g. low,medium,high (blank: none):");
        List<string> levelList = [.. (levels ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];
        string? effort = levelList.Count > 0 ? Dialogs.Ask(app, "Add model", $"Default level ({string.Join(", ", levelList)}; blank: the first):", levelList[0]) : null;
        var entry = new ModelEntry(id, ContextWindow: window, MaxOutputTokens: output,
            Vision: vision?.Trim().ToLowerInvariant() switch { "yes" or "y" => true, "no" or "n" => false, _ => null },
            ReasoningLevels: levelList, ReasoningEffort: string.IsNullOrWhiteSpace(effort) ? null : effort.Trim());
        if (!Try(() => _store.AddModel(provider, key, entry))) return null;
        say($"Added model {key}.");
        return key;
    }

    int? AskNumber(string prompt)
    {
        while (true)
        {
            string? text = Dialogs.Ask(app, "Add model", prompt);
            if (string.IsNullOrWhiteSpace(text)) return null;
            if (int.TryParse(text.Trim(), out int n) && n > 0) return n;
            prompt = "A whole number above 0, or blank:";
        }
    }

    /// <summary>What the provider's server says about its loaded model (llama.cpp's <c>/props</c>), as a line; empty when it says nothing. Asked off the UI thread, 5 s at most.</summary>
    string Probe(string provider)
    {
        var config = ConfigLoader.Load(paths);
        if (new ProviderFactory(() => config.App, http).For(provider) is not ILoadedModelLookup lookup) return "";
        var (finished, text) = Dialogs.Wait(app, provider, "Asking the server what it has loaded… (Esc skips)", async ct =>
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(5));
                var info = await lookup.LoadedModelAsync(timeout.Token, askSlots: true).ConfigureAwait(false);
                var facts = new List<string>();
                if (!string.IsNullOrWhiteSpace(info.Name)) facts.Add($"loaded: {info.Name}");
                if (info.ContextWindow is { } context) facts.Add($"context {context} per slot");
                if (info.Vision is { } vision) facts.Add(vision ? "takes images" : "no images");
                return facts.Count == 0 ? "" : "The server reports " + string.Join(", ", facts) + ".";
            }
            catch (Exception e) when (e is not OutOfMemoryException) { return ""; }
        });
        return finished ? text ?? "" : "";
    }

    // ---- first run

    /// <summary>
    /// No providers (or no usable model): add a provider, add a model to it and make it the default. False when the user gave up, after
    /// which the window can't start a session.
    /// </summary>
    public bool Bootstrap()
    {
        say("No provider is set up yet. Let's add one: a provider, then a model, which becomes the default.");
        while (true)
        {
            string? provider = ConfigLoader.Load(paths).App.Providers.Keys.FirstOrDefault() ?? AddProvider();
            if (provider is null) return false;
            string? key = AddModel(provider, null, ProviderModelHint(provider));
            if (key is null)
            {
                if (Dialogs.Confirm(app, "No model yet", "Try adding the model again?", "Again")) continue;
                return false;
            }
            return Try(() => _store.SetDefaultModel(key)) && ConfigLoader.Load(paths).App.DefaultModelName == key;
        }
    }

    /// <summary>The first id the provider lists, to offer in the add-model dialog.</summary>
    string? ProviderModelHint(string provider) => FetchList(provider).Ids?.FirstOrDefault();
}
