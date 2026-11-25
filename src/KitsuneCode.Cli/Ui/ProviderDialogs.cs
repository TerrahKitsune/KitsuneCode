using System.Globalization;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Providers;
using Terminal.Gui.App;
using Terminal.Gui.ViewBase;
using Terminal.Gui.Views;

namespace KitsuneCode.Cli.Ui;

/// <summary>
/// <c>/providers</c>: the providers, and per provider its models in three groups (enabled, disabled, the rest of what the provider
/// lists), with add, remove, enable and disable; and the first-run walk through add provider, add model and set default. Everything is
/// written through <see cref="ProviderStore"/>, so the rules it keeps (only <c>.json</c> files, never the default model) hold here too.
/// </summary>
sealed class ProviderDialogs(IApplication app, KitsunePaths paths, HttpClient http, Action<string> say, Action changed)
{
    static readonly Dictionary<char, string> ProviderKeys = new() { ['a'] = "add", ['r'] = "remove", ['i'] = "import" };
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
            var pick = Dialogs.Pick(app, "Providers", "Enter opens a provider · a adds one · i imports from an opencode config · r removes the picked one · Esc closes", rows, ProviderKeys, selected);
            if (pick is not var (action, index)) return;
            selected = index;
            if (action == "import") { Import(); continue; }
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
        if (!AskKey(out var reference, out var pasted)) return null;
        if (!Try(() => _store.AddProvider(name.Trim(), kind, baseUrl.Trim(), reference, pasted))) return null;
        say($"Added provider {name.Trim()}.");
        ShowList(name.Trim());
        return name.Trim();
    }

    /// <summary>The key, asked as add provider asks it: a reference, or the key itself to be saved to <c>providers/&lt;name&gt;.key</c>; blank for none. False when cancelled.</summary>
    bool AskKey(out string? reference, out string? pasted)
    {
        reference = pasted = null;
        string? key = Dialogs.Ask(app, "API key", "API key, or a {file:path} / {env:NAME} reference; blank for none. A pasted key is saved to providers/<name>.key and shown nowhere:", secret: true);
        if (key is null) return false;
        key = key.Trim();
        if (SecretRef.TryParse(key, out _)) reference = key;
        else if (key.Length > 0) pasted = key;
        return true;
    }

    // ---- import from opencode

    /// <summary>
    /// <c>i</c> in the providers list: reads an opencode config (<c>opencode.json</c> / <c>.jsonc</c>) and offers each provider kc can speak, with
    /// all its models. The file's own <c>apiKey</c> is never used: the key is asked for as in add provider.
    /// </summary>
    void Import()
    {
        string? path = Dialogs.Ask(app, "Import providers", "File path (opencode config format: opencode.json / .jsonc):");
        if (string.IsNullOrWhiteSpace(path)) return;
        OpencodeImportPlan plan;
        try { plan = OpencodeImport.Parse(File.ReadAllText(OpencodeImport.CleanPath(path))); }
        catch (OpencodeImportException e) { say(e.Message); return; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { say($"Could not read the file: {e.Message}"); return; }

        var summary = plan.Skipped.Select(s => $"Skipped {s}").ToList();
        foreach (var provider in plan.Providers)
        {
            string name = provider.Name;
            while (true)
            {
                string kind = provider.Type == ProviderType.Anthropic ? "anthropic" : "openai";
                int? choice = Dialogs.Choose(app, "Import provider", $"{name}\n{kind}  {provider.BaseUrl}\n{provider.Models.Count} models", "Import", "Rename", "Skip");
                if (choice is null or 2) { summary.Add($"Skipped {name}: not imported."); break; }
                if (choice == 1)
                {
                    if (Dialogs.Ask(app, "Import provider", "Name (the file providers/<name>.json):", name) is { Length: > 0 } renamed) name = renamed.Trim();
                    continue;
                }
                if (KitsunePaths.Existing(paths.ProvidersDir, name) is { } existing)
                {
                    say($"{Path.GetFileName(existing)} exists already; nothing is overwritten. Rename the provider or skip it.");
                    continue;
                }
                if (!AskKey(out var reference, out var pasted)) { summary.Add($"Skipped {name}: no key given, not imported."); break; }
                OpencodeImportResult? result = null;
                if (Try(() => result = OpencodeImport.Apply(_store, paths, provider, name, reference, pasted,
                        taken => Dialogs.Ask(app, "Import models", $"The model key '{taken}' is used by another model. Another key, or blank to skip it:", taken))))
                    summary.Add($"Added {name}: {result!.Added.Count} models, all disabled: enable the ones you want with e{(result.Skipped.Count > 0 ? $"; skipped {result.Skipped.Count} ({string.Join(", ", result.Skipped)})" : "")}.");
                else summary.Add($"Could not import {name}.");
                break;
            }
        }
        summary.Add("Reasoning options aren't imported (they don't map onto kc's levels): set them by hand with /providers or in the file.");
        say(string.Join("\n", summary));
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
                case "add" or "open" when key is null: AddModel(name, id, list: list); break;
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
    /// Adds a model. The id is filled in from the list, and the key defaults to the provider's name and the id. What a llama.cpp server reports is shown but left unset in
    /// the file, so a change on the server is picked up. What the provider's list says about the model is filled into the form, since nothing
    /// asks for it again later. Everything is optional.
    /// </summary>
    /// <param name="listedId">An id picked from the provider's list, used as it is; null to ask for one ("add by id").</param>
    /// <param name="prefill">What the id prompt starts with when it is asked.</param>
    /// <param name="list">The provider's list, for what it says about the model.</param>
    public string? AddModel(string provider, string? listedId, string? prefill = null, ModelList? list = null)
    {
        string? id = listedId ?? Dialogs.Ask(app, "Add model", "The model's id on the provider:", prefill ?? "");
        if (string.IsNullOrWhiteSpace(id)) return null;
        id = id.Trim();
        // Two providers may offer the same model, so the key carries the provider's name; it is asked for only when even that is taken.
        string? key = $"{provider}-{id}";
        while (ConfigLoader.Load(paths).App.Models.TryGetValue(key, out var taken))
        {
            key = Dialogs.Ask(app, "Add model", $"The key '{key}' is used by a model of {taken.Provider}. Another key (the name /model and agents use):", key);
            if (string.IsNullOrWhiteSpace(key)) return null;
            key = key.Trim();
        }
        var info = Probe(provider);
        if (AskModelForm(id, info, list?.Details?.GetValueOrDefault(id)) is not { } entry) return null;
        if (!Try(() => _store.AddModel(provider, key, entry))) return null;
        say($"Added model {key}.");
        return key;
    }

    /// <summary>
    /// One form for what can't be known from the list: context window, output limit, vision, reasoning levels and their default. What the
    /// server reports is shown beside the field, which stays blank (blank keeps detecting it). Values are checked as <see cref="ModelForm"/>
    /// says and the errors are shown next to their fields. Add with nothing typed is valid; null when cancelled.
    /// </summary>
    internal ModelEntry? AskModelForm(string id, LoadedModelInfo? info, ListedModel? listed = null)
    {
        string[] filled =
        [
            listed?.ContextWindow?.ToString(CultureInfo.InvariantCulture) ?? "",
            listed?.MaxOutputTokens?.ToString(CultureInfo.InvariantCulture) ?? "",
            listed?.Vision is { } images ? (images ? "yes" : "no") : "",
            listed?.ReasoningLevels is { } levels ? string.Join(",", levels) : "",
            listed?.ReasoningLevels is not null ? listed.DefaultLevel ?? "" : "",
        ];
        bool anyFilled = filled.Any(f => f.Length > 0);
        string?[] hints =
        [
            info?.ContextWindow is { } window ? $"detected: {window} per slot" : null,
            null,
            info?.Vision is { } sees ? (sees ? "detected: takes images" : "detected: no images") : null,
            null, null,
        ];
        string[] names = ["Context window (tokens)", "Output limit (tokens)", "Takes images (yes / no)", "Reasoning levels (a,b,c)", "Default level"];
        string[] keys = [ModelForm.Context, ModelForm.Output, ModelForm.Vision, ModelForm.Levels, ModelForm.Effort];
        ModelEntry? result = null;
        using var dialog = new Dialog { Title = $"Add model {id}", Width = Dim.Percent(85), Height = 13 + Dialogs.ChromeRows };
        dialog.Add(new Label { Text = anyFilled ? "Filled in from the provider's list. All optional: blank keeps the default." : "All optional: blank keeps what kc detects, or the default.", X = 0, Y = 0, Width = Dim.Fill(), Height = 1, HotKeySpecifier = NoHotKey.Specifier });
        var fields = new TextField[5];
        var errors = new Label[5];
        for (int i = 0; i < 5; i++)
        {
            int y = 2 + i * 2;
            dialog.Add(new Label { Text = names[i] + (hints[i] is { } hint ? $"  [{hint}]" : ""), X = 0, Y = y, Width = Dim.Fill(), Height = 1, HotKeySpecifier = NoHotKey.Specifier });
            fields[i] = new TextField { X = 3, Y = y + 1, Width = 24, Text = filled[i] };
            errors[i] = new Label { Text = "", X = 30, Y = y + 1, Width = Dim.Fill(), Height = 1, HotKeySpecifier = NoHotKey.Specifier };
            dialog.Add(fields[i], errors[i]);
            Dialogs.Bracket(dialog, fields[i]);
        }
        var add = new Button { Text = "Add", IsDefault = true };
        add.Accepting += (_, e) =>
        {
            e.Handled = true;
            var check = ModelForm.Check(id, fields[0].Text, fields[1].Text, fields[2].Text, fields[3].Text, fields[4].Text);
            for (int i = 0; i < 5; i++) errors[i].Text = check.Errors.GetValueOrDefault(keys[i], "");
            if (!check.Valid) return;
            result = check.Entry;
            dialog.RequestStop();
        };
        var cancel = new Button { Text = "Cancel" };
        cancel.Accepting += (_, e) => { e.Handled = true; dialog.RequestStop(); };
        dialog.AddButton(add);
        dialog.AddButton(cancel);
        Dialogs.Run(app, dialog, fields);
        return result;
    }

    /// <summary>What the provider's server says about its loaded model (llama.cpp's <c>/props</c>); null when it says nothing. Asked off the UI thread, 5 s at most.</summary>
    LoadedModelInfo? Probe(string provider)
    {
        var config = ConfigLoader.Load(paths);
        if (new ProviderFactory(() => config.App, http).For(provider) is not ILoadedModelLookup lookup) return null;
        var (finished, info) = Dialogs.Wait(app, provider, "Asking the server what it has loaded… (Esc skips)", async ct =>
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(5));
                return await lookup.LoadedModelAsync(timeout.Token, askSlots: true).ConfigureAwait(false);
            }
            catch (Exception e) when (e is not OutOfMemoryException) { return null; }
        });
        return finished ? info : null;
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
            var list = FetchList(provider);
            string? key = AddModel(provider, null, list.Ids?.FirstOrDefault(), list);
            if (key is null)
            {
                if (Dialogs.Confirm(app, "No model yet", "Try adding the model again?", "Again")) continue;
                return false;
            }
            return Try(() => _store.SetDefaultModel(key)) && ConfigLoader.Load(paths).App.DefaultModelName == key;
        }
    }
}
